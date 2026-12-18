using System.Diagnostics;
using System.Text;
using ConexyAI.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ConexyAI.Service;

// SANDBOX: добавлено 2026-09-17
public record SandboxExecutionResult(bool Success, int ExitCode, string Output, bool WasTimedOut, string? ErrorType);

public interface IDockerSandboxRunner
{
    Task<bool> IsDockerAvailableAsync(CancellationToken ct = default);

    /// <param name="sessionStateHostPath">
    /// Host directory holding this session's sandbox state (HOME, package caches, installed tooling).
    /// Mounted at <c>/state</c> and reused by every command of the session, so a dependency installed
    /// by one command is still there for the next one. <c>null</c> keeps the previous behaviour of a
    /// completely stateless container.
    /// </param>
    Task<SandboxExecutionResult> RunAsync(
        string command,
        string workspaceHostPath,
        TimeSpan timeout,
        CancellationToken ct = default,
        string? sessionStateHostPath = null);

    // BACKGROUND_JOB: добавлено 2026-11-20 — запускает команду в отдельном контейнере и сразу
    // возвращается. Контейнер живёт после ответа инструмента; логи/остановка — через job_output/job_kill.
    Task<(bool Ok, string Output)> StartBackgroundAsync(
        string command,
        string workspaceHostPath,
        string? sessionStateHostPath,
        string containerName,
        CancellationToken ct = default);
}

/// <summary>
/// Runs the <c>bash</c> tool command inside an isolated Docker container with no network,
/// a read-only root filesystem (only <c>/tmp</c> tmpfs and the bind-mounted <c>/workspace</c>
/// are writable), all Linux capabilities dropped, <c>no-new-privileges</c>, a file-size
/// ulimit, memory/CPU/PID limits, and a non-root user. No backend environment variables are
/// passed into the container, so secrets (API keys, connection strings, tokens) never leak
/// into it. If Docker is unavailable, execution is refused.
/// </summary>
/// <summary>PREVIEW: long-running (detached) containers for <c>start_service</c>; same hardening as the sandbox.</summary>
public interface IDockerServiceRunner
{
    Task<(bool Ok, string Output)> StartServiceAsync(
        string command, string workspaceHostPath, string? stateHostPath, string containerName, string network, CancellationToken ct);

    Task<string> TailLogsAsync(string containerName, int lines, CancellationToken ct);
    Task<bool> IsRunningAsync(string containerName, CancellationToken ct);
    Task StopServiceAsync(string containerName);
}

public partial class DockerSandboxRunner : IDockerSandboxRunner, IDockerServiceRunner, IDockerPreviewRunner
{
    public async Task<(bool Ok, string Output)> StartServiceAsync(
        string command, string workspaceHostPath, string? stateHostPath, string containerName, string network, CancellationToken ct)
    {
        if (!await IsDockerAvailableAsync(ct))
            return (false, "Sandbox unavailable: Docker daemon is required.");

        var psi = BuildDockerRunStartInfo(command, workspaceHostPath, containerName, stateHostPath, network);
        var result = await RunDockerCommandAsync(psi, TimeSpan.FromSeconds(30), ct);
        if (result.ExitCode != 0)
        {
            await TryRemoveContainerAsync(containerName);
            return (false, result.Output.Trim());
        }

        return (true, string.Empty);
    }

    public async Task<string> TailLogsAsync(string containerName, int lines, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "docker",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("logs");
        psi.ArgumentList.Add("--tail");
        psi.ArgumentList.Add(lines.ToString());
        psi.ArgumentList.Add(containerName);
        var result = await RunDockerCommandAsync(psi, TimeSpan.FromSeconds(15), ct);
        return result.Output.TrimEnd('\n');
    }

