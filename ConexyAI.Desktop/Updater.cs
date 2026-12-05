using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace ConexyAI.Desktop;

/// <summary>
/// Самообновление: версию берём с сервера (он знает последний релиз), exe скачиваем по ссылке с сервера.
/// На Windows занятый exe не перезаписывается «на месте»: скачанный файл передаётся скрытой команде
/// <see cref="ApplyUpdateFlag"/> того же exe. Она дожидается выхода текущего процесса, атомарно подменяет
/// файл, проверяет размер/SHA-256, пишет журнал рядом с exe и запускает новую версию.
/// </summary>
public static class Updater
{
    public const string SkipFlag = "--no-update";

    // UPDATE_INTEGRITY: ссылку на exe даёт сервер, а серверу мы не доверяем. Принимаем только https с GitHub
    // и сверяем SHA-256 с digest ассета релиза из GitHub API (независимый от сервера источник). Нет digest или
    // не совпал — обновление отклоняется. Защита от взлома самого репозитория GitHub это не даёт.
    private static readonly string[] AllowedDownloadHosts =
        ["github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"];
    private const string ReleasesApi = "https://api.github.com/repos/rem1xzov/ConexyAI/releases?per_page=20";
    private const string ReleasesPage = "https://github.com/rem1xzov/ConexyAI/releases";
    private const int MaxRedirects = 5;

    internal static bool IsAllowedDownloadUrl(Uri? uri) => IsAllowedDownloadUrl(uri, signedManifest: false);

