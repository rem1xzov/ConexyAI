using System.Security.Cryptography;
using System.Text;
using ConexyAI.Configuration;
using Microsoft.Extensions.Options;

namespace ConexyAI.Service;

public sealed record PreviewInfo(Guid ChatId, string Id, string Token, string Container, int Port, string Command, DateTime StartedAt)
{
    internal DateTime LastTouchedAt { get; set; } = StartedAt;
}

public sealed record PreviewStartResult(bool Success, string Message, PreviewInfo? Info = null);
public enum PreviewStopResult { NotFound, Stopped, CleanupPending }

public interface IPreviewService
{
    Task<PreviewStartResult> StartAsync(Guid chatId, string command, int port, CancellationToken ct = default);
    Task<PreviewStopResult> StopAsync(Guid chatId, CancellationToken ct = default);
    Task CleanupWorkspaceAsync(Guid chatId, CancellationToken ct = default);
    Task<string> LogsAsync(Guid chatId, int lines, CancellationToken ct = default);
    PreviewInfo? GetForChat(Guid chatId);
    PreviewInfo? GetBySubdomain(string id);
    /// <summary>Renew only after proving access and only if this exact preview is still active.</summary>
    bool TryRenew(PreviewInfo info);
    string PublicUrl(PreviewInfo info);

    /// <summary>Internal container URL for <c>http://localhost:{port}/…</c> when the chat runs that service; else null.</summary>
    Uri? MapLoopback(Guid chatId, Uri uri);

    /// <summary>Subdomain id from a Host header, or null when the host is not a preview host.</summary>
    string? ParseHost(string host);
}

public sealed class PreviewService : IPreviewService, IDisposable
{
    private const string OwnershipFile = ".conexy-preview-owner";
    private const int CleanupBatchSize = 12;
    private readonly IOptions<PreviewOptions> _options;
    private readonly IDockerPreviewRunner _docker;
    private readonly IConexyWorkspaceService _workspace;
    private readonly ISandboxSessionStore _sessions;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<PreviewService> _logger;
    private readonly TimeProvider _clock;
    // Serialize Docker lifecycle changes (including the workspace deletion itself). Touch and
    // publication use a separate short synchronous lock that never waits on Docker or HTTP.
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly object _state = new();
    private readonly Dictionary<Guid, PreviewInfo> _byChat = new();
    private readonly Dictionary<string, PreviewInfo> _bySub = new(StringComparer.OrdinalIgnoreCase);
    private FileStream? _owner;
    private string? _scope;
    private volatile bool _retired;
    private volatile bool _disposed;