    public async Task<bool> IsRunningAsync(string containerName, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "docker",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("inspect");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("{{.State.Running}}");
        psi.ArgumentList.Add(containerName);
        var result = await RunDockerCommandAsync(psi, TimeSpan.FromSeconds(10), ct);
        return result.ExitCode == 0 && result.Output.Trim() == "true";
    }

    public async Task StopServiceAsync(string containerName)
    {
        await KillContainerAsync(containerName, CancellationToken.None);
        await TryRemoveContainerAsync(containerName);
    }
    private readonly IOptions<SandboxOptions> _options;
    private readonly ILogger<DockerSandboxRunner> _logger;

    private const string NoNetwork = "none";

    // AGENT_SANDBOX_NETWORK_ISOLATION: выставляется один раз, если настроенной сети нет на хосте.
    private volatile bool _configuredNetworkUnavailable;

    public DockerSandboxRunner(IOptions<SandboxOptions> options, ILogger<DockerSandboxRunner> logger)
    {
        _options = options;
        _logger = logger;
    }

    public async Task<bool> IsDockerAvailableAsync(CancellationToken ct = default)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "docker",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("version");
            psi.ArgumentList.Add("--format");
            psi.ArgumentList.Add("{{.Server.Version}}");

            using var process = new Process { StartInfo = psi };
            process.Start();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(cts.Token);
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public async Task<(bool Ok, string Output)> StartBackgroundAsync(
        string command,
        string workspaceHostPath,
        string? sessionStateHostPath,
        string containerName,
        CancellationToken ct = default)
    {
        if (!await IsDockerAvailableAsync(ct))
            return (false, "Sandbox unavailable: Docker daemon is required to execute terminal commands safely.");

        var runResult = await StartContainerAsync(command, workspaceHostPath, sessionStateHostPath, containerName, ct);
        if (runResult.ExitCode != 0 && DisableNetworkAfterMissingNetwork(runResult.Output))
            runResult = await StartContainerAsync(command, workspaceHostPath, sessionStateHostPath, containerName, ct);

        if (runResult.ExitCode != 0)
        {
            await TryRemoveContainerAsync(containerName);
            return (false, runResult.Output.Trim());
        }

        return (true, string.Empty);
    }