    /// <summary>
    /// Для подписанного манифеста доверие даёт подпись, а не хост: разрешаем любой https на 443
    /// (своё зеркало, CDN, S3). Для GitHub-фолбэка — только известные хосты.
    /// </summary>
    internal static bool IsAllowedDownloadUrl(Uri? uri, bool signedManifest) =>
        uri is { IsAbsoluteUri: true, Scheme: "https" } && uri.IsDefaultPort
        && (signedManifest || AllowedDownloadHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Ожидаемый SHA-256 (hex) ассета с таким <c>browser_download_url</c> или null, если такого ассета/digest нет.
    /// <para>
    /// ASSET_BY_URL: сверяем по ССЫЛКЕ, а не по имени файла. Имя ассета менялось (conexy-win-x64.exe → conexy.exe),
    /// и жёсткая проверка имени ломала обновление ровно в момент переименования: сервер уже отдаёт новую ссылку,
    /// а старый клиент ищет ассет со старым именем и не находит ничего. Ссылка с GitHub однозначно указывает
    /// на релиз и файл, а контрольная сумма всё равно сверяется.
    /// </para>
    /// </summary>
    private static async Task<string?> ExpectedSha256Async(string url, string version, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ConexyAI-Desktop/" + Ui.Version);
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        using var doc = JsonDocument.Parse(await http.GetStringAsync(ReleasesApi, ct));
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var release in doc.RootElement.EnumerateArray())
        {
            // UPDATE_RELEASE_BINDING: ссылка и digest должны принадлежать именно тому релизу,
            // версию которого обещал сервер, иначе возможен downgrade через старый ассет.
            if (!release.TryGetProperty("tag_name", out var tag)
                || !Version.TryParse((tag.GetString() ?? string.Empty).TrimStart('v'), out var releaseVersion)
                || Norm(releaseVersion) != Norm(Version.Parse(version)))
                continue;
            if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var asset in assets.EnumerateArray())
            {
                if (!asset.TryGetProperty("browser_download_url", out var link) || link.GetString() != url)
                    continue;
                // RID binding: an asset for another OS/architecture has a valid GitHub digest too.
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                var rid = UpdateSigning.CurrentRid;
                var extension = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
                var canonicalNames = rid == "win-x64"
                    ? new[] { "conexy.exe", "conexy-win-x64.exe" }
                    : new[] { $"conexy-{rid}{extension}" };
                if (name is null || !canonicalNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    continue;
                var digest = asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                if (digest is null || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    return null;
                var hex = digest["sha256:".Length..].ToLowerInvariant();
                return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? hex : null;
            }
        }
        return null;
    }

    private static async Task<string> Sha256Async(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
    }

    private static string? ExePath =>
        Environment.ProcessPath is { } p && !Path.GetFileNameWithoutExtension(p).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? p
            : null;

    public static void CleanupOld()
    {
        try
        {
            if (ExePath is { } exe && File.Exists(exe + ".old"))
                File.Delete(exe + ".old");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Проверка обновления. Сначала — подписанный манифест на своём домене
    /// (<c>{сервер}/downloads/latest.json</c>), затем — GitHub-релиз с digest из GitHub API.
    /// </summary>
    public static async Task<ClientInfo?> CheckAsync(ServerClient server)
    {
        if (ExePath is null)
            return null;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var info = await server.GetClientInfoAsync(cts.Token);
            if (!Version.TryParse(Ui.Version, out var currentVersion))
                return null;
            var current = Norm(currentVersion);

            // UPDATE_MIRROR: подписанный манифест важнее того, что ответил сервер.
            try
            {
                if (await MirrorAsync(server.BaseUrl, current, cts.Token) is { } mirror)
                    return mirror;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                // Зеркала нет / оно недоступно — работаем как раньше, через GitHub.
            }

            if (info?.Version is null || info.DownloadUrl is null)
                return null;
            return Version.TryParse(info.Version, out var latest) && Norm(latest) > current
                ? info
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>0.9.11 и 0.9.11.0 — одна версия: без нормализации Version считает «0.9.11.0» новее «0.9.11».</summary>
    private static Version Norm(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    /// <summary>
    /// latest.json с зеркала: версия должна быть новее, подпись — валидной, файл для текущего RID —
    /// на https. Ошибка подписи — это отсутствие обновления, а не повод взять что-то другое с того же хоста.
    /// </summary>
    private static async Task<ClientInfo?> MirrorAsync(string baseUrl, Version current, CancellationToken ct)
    {
        var url = Environment.GetEnvironmentVariable("CONEXY_UPDATE_MANIFEST") is { Length: > 0 } custom
            ? custom
            : baseUrl.TrimEnd('/') + "/downloads/latest.json";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var manifestUri) || !IsAllowedDownloadUrl(manifestUri, signedManifest: true))
            return null;

        using var http = CreateHttpClient(TimeSpan.FromSeconds(6));
        var json = await http.GetStringAsync(manifestUri, ct);
        var manifest = UpdateSigning.Parse(json);
        if (manifest is null || !UpdateSigning.Verify(manifest))
            return null;
        if (!Version.TryParse(manifest.Version, out var latest) || Norm(latest) <= current)
            return null;
        if (!manifest.Files.TryGetValue(UpdateSigning.CurrentRid, out var file)
            || !Uri.TryCreate(file.Url, UriKind.Absolute, out var fileUri)
            || !IsAllowedDownloadUrl(fileUri, signedManifest: true)
            || file.Sha256.Length != 64
            || !file.Sha256.All(Uri.IsHexDigit))
            return null;
        return new ClientInfo(file.Url, manifest.Version, Sha256: file.Sha256.ToLowerInvariant());
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10), AllowAutoRedirect = true };
        if (NetProxy.FromUrl(ClientConfig.LoadHttpProxy()) is { } proxy)
        {
            handler.Proxy = proxy;
            handler.UseProxy = true;
        }
        return new HttpClient(handler) { Timeout = timeout };
    }

    /// <summary>Служебный вход для проверки докачки: conexy downloadtest &lt;url&gt; &lt;файл&gt; &lt;версия&gt;.</summary>
    public static Task<bool> TestDownload(string url, string target, string version) => DownloadResumableAsync(url, target, version);

    // INTERNAL_UPDATE_HANDOFF: скрытая команда того же exe. В справку не входит и подкомандой не считается —
    // её запускает только ApplyAsync, чтобы подменить занятый exe после выхода текущего процесса.
    // Это не граница безопасности: команда делает ровно то, что пользователь и так может сделать сам —
    // подменить принадлежащий ему файл и запустить его от своего имени.
    internal const string ApplyUpdateFlag = "--apply-update";
    private const string Sha256Option = "--sha256";
    private const string RelaunchOption = "--relaunch";

    // Коды выхода скрытой команды: по ним журнал и ручной запуск понимают, чем закончилась замена.
    internal const int ApplyExitOk = 0;
    internal const int ApplyExitUnexpected = 1;
    internal const int ApplyExitInvalidArguments = 2;
    internal const int ApplyExitParentStillRunning = 3;
    internal const int ApplyExitReplaceFailed = 4;
    internal const int ApplyExitVerifyFailed = 5;
    internal const int ApplyExitRelaunchFailed = 6;

    /// <summary>
    /// Аргументы скрытой команды: <c>--apply-update &lt;parentPid&gt; &lt;source&gt; &lt;target&gt;
    /// [--sha256 &lt;hex&gt;] [--relaunch &lt;аргументы новой версии...&gt;]</c>.
    /// Пустой <see cref="RelaunchArgs"/> — не перезапускать приложение (режим updatetest).
    /// </summary>
    internal sealed record ApplyUpdateCommand(
        int ParentPid, string SourcePath, string TargetPath, string? ExpectedSha256, string[] RelaunchArgs);

    private static readonly TimeSpan HandoffStartupProbe = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ParentExitTimeout = TimeSpan.FromSeconds(30);
    private const long MaxUpdateLogBytes = 256 * 1024;
    // Бэкофф на случай, если exe ещё подерживают антивирус или проводник: попытки ограничены ~6 секундами.
    private static readonly TimeSpan[] ReplaceRetryDelays =
        [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(250),
         TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2)];