    public PreviewService(
        IOptions<PreviewOptions> options,
        IDockerPreviewRunner docker,
        IConexyWorkspaceService workspace,
        ISandboxSessionStore sessions,
        IHttpClientFactory http,
        ILogger<PreviewService> logger,
        TimeProvider? clock = null)
    {
        _options = options;
        _docker = docker;
        _workspace = workspace;
        _sessions = sessions;
        _http = http;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;
    private TimeSpan IdleLifetime => TimeSpan.FromMinutes(Math.Max(1, _options.Value.MaxLifetimeMinutes));
    private bool IsActive(PreviewInfo info, DateTime now) => !_retired && now - info.LastTouchedAt < IdleLifetime;

    public async Task<PreviewStartResult> StartAsync(Guid chatId, string command, int port, CancellationToken ct = default)
    {
        var opt = _options.Value;
        if (!opt.Enabled || _retired)
            return new PreviewStartResult(false, "Превью отключено на сервере.");
        if (string.IsNullOrWhiteSpace(command))
            return new PreviewStartResult(false, "start_service requires 'command'.");
        if (port is < 1024 or > 65535)
            return new PreviewStartResult(false, "Порт должен быть в диапазоне 1024–65535.");

        await _operations.WaitAsync(ct);
        string? pendingContainer = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_retired || !TryAcquireOwnership(create: true))
                return new PreviewStartResult(false, "Хранилище превью недоступно или уже занято другим экземпляром сервера.");

            // This check must be inside the gate: a queued start must not recreate a preview after
            // this chat's workspace has been removed.
            var workspacePath = _workspace.GetTaskWorkspacePathIfExists(chatId);
            if (workspacePath is null)
                return new PreviewStartResult(false, "Рабочая область не найдена: сначала создай файлы проекта.");
            workspacePath = _workspace.ValidateWorkspacePath(workspacePath);

            var previous = Unpublish(chatId);
            var reuseAddress = previous is not null && IsActive(previous, UtcNow);
            if (previous is not null && !await TryRemoveAsync(previous.Container, ct))
                return new PreviewStartResult(false, "Остановка предыдущего превью не подтверждена. Повтори запуск после очистки.");

            var id = reuseAddress ? previous!.Id : RandomHex(5);
            var token = reuseAddress ? previous!.Token : RandomHex(16);
            pendingContainer = $"conexy-svc-{Guid.NewGuid():N}";
            var started = await _docker.StartPreviewAsync(
                command, workspacePath, _sessions.GetOrCreateStatePath(chatId), pendingContainer, opt.Network, _scope!, ct);
            if (!started.Ok)
                return new PreviewStartResult(false, $"Не удалось запустить сервис: {started.Output}");

            var info = new PreviewInfo(chatId, id, token, pendingContainer, port, command, UtcNow);
            var ready = await WaitForPortAsync(info, TimeSpan.FromSeconds(opt.StartupWaitSeconds), ct);
            var logs = await _docker.TailLogsAsync(pendingContainer, 30, ct);
            if (!ready)
            {
                var running = await _docker.IsRunningAsync(pendingContainer, ct);
                var why = running
                    ? $"Порт {port} не ответил за {opt.StartupWaitSeconds} с (сервер должен слушать 0.0.0.0:{port})."
                    : "Процесс завершился сразу после запуска.";
                return new PreviewStartResult(false, $"{why}\nЛоги:\n{logs}");
            }

            ct.ThrowIfCancellationRequested();
            lock (_state)
            {
                if (_retired)
                    return new PreviewStartResult(false, "Сервер завершает работу.");
                info.LastTouchedAt = UtcNow;
                _byChat[chatId] = info;
                _bySub[id] = info;
            }
            pendingContainer = null;
            _logger.LogInformation("Preview service started for chat {ChatId} on port {Port}.", chatId, port);
            return new PreviewStartResult(true,
                $"Сервис запущен. Браузер агента видит его как http://localhost:{port}/ (browser_open). " +
                $"Пользователь открывает вкладку «Превью».\nЛоги:\n{logs}", info);
        }
        finally
        {
            // The daemon can create a container even when the docker client or port check was
            // cancelled. Unpublished owned containers are also retried by the next periodic sweep.
            try
            {
                if (pendingContainer is not null)
                    await TryRemoveAsync(pendingContainer, CancellationToken.None);
            }
            finally { ReleaseOperation(); }
        }
    }

    public async Task<PreviewStopResult> StopAsync(Guid chatId, CancellationToken ct = default)
    {
        await _operations.WaitAsync(ct);
        try { return await StopCoreAsync(chatId, ct); }
        finally { ReleaseOperation(); }
    }

    public async Task CleanupWorkspaceAsync(Guid chatId, CancellationToken ct = default)
    {
        await _operations.WaitAsync(ct);
        try
        {
            // Unpublish first even if Docker is unavailable. The persistent ownership marker lets
            // maintenance clean up later without keeping a route/token for the deleted chat.
            await StopCoreAsync(chatId, ct);
            await _workspace.CleanupWorkspaceAsync(chatId, ct);
        }
        finally { ReleaseOperation(); }
    }

    private async Task<PreviewStopResult> StopCoreAsync(Guid chatId, CancellationToken ct)
    {
        var info = Unpublish(chatId);
        if (info is null) return PreviewStopResult.NotFound;
        return await TryRemoveAsync(info.Container, ct) ? PreviewStopResult.Stopped : PreviewStopResult.CleanupPending;
    }

    private PreviewInfo? Unpublish(Guid chatId)
    {
        lock (_state)
        {
            if (!_byChat.Remove(chatId, out var info)) return null;
            _bySub.Remove(info.Id);
            return info;
        }
    }

    private async Task<bool> TryRemoveAsync(string container, CancellationToken ct)
    {
        if (_scope is null) return false;
        try
        {
            if (await _docker.RemoveOwnedPreviewAsync(_scope, container, ct)) return true;
            _logger.LogWarning("Preview container cleanup not confirmed for {Container}; will retry.", container);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Preview container cleanup failed for {Container}; will retry.", container);
        }
        return false;
    }

    public async Task<string> LogsAsync(Guid chatId, int lines, CancellationToken ct = default) =>
        GetForChat(chatId) is { } info ? await _docker.TailLogsAsync(info.Container, lines, ct) : string.Empty;

    public PreviewInfo? GetForChat(Guid chatId)
    {
        lock (_state) return _byChat.TryGetValue(chatId, out var info) && IsActive(info, UtcNow) ? info : null;
    }

    public PreviewInfo? GetBySubdomain(string id)
    {
        lock (_state) return _bySub.TryGetValue(id, out var info) && IsActive(info, UtcNow) ? info : null;
    }

    public bool TryRenew(PreviewInfo info)
    {
        lock (_state)
        {
            var now = UtcNow;
            if (!_bySub.TryGetValue(info.Id, out var current) || !ReferenceEquals(info, current) || !IsActive(info, now))
                return false;
            info.LastTouchedAt = now;
            return true;
        }
    }

    public string PublicUrl(PreviewInfo info) => $"{_options.Value.Scheme}://{info.Id}.{_options.Value.Domain}/";

    public Uri? MapLoopback(Guid chatId, Uri uri)
    {
        if (uri.Scheme != "http" || !(uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host is "127.0.0.1" or "[::1]" or "::1"))
            return null;
        var info = GetForChat(chatId);
        return info is not null && uri.Port == info.Port && TryRenew(info)
            ? new Uri($"http://{info.Container}:{info.Port}{uri.PathAndQuery}")
            : null;
    }

    public string? ParseHost(string host)
    {
        var domain = _options.Value.Domain;
        if (!_options.Value.Enabled || string.IsNullOrEmpty(domain)) return null;
        var h = host.Split(':')[0];
        var suffix = "." + domain;
        if (!h.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return null;
        var sub = h[..^suffix.Length];
        return sub.Length > 0 && !sub.Contains('.') ? sub : null;
    }

    // One workspace volume is one deployment owner. A stable random scope avoids crossing deployment
    // boundaries even on the same Docker daemon. Hold an exclusive file handle for this process,
    // so an overlapping restart or replica sharing the volume can't clean up the live owner's work.
    private bool TryAcquireOwnership(bool create)
    {
        if (_disposed) return false;
        if (_owner is not null) return true;
        var root = _workspace.WorkspacesRoot;
        if (string.IsNullOrEmpty(root)) return false;
        var path = Path.Combine(root, OwnershipFile);
        if (!create && !File.Exists(path)) return false;
        FileStream? owner = null;
        try
        {
            if (new FileInfo(path).LinkTarget is not null)
                throw new InvalidDataException("Preview ownership file cannot be a symbolic link.");
            var options = new FileStreamOptions
            {
                Mode = create ? FileMode.OpenOrCreate : FileMode.Open,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = create ? UnixFileMode.UserRead | UnixFileMode.UserWrite : null;
            owner = new FileStream(path, options);
            if (owner.Length == 0 && create)
            {
                owner.Write(Encoding.ASCII.GetBytes(RandomHex(16)));
                owner.Flush(flushToDisk: true);
            }
            if (owner.Length != 32) throw new InvalidDataException("Invalid preview ownership file length.");
            Span<byte> bytes = stackalloc byte[32];
            owner.Position = 0;
            owner.ReadExactly(bytes);
            var scope = Encoding.ASCII.GetString(bytes);
            if (!DockerSandboxRunner.IsPreviewScope(scope))
                throw new InvalidDataException("Invalid preview ownership scope.");
            _scope = scope;
            _owner = owner;
            owner = null;
            return true;
        }
        catch (IOException)
        {
            // Another live process may hold the deployment lease during rolling restarts.
            return false;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidDataException)
        {
            _logger.LogWarning(ex, "Preview ownership could not be established; cleanup will not touch Docker.");
            return false;
        }
        finally { owner?.Dispose(); }
    }

    public async Task SweepAsync(CancellationToken ct)
    {
        await _operations.WaitAsync(ct);
        try { await SweepCoreAsync(ct); }
        finally { ReleaseOperation(); }
    }

    private async Task SweepCoreAsync(CancellationToken ct)
    {
        // With no ownership marker this volume hasn't started a labelled preview yet.
        // Leave Docker alone on fresh or disabled backends until a real preview is requested.
        if (!TryAcquireOwnership(create: false)) return;
        HashSet<string> active;
        lock (_state)
        {
            var now = UtcNow;
            foreach (var info in _byChat.Values.Where(info => !IsActive(info, now)).ToArray())
            {
                _byChat.Remove(info.ChatId);
                _bySub.Remove(info.Id);
            }
            active = _byChat.Values.Select(info => info.Container).ToHashSet(StringComparer.Ordinal);
        }
        // The list is already scoped to labelled Conexy previews. Marked orphan candidates are
        // re-checked and removed by immutable Docker ID at the actual deletion boundary.
        var owned = await _docker.ListOwnedPreviewsAsync(_scope!, ct);
        foreach (var container in owned.Where(name => !active.Contains(name)).Take(CleanupBatchSize))
            await TryRemoveAsync(container, ct);
    }

    public async Task RetireAsync(CancellationToken ct)
    {
        _retired = true;
        await _operations.WaitAsync(ct);
        try { await SweepCoreAsync(ct); }
        finally { ReleaseOperation(); }
    }

    private async Task<bool> WaitForPortAsync(PreviewInfo info, TimeSpan timeout, CancellationToken ct)
    {
        var client = _http.CreateClient("preview");
        // Clock injection is for idle aging only; startup is a real elapsed-time deadline.
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(timeout);
        try
        {
            while (!startup.IsCancellationRequested)
            {
                try
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(startup.Token);
                    attempt.CancelAfter(TimeSpan.FromSeconds(3));
                    using var response = await client.GetAsync($"http://{info.Container}:{info.Port}/", HttpCompletionOption.ResponseHeadersRead, attempt.Token);
                    return true;
                }
                catch (HttpRequestException) { /* Port not ready. */ }
                catch (OperationCanceledException) when (!startup.IsCancellationRequested) { /* Attempt timed out. */ }

                if (!await _docker.IsRunningAsync(info.Container, startup.Token)) return false;
                await Task.Delay(500, startup.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        ct.ThrowIfCancellationRequested();
        return false;
    }

    private static string RandomHex(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    private void ReleaseOperation()
    {
        lock (_state)
        {
            if (_disposed)
            {
                _scope = null;
                Interlocked.Exchange(ref _owner, null)?.Dispose();
            }
            _operations.Release();
        }
    }

    public void Dispose()
    {
        // Registered as the same singleton by concrete and interface; tolerate repeated disposal.
        // Never release ownership while a Docker command is still operating on the scope.
        lock (_state)
        {
            _retired = true;
            _disposed = true;
            if (_operations.Wait(0)) ReleaseOperation();
        }
    }
}

public sealed class PreviewMaintenanceService(PreviewService previews, ILogger<PreviewMaintenanceService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            do
            {
                // Initial sweep recovers orphans from previous backend processes; later sweeps work
                // without anyone starting a new preview and retry ambiguous daemon failures.
                using var pass = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                pass.CancelAfter(TimeSpan.FromSeconds(15));
                try { await previews.SweepAsync(pass.Token); }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    // The operation gate is also needed by interactive start/stop and deletion.
                    // Retry next minute rather than making users wait on a long cleanup pass.
                    logger.LogWarning("Preview maintenance reached its time budget; will retry.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Preview maintenance failed; will retry.");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try { await previews.RetireAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogWarning(ex, "Preview cleanup could not finish during shutdown; the next backend can recover it."); }
    }
}