    public async Task<SandboxExecutionResult> RunAsync(
        string command,
        string workspaceHostPath,
        TimeSpan timeout,
        CancellationToken ct = default,
        string? sessionStateHostPath = null)
    {
        if (!await IsDockerAvailableAsync(ct))
        {
            return new SandboxExecutionResult(
                false,
                -1,
                "Sandbox unavailable: Docker daemon is required to execute terminal commands safely.",
                false,
                "sandbox_unavailable");
        }

        var effectiveTimeout = timeout > TimeSpan.Zero ? timeout : TimeSpan.FromSeconds(_options.Value.TimeoutSeconds);
        var containerName = $"conexy-sandbox-{Guid.NewGuid():N}";

        // 1) Create + start detached. We deliberately avoid the foreground `docker run`
        //    (attach) flow: the docker-socket-proxy (HAProxy) does not reliably forward the
        //    hijacked attach stream back to the CLI, so stdout/stderr would be lost. Instead
        //    we read output with `docker logs` after the container exits.
        var runResult = await StartContainerAsync(command, workspaceHostPath, sessionStateHostPath, containerName, ct);

        // AGENT_SANDBOX_NETWORK_ISOLATION: настроенной сети может не быть на хосте, а проверить или
        // создать её через сокет-прокси нельзя (NETWORKS=0). Без этой ветки опечатка в имени сети
        // ломала бы КАЖДУЮ команду агента: docker run падает с "network ... not found". Поэтому
        // первую такую ошибку мы трактуем как «сеть недоступна», один раз явно логируем и повторяем
        // запуск офлайн — агент остаётся работоспособным (без интернета), а причина видна в логе.
        if (runResult.ExitCode != 0 && DisableNetworkAfterMissingNetwork(runResult.Output))
        {
            // Fresh name: a partially created container would collide on the retry.
            containerName = $"conexy-sandbox-{Guid.NewGuid():N}";
            runResult = await StartContainerAsync(command, workspaceHostPath, sessionStateHostPath, containerName, ct);
        }

        if (runResult.ExitCode != 0)
        {
            _logger.LogWarning("Sandbox container {Container} failed to start: {Output}", containerName, runResult.Output);
            await TryRemoveContainerAsync(containerName);
            return new SandboxExecutionResult(
                false,
                -1,
                $"Failed to start sandbox: {runResult.Output.Trim()}",
                false,
                "spawn_failed");
        }

        try
        {
            // 2) Wait for the container to finish, bounded by the effective timeout.
            var waitResult = await RunDockerCommandAsync(
                BuildDockerWaitStartInfo(containerName),
                effectiveTimeout,
                ct);

            if (waitResult.TimedOut)
            {
                await KillContainerAsync(containerName, CancellationToken.None);
                // Reap the killed container so `docker logs` / `docker rm` see the final state.
                await RunDockerCommandAsync(BuildDockerWaitStartInfo(containerName), TimeSpan.FromSeconds(30), CancellationToken.None);
                var timedOutOutput = await ReadLogsAsync(containerName, CancellationToken.None);
                return new SandboxExecutionResult(
                    false,
                    -1,
                    $"Command execution timed out after {(int)effectiveTimeout.TotalSeconds} seconds.\n{timedOutOutput}",
                    true,
                    "timeout");
            }

            // 3) Read the full stdout/stderr now that the container has exited.
            var output = await ReadLogsAsync(containerName, ct);

            var exitCode = ParseExitCode(waitResult.Output);
            return new SandboxExecutionResult(exitCode == 0, exitCode, output, false, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The whole task was cancelled: stop the container before propagating.
            await KillContainerAsync(containerName, CancellationToken.None);
            throw;
        }
        finally
        {
            await TryRemoveContainerAsync(containerName);
        }
    }

    private ProcessStartInfo BuildDockerRunStartInfo(
        string command,
        string workspaceHostPath,
        string containerName,
        string? sessionStateHostPath,
        string? networkOverride = null,
        string? previewScope = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "docker",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        // No inherited environment: no `--env` values are passed, and Docker does not copy the
        // client's environment into the container, so the backend's secrets (API keys, connection
        // strings, tokens) can never leak in. The `-e` flags below are explicit non-secret path
        // overrides for the sandbox's own writable directories.
        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add("-d"); // detached: we read output via `docker logs` (proxy-safe)
        // The sandbox image must already exist on the Docker host (built/pushed at deploy
        // time). Never let the host daemon pull images on the sandbox's behalf.
        psi.ArgumentList.Add("--pull");
        psi.ArgumentList.Add("never");
        psi.ArgumentList.Add("--name");
        psi.ArgumentList.Add(containerName);
        if (previewScope is not null)
        {
            psi.ArgumentList.Add("--label");
            psi.ArgumentList.Add($"{PreviewKindLabel}=true");
            psi.ArgumentList.Add("--label");
            psi.ArgumentList.Add($"{PreviewScopeLabel}={previewScope}");
        }
        // AGENT_SANDBOX_NETWORK: конфигурируемый сетевой режим. По умолчанию `none` — песочница
        // полностью офлайн. Ставить зависимости агенту (npm/pip/dotnet add package) можно только
        // включив сеть, и тогда это должна быть ВЫДЕЛЕННАЯ сеть (например `conexy-sandbox-net`),
        // в которой нет ни одного другого контейнера: тогда контейнер песочницы видит интернет, но
        // не имеет маршрута ни в одну из сетей приложения (backend, postgres, docker-socket-proxy).
        // `bridge` (дефолтная docker-сеть) тоже изолирован от compose-сетей, но её разделяют все
        // неуправляемые контейнеры хоста, поэтому выделенная сеть предпочтительнее.
        psi.ArgumentList.Add("--network");
        psi.ArgumentList.Add(networkOverride ?? ResolveNetwork());
        // Read-only root filesystem: the container may only write to /tmp (tmpfs) and the mounted
        // /workspace and /state. Any other write fails with EROFS.
        psi.ArgumentList.Add("--read-only");
        psi.ArgumentList.Add("--tmpfs");
        psi.ArgumentList.Add($"/tmp:rw,size={_options.Value.TmpfsSize}");
        // Drop every Linux capability and forbid gaining new privileges via setuid/setgid,
        // file capabilities or tools like sudo/su.
        psi.ArgumentList.Add("--cap-drop");
        psi.ArgumentList.Add("ALL");
        psi.ArgumentList.Add("--security-opt");
        psi.ArgumentList.Add("no-new-privileges");
        // Bound the size of any single file the agent can create (e.g. `dd`, huge logs).
        // Only applied when configured: the .NET runtime aborts with SIGXFSZ under any finite
        // RLIMIT_FSIZE, so it is disabled by default (see SandboxOptions).
        if (_options.Value.FileSizeLimitBytes > 0)
        {
            psi.ArgumentList.Add("--ulimit");
            psi.ArgumentList.Add($"fsize={_options.Value.FileSizeLimitBytes}");
        }
        // AGENT_SANDBOX_NETWORK_ISOLATION: ресурсные лимиты ниже остаются в силе и при включённой
        // сети — изоляция от хоста и ограничение ресурсов не ослабляются доступом в интернет.
        psi.ArgumentList.Add("--memory");
        psi.ArgumentList.Add(_options.Value.MemoryLimit);
        psi.ArgumentList.Add("--cpus");
        psi.ArgumentList.Add(_options.Value.CpuLimit);
        psi.ArgumentList.Add("--pids-limit");
        psi.ArgumentList.Add(_options.Value.PidsLimit.ToString());
        psi.ArgumentList.Add("--user");
        psi.ArgumentList.Add(ResolveSandboxUser());

        // AGENT_SANDBOX_SESSION_STATE: постоянное состояние сессии — HOME, кэши пакетных менеджеров
        // и всё, что агент поставил вне /workspace. Монтируется в /state, живёт между командами и
        // удаляется sweeper'ом после 10 минут простоя.
        if (!string.IsNullOrWhiteSpace(sessionStateHostPath))
        {
            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add($"{sessionStateHostPath}:/state:rw");
            foreach (var (key, value) in BuildSessionStateEnvironment())
            {
                psi.ArgumentList.Add("-e");
                psi.ArgumentList.Add($"{key}={value}");
            }
        }

        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add($"{workspaceHostPath}:/workspace:rw");
        psi.ArgumentList.Add("-w");
        psi.ArgumentList.Add("/workspace");
        psi.ArgumentList.Add(_options.Value.Image);
        psi.ArgumentList.Add("sh");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(command);

        return psi;
    }

    /// <summary>
    private Task<(int ExitCode, string Output, bool TimedOut)> StartContainerAsync(
        string command,
        string workspaceHostPath,
        string? sessionStateHostPath,
        string containerName,
        CancellationToken ct) =>
        RunDockerCommandAsync(
            BuildDockerRunStartInfo(command, workspaceHostPath, containerName, sessionStateHostPath),
            TimeSpan.FromSeconds(30),
            ct);

    /// <summary>
    /// Network mode for the sandbox container: the configured name, or <c>none</c> once we know the
    /// configured one does not exist on the host (see <see cref="DisableNetworkAfterMissingNetwork"/>).
    /// </summary>
    private string ResolveNetwork()
    {
        var configured = _options.Value.Network?.Trim();
        if (string.IsNullOrEmpty(configured) || string.Equals(configured, NoNetwork, StringComparison.Ordinal))
        {
            return NoNetwork;
        }

        return _configuredNetworkUnavailable ? NoNetwork : configured;
    }

    /// <summary>
    /// Recognises "the configured network does not exist" in a failed <c>docker run</c> and marks the
    /// network unusable for the rest of the process. Returns true exactly once, so the caller retries
    /// offline instead of failing every command on a typo.
    /// </summary>
    private bool DisableNetworkAfterMissingNetwork(string runOutput)
    {
        if (_configuredNetworkUnavailable) return false;

        var configured = _options.Value.Network?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(configured) || string.Equals(configured, NoNetwork, StringComparison.Ordinal))
        {
            return false;
        }

        if (runOutput.IndexOf("network", StringComparison.OrdinalIgnoreCase) < 0 ||
            runOutput.IndexOf("not found", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }

        _configuredNetworkUnavailable = true;
        _logger.LogWarning(
            "Sandbox network '{Network}' is not available on the Docker host; continuing with 'none' (no internet inside the sandbox, so package installs will fail). Create it with: docker network create {Network}",
            configured, configured);
        return true;
    }

    /// <summary>
    /// Environment of the sandbox container in session mode.
    /// <para>
    /// Every value is a path the sandbox itself owns — none is a secret, and nothing is inherited
    /// from the backend process (no <c>--env-file</c>, no pass-through). That property is what keeps
    /// enabling the sandbox network safe from a credential-exposure standpoint: there are simply no
    /// backend credentials inside the container to exfiltrate.
    /// </para>
    /// </summary>
    private static IEnumerable<(string Key, string Value)> BuildSessionStateEnvironment() =>
    [
        ("HOME", "/state/home"),
        ("DOTNET_CLI_HOME", "/state/home"),
        ("NPM_CONFIG_CACHE", "/state/.npm"),
        // `npm install -g` must not target the read-only node prefix.
        ("NPM_CONFIG_PREFIX", "/state/.npm-global"),
        ("XDG_CACHE_HOME", "/state/.cache"),
        ("XDG_DATA_HOME", "/state/.local"),
        // Python: user-site and caches inside the state directory. PIP_BREAK_SYSTEM_PACKAGES lifts
        // Debian's PEP 668 guard, which otherwise refuses `pip install` outright, and PIP_USER makes
        // it install into ~/.local instead of the read-only system site-packages.
        ("PYTHONUSERBASE", "/state/.local"),
        ("PIP_CACHE_DIR", "/state/.cache/pip"),
        ("PIP_USER", "1"),
        ("PIP_BREAK_SYSTEM_PACKAGES", "1"),
        ("PYTHONDONTWRITEBYTECODE", "1"),
        // Console scripts installed by pip/npm land in these bin directories. The remaining entries
        // mirror the image's PATH (see docker/sandbox/Dockerfile) so node/dotnet stay reachable.
        ("PATH", "/state/.local/bin:/state/.npm-global/bin:/opt/nodejs/bin:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"),
    ];

    /// <summary>Docker <c>--user</c> value for the sandbox container.
    /// <para>
    /// AGENT_SANDBOX_SESSION_STATE: defaults to the backend's own effective uid instead of a
    /// hard-coded <c>1000:1000</c>. The workspace directory is bind-mounted from the host and is
    /// owned by the backend user, so a sandbox running as a different uid can read the files but not
    /// write them — which is exactly the <c>EACCES</c> on <c>node_modules</c> and package caches the
    /// agent used to hit. Running as the same uid makes the mount writable without making anything
    /// world-writable on the host.
    /// </para>
    /// </summary>
    private string ResolveSandboxUser()
    {
        var configured = _options.Value.User?.Trim();
        if (!string.IsNullOrEmpty(configured))
        {
            return configured;
        }

        var uid = TryGetEffectiveUid();
        return uid is null ? "1000:1000" : $"{uid}:{uid}";
    }

    /// <summary>Effective uid of this process, or null on platforms without libc (Windows dev).</summary>
    private static uint? TryGetEffectiveUid()
    {
        if (OperatingSystem.IsWindows()) return null;

        try
        {
            return geteuid();
        }
        catch
        {
            return null;
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "geteuid", SetLastError = false)]
    private static extern uint geteuid();

    private static ProcessStartInfo BuildDockerWaitStartInfo(string containerName)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "docker",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("wait");
        psi.ArgumentList.Add(containerName);
        return psi;
    }