    /// <summary>Служебный вход для проверки замены: conexy updatetest &lt;цель&gt; &lt;новый файл&gt;.</summary>
    public static async Task<int?> TestScheduleAsync(string target, string fresh)
    {
        var runner = ExePath;
        if (runner is null)
        {
            Ui.Error("updatetest работает только из собранного conexy.exe.");
            return null;
        }
        target = Path.GetFullPath(target);
        fresh = Path.GetFullPath(fresh);
        if (!File.Exists(fresh))
        {
            Ui.Error("Нет нового файла: " + fresh);
            return null;
        }
        if (!string.Equals(Path.GetDirectoryName(target), Path.GetDirectoryName(fresh), PathComparison))
        {
            Ui.Error("Новый файл должен лежать в той же папке, что и заменяемый: " + target);
            return null;
        }
        // Проверяем только замену, без перезапуска цели: запускать произвольный файл из теста не нужно.
        var error = await HandoffAsync(runner, target, fresh, expectedSha256: null, launchArgs: []);
        if (error is not null)
        {
            Ui.Error("Не удалось запустить замену: " + error);
            return null;
        }
        Console.WriteLine("Замена файла запущена отдельным процессом и выполнится после выхода текущего. " +
                          "Итог — в журнале: " + target + ".update.log");
        return 0;
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static bool IsApplyUpdateCommand(string[] args) =>
        args.Length > 0 && args[0].Equals(ApplyUpdateFlag, StringComparison.Ordinal);

    /// <summary>
    /// Разбор аргументов скрытой команды. Проверяется только форма (pid, абсолютные пути, SHA-256):
    /// существование файлов и права проверяет уже сам процесс замены, поэтому разбор тестируется без ФС.
    /// </summary>
    internal static ApplyUpdateCommand? ParseApplyUpdateArgs(string[] args, out string error)
    {
        error = string.Empty;
        if (!IsApplyUpdateCommand(args))
        {
            error = "ожидалась команда " + ApplyUpdateFlag;
            return null;
        }
        if (args.Length < 4)
        {
            error = $"нужны три аргумента: {ApplyUpdateFlag} <parentPid> <source> <target>";
            return null;
        }
        if (!int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parentPid) || parentPid <= 0)
        {
            error = "parentPid должен быть положительным целым числом";
            return null;
        }
        if (!Path.IsPathFullyQualified(args[2]) || !Path.IsPathFullyQualified(args[3]))
        {
            error = "пути source и target должны быть абсолютными";
            return null;
        }
        string source;
        string target;
        try
        {
            source = Path.GetFullPath(args[2]);
            target = Path.GetFullPath(args[3]);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            error = "неверный путь: " + ex.Message;
            return null;
        }
        if (string.Equals(source, target, PathComparison))
        {
            error = "source и target — один и тот же файл";
            return null;
        }
        // Обе стороны должны лежать в одной папке: File.Move в пределах тома — атомарное переименование.
        var sourceDir = Path.GetDirectoryName(source);
        var targetDir = Path.GetDirectoryName(target);
        if (sourceDir is null || targetDir is null || !string.Equals(sourceDir, targetDir, PathComparison))
        {
            error = "новый файл должен лежать в той же папке, что и заменяемый";
            return null;
        }

        string? sha256 = null;
        var relaunch = new List<string>();
        for (var i = 4; i < args.Length; i++)
        {
            if (args[i].Equals(Sha256Option, StringComparison.Ordinal))
            {
                if (i + 1 >= args.Length)
                {
                    error = $"после {Sha256Option} нужен SHA-256";
                    return null;
                }
                var hex = args[++i];
                if (hex.Length != 64 || !hex.All(Uri.IsHexDigit))
                {
                    error = "SHA-256 должен быть 64 hex-символа";
                    return null;
                }
                sha256 = hex.ToLowerInvariant();
                continue;
            }
            if (args[i].Equals(RelaunchOption, StringComparison.Ordinal))
            {
                // Всё после --relaunch — аргументы новой версии, их содержимое не разбираем.
                relaunch.AddRange(args[(i + 1)..]);
                break;
            }
            error = "неизвестный аргумент: " + args[i];
            return null;
        }

        return new ApplyUpdateCommand(parentPid, source, target, sha256, relaunch.ToArray());
    }

    /// <summary>
    /// Аргументы скрытого процесса замены. Строитель и <see cref="ParseApplyUpdateArgs"/> — один контракт:
    /// тест проверяет, что собранный список разбирается ребёнком обратно в те же значения.
    /// </summary>
    internal static string[] BuildApplyUpdateArguments(
        int parentPid, string source, string target, string? expectedSha256, IReadOnlyList<string> relaunchArgs)
    {
        var arguments = new List<string>
        {
            ApplyUpdateFlag,
            parentPid.ToString(CultureInfo.InvariantCulture),
            source,
            target,
        };
        if (expectedSha256 is { Length: 64 })
        {
            arguments.Add(Sha256Option);
            arguments.Add(expectedSha256.ToLowerInvariant());
        }
        arguments.Add(RelaunchOption);
        arguments.AddRange(relaunchArgs);
        return arguments.ToArray();
    }