    private static ProcessStartInfo BuildDockerLogsStartInfo(string containerName)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "docker",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("logs");
        psi.ArgumentList.Add(containerName);
        return psi;
    }

    private async Task<string> ReadLogsAsync(string containerName, CancellationToken ct)
    {
        var result = await RunDockerCommandAsync(BuildDockerLogsStartInfo(containerName), TimeSpan.FromSeconds(30), ct);
        return result.Output.TrimEnd('\n');
    }

    private static async Task KillContainerAsync(string containerName, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "docker",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("kill");
            psi.ArgumentList.Add(containerName);

            using var process = new Process { StartInfo = psi };
            process.Start();
            await process.WaitForExitAsync(ct);
        }
        catch
        {
            // Best-effort: the container may have already exited.
        }
    }

    private static async Task TryRemoveContainerAsync(string containerName)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "docker",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("rm");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add(containerName);

            using var process = new Process { StartInfo = psi };
            process.Start();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await process.WaitForExitAsync(cts.Token);
        }
        catch
        {
            // Best-effort cleanup; the container may already be gone.
        }
    }

    /// <summary>Runs a docker CLI subprocess, capturing combined stdout/stderr and exit code.</summary>
    private static async Task<(int ExitCode, string Output, bool TimedOut)> RunDockerCommandAsync(
        ProcessStartInfo psi,
        TimeSpan timeout,
        CancellationToken ct,
        int? maxOutputChars = null)
    {
        using var process = new Process { StartInfo = psi };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return (-1, ex.Message, false);
        }

        var stdoutTask = ReadProcessOutputAsync(process.StandardOutput, maxOutputChars);
        var stderrTask = ReadProcessOutputAsync(process.StandardError, maxOutputChars);

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryKill(process);
            await DrainProcessAsync(process, stdoutTask, stderrTask);
            throw;
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            TryKill(process);
            await DrainProcessAsync(process, stdoutTask, stderrTask);
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        return (process.ExitCode, CombineOutput(stdout, stderr), timedOut);
    }

    private static async Task<string> ReadProcessOutputAsync(StreamReader reader, int? limit)
    {
        if (limit is not int cap) return await reader.ReadToEndAsync();
        var buffer = new char[4096];
        var output = new StringBuilder(Math.Min(cap, 4096));
        while (await reader.ReadAsync(buffer.AsMemory()) is var count && count != 0)
        {
            // Keep draining after the cap: a full pipe must not keep docker running.
            output.Append(buffer, 0, Math.Min(count, cap - output.Length));
        }
        return output.ToString();
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best-effort.
        }
    }

    private static async Task DrainProcessAsync(Process process, Task<string> stdoutTask, Task<string> stderrTask)
    {
        try
        {
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(grace.Token);
        }
        catch
        {
            // Ignore: the docker client may lag the killed container.
        }

        try { await stdoutTask; } catch { /* drained */ }
        try { await stderrTask; } catch { /* drained */ }
    }

    private static int ParseExitCode(string waitOutput)
    {
        if (int.TryParse(waitOutput.Trim(), out var code))
            return code;

        return -1;
    }

    private static string CombineOutput(string stdout, string stderr)
    {
        if (string.IsNullOrEmpty(stderr)) return stdout;
        if (string.IsNullOrEmpty(stdout)) return stderr;
        return stdout.TrimEnd('\n') + "\n" + stderr;
    }
}