    /// <summary>
    /// Запускает скрытый процесс того же exe, который и выполнит замену. Возвращает null, если процесс
    /// принял работу, или текст ошибки. Ждать его завершения нельзя: он ждёт нашего выхода, поэтому
    /// наблюдаем только мгновенный отказ (плохие аргументы) — его ещё можно показать пользователю.
    /// </summary>
    private static async Task<string?> HandoffAsync(
        string runnerExe, string target, string fresh, string? expectedSha256, string[] launchArgs)
    {
        var psi = new ProcessStartInfo(runnerExe)
        {
            UseShellExecute = false,   // в связке с CreateNoWindow окно обновления не появляется
            CreateNoWindow = true,
        };
        foreach (var argument in BuildApplyUpdateArguments(
                     Environment.ProcessId, Path.GetFullPath(fresh), Path.GetFullPath(target), expectedSha256, launchArgs))
            psi.ArgumentList.Add(argument);

        Process? child;
        try
        {
            child = Process.Start(psi);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException
                                       or UnauthorizedAccessException or InvalidOperationException)
        {
            return "не удалось запустить процесс замены: " + ex.Message;
        }
        if (child is null)
            return "не удалось запустить процесс замены";

        using (child)
        {
            try
            {
                using var probe = new CancellationTokenSource(HandoffStartupProbe);
                await child.WaitForExitAsync(probe.Token);
            }
            catch (OperationCanceledException)
            {
                return null; // процесс жив и ждёт нашего выхода — handoff принят
            }
            return child.ExitCode == ApplyExitOk
                ? null
                : $"процесс замены завершился с кодом {child.ExitCode}; журнал: {target}.update.log";
        }
    }

    /// <summary>
    /// Скрытая команда замены (Program.cs вызывает до Ui.Init/конфига/входа). Коды выхода:
    /// 0 — успех; 1 — неожиданная ошибка; 2 — неверные аргументы; 3 — текущий процесс не вышел вовремя;
    /// 4 — замена не удалась; 5 — заменённый файл не прошёл проверку; 6 — не удалось запустить новую версию.
    /// </summary>
    internal static async Task<int> RunApplyUpdateAsync(string[] args)
    {
        var command = ParseApplyUpdateArgs(args, out var parseError);
        if (command is null)
        {
            TryWriteStderr("[apply-update] " + parseError);
            return ApplyExitInvalidArguments;
        }

        var logPath = command.TargetPath + ".update.log";
        try
        {
            return await ApplyUpdateAsync(command, logPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UpdateLog(logPath, "НЕОЖИДАННАЯ ОШИБКА: " + ex.GetType().Name + ": " + ex.Message);
            if (command.RelaunchArgs.Length > 0 && !IsProcessAlive(command.ParentPid))
                RelaunchAfterFailure(command, logPath);
            return ApplyExitUnexpected;
        }
    }

    private static async Task<int> ApplyUpdateAsync(ApplyUpdateCommand command, string logPath)
    {
        UpdateLog(logPath, $"старт: parent={command.ParentPid}, source=\"{command.SourcePath}\", target=\"{command.TargetPath}\", " +
                           $"sha256={command.ExpectedSha256 ?? "нет"}, relaunch=[{string.Join(", ", command.RelaunchArgs)}]");

        if (!File.Exists(command.SourcePath))
            return FailApply(command, logPath, ApplyExitReplaceFailed, "нового файла нет: " + command.SourcePath);

        long expectedSize;
        try
        {
            expectedSize = new FileInfo(command.SourcePath).Length;
            if (expectedSize == 0)
                return FailApply(command, logPath, ApplyExitReplaceFailed, "новый файл пустой — замена отменена");
            if (!await LooksLikeExecutableFileAsync(command.SourcePath))
                return FailApply(command, logPath, ApplyExitReplaceFailed, "новый файл не похож на исполняемый — замена отменена");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FailApply(command, logPath, ApplyExitReplaceFailed, "не удалось прочитать новый файл: " + ex.Message);
        }

        switch (await WaitForParentExitAsync(command.ParentPid, ParentExitTimeout))
        {
            case ParentWait.StillRunning:
                return FailApply(command, logPath, ApplyExitParentStillRunning,
                    $"процесс {command.ParentPid} не завершился за {ParentExitTimeout.TotalSeconds:0} с; новый файл оставлен для повтора");
            case ParentWait.CannotObserve:
                return FailApply(command, logPath, ApplyExitParentStillRunning,
                    $"не удалось дождаться процесса {command.ParentPid}; новый файл оставлен для повтора");
        }
        UpdateLog(logPath, "текущий процесс завершился — заменяю файл");

        var replace = await ReplaceWithRetryAsync(command.SourcePath, command.TargetPath);
        if (!replace.Ok)
            return FailApply(command, logPath, ApplyExitReplaceFailed,
                "не удалось заменить файл: " + (replace.Error ?? "неизвестная ошибка"));
        UpdateLog(logPath, $"файл заменён ({expectedSize} байт), прежняя версия: \"{command.TargetPath}.old\"");

        var verifyError = await VerifyReplacedAsync(command.TargetPath, expectedSize, command.ExpectedSha256);
        if (verifyError is not null)
        {
            var rollbackError = RollbackReplace(command.TargetPath);
            UpdateLog(logPath, "проверка не прошла: " + verifyError +
                               (rollbackError is null ? "; прежняя версия восстановлена" : "; откат не удался: " + rollbackError));
            return FailApply(command, logPath, ApplyExitVerifyFailed, "заменённый файл не прошёл проверку");
        }
        UpdateLog(logPath, command.ExpectedSha256 is null
            ? "проверка пройдена: размер совпал"
            : "проверка пройдена: размер и SHA-256 совпали");

        if (command.RelaunchArgs.Length == 0)
        {
            UpdateLog(logPath, "готово: замена выполнена, перезапуск не требовался");
            return ApplyExitOk;
        }

        var relaunchError = StartDetached(command.TargetPath, command.RelaunchArgs);
        if (relaunchError is not null)
        {
            UpdateLog(logPath, "замена выполнена, но новую версию запустить не удалось: " + relaunchError);
            // Пользователь не должен остаться без приложения: пробуем вернуть прежнюю версию.
            var backup = command.TargetPath + ".old";
            if (File.Exists(backup))
            {
                var fallbackError = StartDetached(backup, WithoutUpdatedFlag(command.RelaunchArgs));
                UpdateLog(logPath, fallbackError is null
                    ? "запущена прежняя версия"
                    : "прежнюю версию тоже запустить не удалось: " + fallbackError);
            }
            return ApplyExitRelaunchFailed;
        }
        UpdateLog(logPath, "готово: файл заменён, новая версия запущена");
        return ApplyExitOk;
    }

    /// <summary>Ошибка: пишем её и, если текущий процесс уже вышел, возвращаем окно прежней версией.</summary>
    private static int FailApply(ApplyUpdateCommand command, string logPath, int exitCode, string message)
    {
        UpdateLog(logPath, "ОШИБКА: " + message);
        if (command.RelaunchArgs.Length > 0 && !IsProcessAlive(command.ParentPid))
            RelaunchAfterFailure(command, logPath);
        return exitCode;
    }

    private enum ParentWait
    {
        Exited,
        StillRunning,
        CannotObserve,
    }

    /// <summary>
    /// OS-ожидание выхода родительского процесса: без sleep-циклов и ping. Если процесса уже нет —
    /// это не ошибка: child мог стартовать, когда текущий процесс успел завершиться.
    /// </summary>
    private static async Task<ParentWait> WaitForParentExitAsync(int parentPid, TimeSpan timeout)
    {
        Process parent;
        try
        {
            parent = Process.GetProcessById(parentPid);
        }
        catch (ArgumentException)
        {
            return ParentWait.Exited;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return ParentWait.CannotObserve;
        }

        using (parent)
        {
            try
            {
                using var cts = new CancellationTokenSource(timeout);
                await parent.WaitForExitAsync(cts.Token);
                return ParentWait.Exited;
            }
            catch (OperationCanceledException)
            {
                return ParentWait.StillRunning;
            }
            catch (InvalidOperationException)
            {
                return ParentWait.CannotObserve;
            }
        }
    }

    private sealed record ReplaceResult(bool Ok, string? Error);

    private static async Task<ReplaceResult> ReplaceWithRetryAsync(string source, string target)
    {
        var backup = target + ".old";
        string? lastError = null;
        for (var attempt = 0; attempt <= ReplaceRetryDelays.Length; attempt++)
        {
            if (TryReplaceOnce(source, target, backup, out var error))
                return new ReplaceResult(true, null);
            lastError = error;
            if (attempt == ReplaceRetryDelays.Length)
                break;
            await Task.Delay(ReplaceRetryDelays[attempt]);
        }

        // Все попытки провалились: если target остался отсутствующим, а резервная копия есть — возвращаем её.
        if (!File.Exists(target) && File.Exists(backup))
        {
            try
            {
                File.Move(backup, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastError += $"; вернуть прежнюю версию не удалось ({ex.Message}), она лежит в {backup}";
            }
        }
        return new ReplaceResult(false, lastError ?? "неизвестная ошибка");
    }

    /// <summary>
    /// Одна попытка атомарной замены: target → target.old, source → target. Если второй шаг не прошёл
    /// (антивирус держит файл), прежняя версия возвращается на место — целевой exe не должен исчезнуть.
    /// Тесты вызывают этот шов напрямую, без процессов.
    /// </summary>
    internal static bool TryReplaceOnce(string source, string target, out string error) =>
        TryReplaceOnce(source, target, target + ".old", out error);

    private static bool TryReplaceOnce(string source, string target, string backup, out string error)
    {
        error = string.Empty;
        if (!File.Exists(source))
        {
            error = "новый файл не найден: " + source;
            return false;
        }

        try
        {
            // Прошлая попытка могла успеть унести target в backup — возвращаем его перед новой попыткой.
            if (!File.Exists(target) && File.Exists(backup))
                File.Move(backup, target);
            if (File.Exists(target))
                File.Move(target, backup, overwrite: true);   // запущенный exe Windows переименовать можно
            try
            {
                File.Move(source, target, overwrite: true);
            }
            catch
            {
                // Второй шаг не прошёл — возвращаем прежнюю версию, чтобы не оставить пользователя без exe.
                if (!File.Exists(target) && File.Exists(backup))
                    File.Move(backup, target);
                throw;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    private static string? RollbackReplace(string target)
    {
        var backup = target + ".old";
        if (!File.Exists(backup))
            return "прежней версии для отката нет";
        try
        {
            File.Move(backup, target, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.GetType().Name + ": " + ex.Message;
        }
    }

    private static async Task<string?> VerifyReplacedAsync(string target, long expectedSize, string? expectedSha256)
    {
        if (!File.Exists(target))
            return "заменённый файл не найден";
        var size = new FileInfo(target).Length;
        if (size != expectedSize)
            return $"размер заменённого файла {size} не совпал с ожидаемым {expectedSize}";
        if (expectedSha256 is { Length: 64 })
        {
            var actual = await Sha256Async(target);
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                return "SHA-256 заменённого файла не совпал";
        }
        return null;
    }

    private static async Task<bool> LooksLikeExecutableFileAsync(string path)
    {
        var header = new byte[4];
        // FileShare.ReadWrite | Delete: антивирус может сканировать только что скачанный файл.
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var read = await stream.ReadAsync(header);
        return LooksLikeExecutable(header.AsSpan(0, read));
    }

    /// <summary>--updated больше не правда, если обновление не применилось: новую версию с ним не запускаем.</summary>
    private static string[] WithoutUpdatedFlag(IReadOnlyList<string> args) =>
        args.Where(a => !a.Equals("--updated", StringComparison.Ordinal)).ToArray();

    private static void RelaunchAfterFailure(ApplyUpdateCommand command, string logPath)
    {
        var backup = command.TargetPath + ".old";
        var exe = File.Exists(command.TargetPath) ? command.TargetPath
            : File.Exists(backup) ? backup
            : null;
        if (exe is null)
        {
            UpdateLog(logPath, "запускать нечего: exe не найден");
            return;
        }
        var error = StartDetached(exe, WithoutUpdatedFlag(command.RelaunchArgs));
        UpdateLog(logPath, error is null
            ? "запущена прежняя версия из \"" + exe + "\""
            : "не удалось запустить приложение: " + error);
    }

    /// <summary>
    /// Запуск приложения после замены. Консоль скрытого updater'а отсоединяем: иначе новая версия
    /// унаследует невидимую консоль и останется без окна — из процесса без консоли Windows создаёт своё.
    /// </summary>
    private static string? StartDetached(string exe, IReadOnlyList<string> args)
    {
        DetachConsole();
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
            foreach (var argument in args)
                psi.ArgumentList.Add(argument);
            using var started = Process.Start(psi);
            return started is null ? "процесс не запустился" : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return ex.GetType().Name + ": " + ex.Message;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    private static void DetachConsole()
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            _ = FreeConsole();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return true; // процесс есть, но недоступен — считаем живым, чтобы не запустить второй экземпляр
        }
    }

    /// <summary>Журнал обновления рядом с exe (append): при скрытом процессе это единственный след результата.</summary>
    private static void UpdateLog(string logPath, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [apply-update] {message}";
        try
        {
            if (File.Exists(logPath) && new FileInfo(logPath).Length > MaxUpdateLogBytes)
                File.WriteAllText(logPath, string.Empty);
            File.AppendAllText(logPath, line + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Папка только для чтения: журнал не пишем, но замену это не должно останавливать.
        }
        TryWriteStderr(line);
    }

    private static void TryWriteStderr(string message)
    {
        try
        {
            Console.Error.WriteLine(message);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    private const int MaxAttempts = 20;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Скачивание с докачкой. Соединение с GitHub из России часто рвётся на середине 80-мегабайтного файла
    /// («unexpected EOF», «response ended prematurely»), и скачивание с нуля не доходило до конца. Теперь при обрыве
    /// запрашиваем остаток (HTTP Range), а частичный файл переживает и перезапуск клиента (помечен версией).
    /// </summary>
    private static async Task<bool> DownloadResumableAsync(string url, string target, string version, bool signedManifest = false)
    {
        var marker = target + ".version";
        if (File.Exists(target) && (!File.Exists(marker) || File.ReadAllText(marker).Trim() != version))
            File.Delete(target); // кусок другой версии — докачивать нельзя
        File.WriteAllText(marker, version);

        // UPDATE_INTEGRITY: редиректы (github.com → *.githubusercontent.com) вручную, каждый хост по белому списку.
        var handler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(20), AllowAutoRedirect = false };
        // HTTP_PROXY: скачивание обновлений тоже идёт через прокси, если он задан.
        if (NetProxy.FromUrl(ClientConfig.LoadHttpProxy()) is { } proxy)
        {
            handler.Proxy = proxy;
            handler.UseProxy = true;
        }
        using var http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan, // зависание ловит IdleTimeout на каждом чтении
        };
        long total = 0;
        var lastShown = -1;
        for (var attempt = 1; ; attempt++)
        {
            var have = File.Exists(target) ? new FileInfo(target).Length : 0;
            if (total > 0 && have >= total)
                break;
            try
            {
                using var connect = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var current = new Uri(url);
                HttpResponseMessage? hopResponse = null;
                for (var hop = 0; ; hop++)
                {
                    if (!IsAllowedDownloadUrl(current, signedManifest))
                    {
                        Ui.Error(signedManifest
                            ? $"Обновление отклонено: зеркало перенаправило на небезопасный адрес ({current.Host})."
                            : $"Обновление отклонено: адрес скачивания не с GitHub ({current.Host}).");
                        return false;
                    }
                    using var request = new HttpRequestMessage(HttpMethod.Get, current);
                    if (have > 0)
                        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
                    hopResponse = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connect.Token);
                    if ((int)hopResponse.StatusCode is not (301 or 302 or 303 or 307 or 308) || hopResponse.Headers.Location is not { } location)
                        break;
                    hopResponse.Dispose();
                    if (hop >= MaxRedirects)
                        throw new HttpRequestException("слишком много редиректов");
                    current = location.IsAbsoluteUri ? location : new Uri(current, location);
                }
                using var response = hopResponse!;
                if (have > 0 && response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    // Файл уже целиком (или кусок испорчен) — начинаем заново, если размер не известен.
                    if (total > 0 && have == total)
                        break;
                    File.Delete(target);
                    continue;
                }
                response.EnsureSuccessStatusCode();

                // Сервер проигнорировал Range и отдаёт файл с начала — пишем тоже с начала.
                var resumed = have > 0 && response.StatusCode == System.Net.HttpStatusCode.PartialContent;
                if (!resumed)
                    have = 0;
                total = response.Content.Headers.ContentRange?.Length
                        ?? (response.Content.Headers.ContentLength is { } len ? len + have : 0);

                await using var source = await response.Content.ReadAsStreamAsync();
                await using var file = new FileStream(target, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None);
                var buffer = new byte[81920];
                var done = have;
                while (true)
                {
                    using var idle = new CancellationTokenSource(IdleTimeout);
                    var read = await source.ReadAsync(buffer, idle.Token);
                    if (read == 0)
                        break;
                    await file.WriteAsync(buffer.AsMemory(0, read));
                    done += read;
                    if (total > 0 && (int)(done * 100 / total) is var pct && pct != lastShown)
                    {
                        lastShown = pct;
                        Console.Write($"\r  {pct}%   ");
                    }
                }
                if (total == 0 || done >= total)
                    break;
                throw new IOException("соединение закрылось раньше конца файла");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && attempt < MaxAttempts)
            {
                var wait = TimeSpan.FromSeconds(Math.Min(10, attempt * 2));
                Console.Write($"\r  {Math.Max(lastShown, 0)}%  обрыв соединения, продолжаю ({attempt}/{MaxAttempts - 1})…   ");
                await Task.Delay(wait);
            }
        }
        Console.WriteLine();

        // Проверка целостности: размер и сигнатура исполняемого файла текущей ОС.
        var size = new FileInfo(target).Length;
        var header = new byte[4];
        await using (var check = File.OpenRead(target))
            _ = await check.ReadAsync(header);
        if ((total > 0 && size != total) || !LooksLikeExecutable(header))
        {
            File.Delete(target);
            Ui.Error($"Скачанный файл повреждён ({size} из {total} байт) — повторите /update.");
            return false;
        }
        File.Delete(marker);
        return true;
    }

    /// <summary>CROSS_PLATFORM: exe — MZ, Linux — ELF, macOS — Mach-O (тонкий или fat).</summary>
    internal static bool LooksLikeExecutable(ReadOnlySpan<byte> header)
    {
        if (OperatingSystem.IsWindows())
            return header.Length >= 2 && header[0] == (byte)'M' && header[1] == (byte)'Z';
        if (OperatingSystem.IsLinux())
            return header.Length >= 4 && header[0] == 0x7F && header[1] == (byte)'E' && header[2] == (byte)'L' && header[3] == (byte)'F';
        if (OperatingSystem.IsMacOS())
        {
            if (header.Length < 4)
                return false;
            var magic = (uint)(header[0] << 24 | header[1] << 16 | header[2] << 8 | header[3]);
            return magic is 0xFEEDFACE or 0xFEEDFACF or 0xCEFAEDFE or 0xCFFAEDFE or 0xCAFEBABE or 0xBEBAFECA;
        }
        return header.Length > 0;
    }

    /// <summary>
    /// Скачивает и проверяет новую версию. На Windows передаёт замену скрытому процессу и просит
    /// вызывающего завершиться (возвращает 0): только после выхода текущего процесса child подменит exe.
    /// На Unix заменяет на месте и возвращает код выхода новой версии.
    /// </summary>
    public static async Task<int?> ApplyAsync(ClientInfo info, string[] args)
    {
        var exe = ExePath;
        if (exe is null || info.DownloadUrl is null)
            return null;

        var fresh = exe + ".new";
        var signedManifest = info.Sha256 is { Length: 64 } && info.Sha256.All(Uri.IsHexDigit);
        try
        {
            // UPDATE_INTEGRITY: подписанный манифест даёт и ссылку, и SHA-256; иначе — GitHub + digest.
            if (!Uri.TryCreate(info.DownloadUrl, UriKind.Absolute, out var downloadUri)
                || !IsAllowedDownloadUrl(downloadUri, signedManifest)
                || !Version.TryParse(info.Version, out var offeredVersion)
                || !Version.TryParse(Ui.Version, out var runningVersion)
                || Norm(offeredVersion) <= Norm(runningVersion))
            {
                Ui.Error(signedManifest
                    ? "Обновление отклонено: некорректная ссылка или версия не новее установленной."
                    : "Обновление отклонено: ссылка должна вести на GitHub, а версия быть новее установленной.");
                return null;
            }

            string? expected = signedManifest ? info.Sha256!.ToLowerInvariant() : null;
            if (expected is null)
            {
                try
                {
                    using var apiCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    expected = await ExpectedSha256Async(info.DownloadUrl, info.Version!, apiCts.Token);
                }
                catch (Exception ex) when (ex is JsonException or HttpRequestException or TaskCanceledException)
                {
                    Ui.Error("Не удалось проверить обновление через GitHub API: " + ex.Message + ". Обновление пропущено.");
                    return null;
                }
                if (expected is null)
                {
                    Ui.Error($"Обновление отклонено: в указанном релизе GitHub нет исполняемого файла текущего RID с этой ссылкой и контрольной суммой SHA-256. " +
                             $"Скачайте вручную: {ReleasesPage}");
                    return null;
                }
            }

            Console.WriteLine($"Скачиваю v{info.Version}…");
            if (!await DownloadResumableAsync(info.DownloadUrl, fresh, info.Version ?? "?", signedManifest))
                return null;

            if (await Sha256Async(fresh) != expected)
            {
                File.Delete(fresh);
                Ui.Error("Обновление отклонено: SHA-256 скачанного файла не совпал с релизом GitHub. Файл удалён.");
                return null;
            }
            // Если текущий exe подписан Authenticode, новый тоже должен быть подписан. Релизы сейчас без
            // подписи — тогда проверка пропускается и целостность держится на SHA-256.
            if (OperatingSystem.IsWindows() && Authenticode.IsTrusted(exe) && !Authenticode.IsTrusted(fresh))
            {
                File.Delete(fresh);
                Ui.Error("Обновление отклонено: у новой версии нет действительной цифровой подписи.");
                return null;
            }

            // INTERNAL_UPDATE_HANDOFF: на Windows занятый exe нельзя перезаписать, поэтому замену делает
            // отдельный процесс этого же exe: он дождётся нашего выхода, атомарно подменит файл (с бэкоффом
            // на антивирус/блокировку), проверит SHA-256, допишет журнал рядом с exe и запустит новую версию.
            // Никаких .cmd и ping-пауз.
            var launchArgs = args;
            if (!args.Contains(SkipFlag))
                launchArgs = [.. args, SkipFlag];

            if (!OperatingSystem.IsWindows())
            {
                // Unix: запущенный файл можно переименовать на месте, а перезапуск из отдельного процесса
                // отнял бы терминал у оболочки. Поэтому там остаётся прямая замена и ожидание новой версии.
                try
                {
                    File.Move(exe, exe + ".old", overwrite: true);
                    File.Move(fresh, exe);
                }
                catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
                {
                    if (!File.Exists(exe) && File.Exists(exe + ".old"))
                        File.Move(exe + ".old", exe);
                    throw;
                }
                Console.WriteLine($"Обновлено до v{info.Version}. Запускаю…\n");
                var relaunch = new ProcessStartInfo(exe) { UseShellExecute = false };
                foreach (var a in launchArgs)
                    relaunch.ArgumentList.Add(a);
                using var started = Process.Start(relaunch);
                if (started is null)
                    return 0;
                await started.WaitForExitAsync();
                return started.ExitCode;
            }

            var handoffError = await HandoffAsync(exe, exe, fresh, expected, launchArgs);
            if (handoffError is not null)
            {
                Ui.Error("Не удалось передать замену файла процессу обновления: " + handoffError);
                return null;
            }
            Console.WriteLine($"Новая версия v{info.Version} скачана. После закрытия окна файл будет заменён, и она откроется заново.");
            return 0;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // Скачанную часть не удаляем: следующий /update докачает её с того же места.
            Ui.Error("Не удалось обновиться: " + ex.Message + " — повторите /update, скачивание продолжится с того же места.");
            return null;
        }
    }

    /// <summary>UPDATE_INTEGRITY: проверка подписи Authenticode через WinVerifyTrust (без UI и без проверки отзыва онлайн).</summary>
    private static class Authenticode
    {
        private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

        [StructLayout(LayoutKind.Sequential)]
        private struct WintrustFileInfo
        {
            public uint cbStruct;
            public IntPtr pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WintrustData
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }

        [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
        private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WintrustData data);

        public static bool IsTrusted(string path)
        {
            var filePath = Marshal.StringToCoTaskMemUni(path);
            var fileInfo = new WintrustFileInfo { cbStruct = (uint)Marshal.SizeOf<WintrustFileInfo>(), pcwszFilePath = filePath };
            var pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WintrustFileInfo>());
            try
            {
                Marshal.StructureToPtr(fileInfo, pFile, false);
                var data = new WintrustData
                {
                    cbStruct = (uint)Marshal.SizeOf<WintrustData>(),
                    dwUIChoice = 2,          // WTD_UI_NONE
                    fdwRevocationChecks = 0, // WTD_REVOKE_NONE
                    dwUnionChoice = 1,       // WTD_CHOICE_FILE
                    pFile = pFile,
                    dwStateAction = 1,       // WTD_STATEACTION_VERIFY
                };
                var action = GenericVerifyV2;
                var result = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
                data.dwStateAction = 2;      // WTD_STATEACTION_CLOSE
                WinVerifyTrust(new IntPtr(-1), ref action, ref data);
                return result == 0;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(pFile);
                Marshal.FreeCoTaskMem(filePath);
            }
        }
    }
}
