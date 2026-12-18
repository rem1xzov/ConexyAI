using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text;

namespace ConexyAI.Desktop.Tools;

/// <summary>
/// Инструменты ПК за пределами рабочей папки: фоновые процессы (dev-серверы, БД, docker), HTTP к localhost,
/// скриншот страницы в браузере ПК, чтение файлов по всему диску (только чтение), копирование в проект,
/// скачивание, установка и запуск программ. Чтение вне проекта требует отдельного подтверждения.
/// </summary>
public sealed class PcTools : IDisposable
{
    private const int MaxHttpBody = 20_000;
    private const int MaxReadChars = 60_000;
    private const int MaxReadFileBytes = 8 * 1024 * 1024;
    private const int MaxCopyEntries = 5000;
    private const int MaxLogLines = 3000;

    private static readonly StringComparison Cmp =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly PathGuard _guard;
    private readonly ICommandApprover _approver;
    private readonly ShellTool _shell;
    private readonly AppConsentStore? _consent;
    private readonly Func<bool> _loadShellSandbox;
    // HTTP_REDIRECTS: редиректы следуем вручную — иначе разрешённый хост (или localhost) пересылал бы запрос
    // с данными на любой другой хост без вопроса.
    private const int MaxRedirects = 5;
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(30) };

    // Внешние хосты, запросы к которым пользователь уже разрешил в этой сессии.
    private readonly HashSet<string> _allowedHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Background> _background = new();
    private int _nextId;

    private sealed class Background
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string Command { get; init; }
        public required Process Process { get; init; }
        public ConcurrentQueue<string> Lines { get; } = new();
        public DateTime Started { get; } = DateTime.Now;

        public void Add(string? line)
        {
            if (line is null) return;
            Lines.Enqueue(line);
            while (Lines.Count > MaxLogLines && Lines.TryDequeue(out _)) { }
        }
    }

    public PcTools(PathGuard guard, ICommandApprover approver, ShellTool shell, AppConsentStore? consent = null,
        Func<bool>? loadShellSandbox = null)
    {
        _guard = guard;
        _approver = approver;
        _shell = shell;
        _consent = consent;
        _loadShellSandbox = loadShellSandbox ?? ClientConfig.LoadShellSandbox;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Dispose();
    }

    private async Task Require(string title, string details, CancellationToken ct)
    {
        if (!await _approver.ApproveAsync(title, details, _guard.Root, ct))
            throw new ToolException("Пользователь отклонил действие. Не повторяй его; предложи другой путь или спроси, что делать.");
    }

    // ── Фоновые процессы ────────────────────────────────────────────────────

    public async Task<ToolResult> BgStartAsync(ToolArgs args, CancellationToken ct)
    {
        var command = args.Required("command", "bg_start");
        // This path only supports ordinary Process.Start. Approval is not permission to
        // downgrade the user's explicit write-isolation setting.
        if (_loadShellSandbox())
            return ToolResult.Fail(RestrictedLaunch.UnavailableMessage);
        if (CommandPolicy.ForbiddenReason(command) is { } reason)
            return ToolResult.Fail(reason);

        var cwd = args.Str("cwd") is { Length: > 0 } dir ? _guard.Resolve(dir) : _guard.Root;
        if (!Directory.Exists(cwd))
            return ToolResult.Fail($"Папка не найдена: {cwd}");

        await Require("Фоновый процесс", command, ct);
        // The user can turn isolation on while a confirmation is open.
        if (_loadShellSandbox())
            return ToolResult.Fail(RestrictedLaunch.UnavailableMessage);

        var id = "bg" + Interlocked.Increment(ref _nextId);
        var psi = ShellTool.CreateShell(command, useCmd: false, wrapExitCode: false);
        psi.WorkingDirectory = cwd;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.RedirectStandardInput = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var bg = new Background { Id = id, Name = args.Str("name") ?? id, Command = command, Process = process };
        process.OutputDataReceived += (_, e) => bg.Add(e.Data);
        process.ErrorDataReceived += (_, e) => bg.Add(e.Data);
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return ToolResult.Fail("Не удалось запустить: " + ex.Message);
        }
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _background[id] = bg;

        var wait = Math.Clamp(args.Int("wait_seconds") ?? 8, 1, 60);
        using (var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            waitCts.CancelAfter(TimeSpan.FromSeconds(wait));
            try { await process.WaitForExitAsync(waitCts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }

        var status = process.HasExited ? $"завершился с кодом {process.ExitCode}" : "работает";
        return new ToolResult(
            $"id={id} ({bg.Name}) — {status}. Логи: bg_logs id={id}, остановка: bg_stop id={id}.\n" + Tail(bg, 60),
            process.HasExited && process.ExitCode != 0);
    }

    public ToolResult BgLogs(ToolArgs args)
    {
        var id = args.Str("id");
        if (string.IsNullOrEmpty(id))
        {
            if (_background.IsEmpty)
                return ToolResult.Ok("Фоновых процессов нет.");
            return ToolResult.Ok(string.Join('\n', _background.Values.OrderBy(b => b.Started).Select(b =>
                $"{b.Id} ({b.Name}) — {(b.Process.HasExited ? $"завершён, код {b.Process.ExitCode}" : "работает")} — {b.Command}")));
        }

        if (!_background.TryGetValue(id, out var bg))
            return ToolResult.Fail($"Нет фонового процесса {id}.");
        var status = bg.Process.HasExited ? $"завершён, код {bg.Process.ExitCode}" : "работает";
        return ToolResult.Ok($"{bg.Id} ({bg.Name}) — {status}\n" + Tail(bg, Math.Clamp(args.Int("lines") ?? 80, 1, 1000)));
    }

    public ToolResult BgStop(ToolArgs args)
    {
        var id = args.Required("id", "bg_stop");
        if (!_background.TryRemove(id, out var bg))
            return ToolResult.Fail($"Нет фонового процесса {id}.");
        try
        {
            if (!bg.Process.HasExited)
                bg.Process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        return ToolResult.Ok($"{id} ({bg.Name}) остановлен.\n" + Tail(bg, 20));
    }

    private static string Tail(Background bg, int lines)
    {
        var all = bg.Lines.ToArray();
        var text = string.Join('\n', all.Skip(Math.Max(0, all.Length - lines)));
        return text.Length > 20_000 ? text[^20_000..] : text;
    }

    // ── HTTP ────────────────────────────────────────────────────────────────

    public async Task<ToolResult> HttpAsync(ToolArgs args, CancellationToken ct)
    {
        var url = args.Required("url", "http_request");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return ToolResult.Fail("Нужен абсолютный http(s) URL, например http://localhost:5000/health.");

        var method = (args.Str("method") ?? "GET").ToUpperInvariant();
        var headers = args.Dict("headers");
        var body = args.Str("body");
        await EnsureHostAllowed(uri, "HTTP-запрос", $"{method} {url}", ct,
            sensitive: IsSensitiveRequest(method, headers, body));

        HttpRequestMessage Build(Uri target, string verb, bool withBody, bool sameHost)
        {
            var request = new HttpRequestMessage(new HttpMethod(verb), target);
            if (withBody && body is not null)
                request.Content = new StringContent(body, Encoding.UTF8,
                    headers.TryGetValue("Content-Type", out var type) ? type : "application/json");
            foreach (var (name, value) in headers)
            {
                if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                    continue;
                // Учётные данные на другой хост при редиректе не передаём (как браузеры и curl).
                if (!sameHost && (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                                  || name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                                  || name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)))
                    continue;
                request.Headers.TryAddWithoutValidation(name, value);
            }
            return request;
        }

        var watch = Stopwatch.StartNew();
        try
        {
            var current = uri;
            var verb = method;
            var withBody = true;
            HttpResponseMessage response;
            for (var hop = 0; ; hop++)
            {
                using (var request = Build(current, verb, withBody, current.Host.Equals(uri.Host, StringComparison.OrdinalIgnoreCase)))
                    response = await _http.SendAsync(request, ct);
                var code = (int)response.StatusCode;
                if (code is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location)
                    break;
                response.Dispose();
                if (hop >= MaxRedirects)
                    return ToolResult.Fail($"Слишком много редиректов (> {MaxRedirects}).");
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (next.Scheme is not ("http" or "https"))
                    return ToolResult.Fail($"Редирект на неподдерживаемый адрес: {next}");
                // Каждый новый хост — по той же политике, что и первый запрос. Редирект на loopback
                // не считается «безопасной пробой»: иначе внешний сайт уводил бы запрос на локальные API.
                await EnsureHostAllowed(next, "HTTP-редирект", $"{verb} {next}\n(редирект с {current.Host})", ct,
                    sensitive: IsSensitiveRequest(verb, headers, withBody ? body : null), allowLocalProbe: false);
                if (code == 303 || code is 301 or 302 && verb == "POST")
                {
                    verb = "GET";
                    withBody = false;
                }
                current = next;
            }
            using var responseScope = response;
            var text = await response.Content.ReadAsStringAsync(ct);
            var sb = new StringBuilder();
            sb.AppendLine($"HTTP {(int)response.StatusCode} {response.ReasonPhrase} · {watch.ElapsedMilliseconds} мс");
            foreach (var h in response.Headers.Concat(response.Content.Headers).Take(15))
                sb.AppendLine($"{h.Key}: {string.Join(", ", h.Value)}");
            sb.AppendLine();
            sb.Append(text.Length > MaxHttpBody ? text[..MaxHttpBody] + $"\n[… обрезано, всего {text.Length} символов]" : text);
            return new ToolResult(sb.ToString(), (int)response.StatusCode >= 500);
        }
        catch (HttpRequestException ex)
        {
            return ToolResult.Fail($"Запрос не прошёл: {ex.Message}. Если это localhost — сервис ещё не поднялся или слушает другой порт (смотри bg_logs).");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return ToolResult.Fail("Таймаут 30 с — сервис не ответил.");
        }
    }

    private static bool IsSensitiveRequest(string method, IReadOnlyDictionary<string, string> headers, string? body) =>
        method is not ("GET" or "HEAD")
        || body is not null
        || headers.Keys.Any(name => name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                                      || name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                                      || name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Во внешний интернет — с подтверждением хоста: иначе письмо/документ с внедрённой
    /// инструкцией может вывести данные с ПК без ведома пользователя.
    /// </summary>
    internal async Task EnsureHostAllowed(Uri uri, string title, string details, CancellationToken ct,
        bool sensitive = false, bool allowLocalProbe = true)
    {
        if (uri.IsLoopback)
        {
            // LOOPBACK_APPROVAL: локальные административные API не менее чувствительны, чем внешние.
            // Без вопроса оставляем только безусловный health/root GET без тела и credentials, и
            // только для ЯВНО указанного пользователем URL — редирект на loopback всегда спрашивает.
            var safeProbe = allowLocalProbe
                            && !sensitive
                            && uri.AbsolutePath is "/" or "/health" or "/api/health"
                            && uri.Query.Length == 0;
            if (safeProbe)
                return;
            await Require("Локальный HTTP-запрос", $"{details}\n({uri.GetLeftPart(UriPartial.Authority)})", ct);
            return;
        }
        bool known;
        lock (_allowedHosts) known = _allowedHosts.Contains(uri.Host);
        if (known)
            return;
        await Require(title, $"{details}\n(разрешение действует на {uri.Host} до конца сессии)", ct);
        lock (_allowedHosts) _allowedHosts.Add(uri.Host);
    }

    // ── Скриншот страницы в браузере ПК ─────────────────────────────────────

    public static string? FindBrowser()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] candidates = OperatingSystem.IsWindows()
            ?
            [
                @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
                Path.Combine(local, @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(local, @"Chromium\Application\chrome.exe"),
            ]
            :
            [
                "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
                "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
                "/usr/bin/google-chrome", "/usr/bin/chromium", "/usr/bin/chromium-browser", "/usr/bin/microsoft-edge",
            ];
        return candidates.FirstOrDefault(File.Exists);
    }

    public async Task<ToolResult> ScreenshotAsync(ToolArgs args, CancellationToken ct)
    {
        var url = args.Required("url", "page_screenshot");
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var file = _guard.Resolve(url);
            if (!File.Exists(file))
                return ToolResult.Fail($"Файл не найден: {url}");
            url = new Uri(file).AbsoluteUri;
        }
        else
        {
            // SCREENSHOT_HOSTS: открытие внешнего URL в браузере — тот же канал утечки, что и http_request
            // (данные в query-строке). Редиректы и подресурсы страницы браузер грузит сам — их не контролируем.
            if (!Uri.TryCreate(url, UriKind.Absolute, out var pageUri))
                return ToolResult.Fail("Некорректный URL.");
            await EnsureHostAllowed(pageUri, "Скриншот страницы из интернета", url, ct);
        }

        var browser = FindBrowser();
        if (browser is null)
            return ToolResult.Fail("На ПК не найден Edge или Chrome. Проверь страницу через http_request или установи браузер (install_software Google.Chrome).");

        var width = Math.Clamp(args.Int("width") ?? 1280, 320, 2560);
        var height = Math.Clamp(args.Int("height") ?? 800, 240, 2400);
        var temp = Path.Combine(Path.GetTempPath(), "conexy-shot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);

        try
        {
            // SCREENSHOT_MODES: `--headless=new` не во всех сборках Edge/Chrome пишет `--screenshot`
            // (в части версий файл просто не создаётся). Пробуем режимы по порядку и сообщаем РЕАЛЬНУЮ
            // причину отказа — код возврата и stderr браузера, а не общее «не удалось».
            // LOOPBACK_IPV4: локальные dev-серверы часто слушают только IPv4 (0.0.0.0:port), а Chromium
            // резолвит `localhost` в ::1 первым и получает ERR_CONNECTION_REFUSED — при том что HTTP-клиент
            // видит 200. Поэтому для loopback сначала пробуем 127.0.0.1, потом исходный адрес.
            var details = new List<string>();
            foreach (var attemptUrl in LoopbackCandidates(url))
            {
                foreach (var mode in new[] { "--headless=new", "--headless" })
                {
                    var (png, detail) = await TryCaptureAsync(browser, mode, attemptUrl, temp, width, height, ct);
                    if (png is not null)
                    {
                        var bytes = await File.ReadAllBytesAsync(png, ct);
                        return ToolResult.Ok("IMAGE_BASE64:image/png:" + Convert.ToBase64String(bytes));
                    }
                    details.Add(mode + (attemptUrl == url ? string.Empty : " @127.0.0.1") + ": " + detail);
                }
            }

            return ToolResult.Fail(
                "Браузер не создал скриншот страницы. " + string.Join(" | ", details) +
                " Если http_request по этому адресу отдаёт 200 — проверяй разметку по HTML: скриншот не " +
                "обязателен, а расхождение обычно в резолве адреса или в самом рендере.");
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// LOOPBACK_IPV4: адреса для попытки снять страницу. Для loopback первым идёт IPv4: Chromium предпочитает
    /// ::1, а локальный сервер, слушающий 0.0.0.0, по IPv6 не отвечает. Остальные адреса не меняются.
    /// </summary>
    private static IEnumerable<string> LoopbackCandidates(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && IsLoopbackName(uri.Host))
        {
            var ipv4 = new UriBuilder(uri) { Host = "127.0.0.1" }.Uri.AbsoluteUri;
            if (!string.Equals(ipv4, url, StringComparison.OrdinalIgnoreCase))
                yield return ipv4;
        }

        yield return url;
    }

    private static bool IsLoopbackName(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "::1" || host == "[::1]" || host == "0.0.0.0";

    /// <summary>
    /// Одна попытка снять страницу headless-браузером. Возвращает путь к png или причину отказа —
    /// код возврата и хвост stderr: без них сообщение «не создал скриншот» бесполезно и модели, и человеку.
    /// </summary>
    private static async Task<(string? Png, string Detail)> TryCaptureAsync(
        string browser, string mode, string url, string temp, int width, int height, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var png = Path.Combine(temp, "shot-" + id + ".png");
        var psi = new ProcessStartInfo(browser)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var a in new[]
                 {
                     mode, "--disable-gpu", "--hide-scrollbars", "--no-first-run", "--no-default-browser-check",
                     "--disable-extensions", $"--user-data-dir={Path.Combine(temp, "profile-" + id)}",
                     $"--window-size={width},{height}", "--virtual-time-budget=8000", $"--screenshot={png}", url,
                 })
            psi.ArgumentList.Add(a);

        using var process = Process.Start(psi);
        if (process is null)
            return (null, "браузер не запустился");

        var stderr = process.StandardError.ReadToEndAsync(ct);
        _ = process.StandardOutput.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            if (ct.IsCancellationRequested)
                throw;
            return (null, "не отрисовал за 60 с");
        }

        // Chrome пишет файл перед выходом, но на медленном диске/при antivirus-скане он появляется с задержкой.
        for (var i = 0; i < 20 && !File.Exists(png); i++)
            await Task.Delay(250, ct);

        if (File.Exists(png) && new FileInfo(png).Length > 0)
            return (png, string.Empty);

        var tail = await TailAsync(stderr, ct);
        return (null, $"код {process.ExitCode}" + (tail.Length > 0 ? ", stderr: " + tail : string.Empty));
    }

    private static async Task<string> TailAsync(Task<string> stderr, CancellationToken ct)
    {
        string text;
        try { text = await stderr.WaitAsync(TimeSpan.FromSeconds(2), ct); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { return string.Empty; }
        text = text.Trim();
        if (text.Length == 0)
            return string.Empty;
        const int max = 400;
        return text.Length <= max ? text.Replace('\n', ' ') : text[^max..].Replace('\n', ' ');
    }

    // ── Файлы по всему ПК (только чтение) ───────────────────────────────────

    private static string Absolute(string path)
    {
        path = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        if (path.StartsWith('~'))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[1..].TrimStart('\\', '/'));
        if (!Path.IsPathFullyQualified(path))
            throw new ToolException("Нужен абсолютный путь (например C:\\Users\\me\\AppData\\Local\\app\\log.txt). Для файлов проекта используй file_read.");
        return Path.GetFullPath(path);
    }

    // Explicitly refuse filesystem indirection for these PC tools. Never grant access based on a
    // displayed path that may point elsewhere; check existing components even for a new target.
    private static void RejectLinks(string full)
    {
        if (CommandPolicy.SecretPathReason(full) is { } secret)
            throw new ToolException(secret);
        var root = Path.GetPathRoot(full)!;
        if (OperatingSystem.IsWindows() && (root.Length != 3 || root[1] != ':' || full.AsSpan(root.Length).Contains(':')))
            throw new ToolException("Здесь принимаются только обычные пути на локальном диске.");
        var parts = full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
            if (part.Equals(".env", StringComparison.OrdinalIgnoreCase)
                || part.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)
                   && !part.EndsWith(".example", StringComparison.OrdinalIgnoreCase)
                   && !part.EndsWith(".sample", StringComparison.OrdinalIgnoreCase)
                || part.Equals(".update-signing-key.pem", StringComparison.OrdinalIgnoreCase))
                throw new ToolException("Доступ к файлу с учётными данными запрещён.");

        var current = root;
        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
            if (new FileInfo(current).LinkTarget is not null)
                throw new ToolException("Ссылки, точки перенаправления и устройства здесь не поддерживаются.");
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return;
            }

            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new ToolException("Ссылки, точки перенаправления и устройства здесь не поддерживаются.");
        }
    }

    private async Task AllowReadAsync(string path, CancellationToken ct)
    {
        RejectLinks(path);
        if (_guard.IsInsideRoot(path))
        {
            _guard.Resolve(path);
            return;
        }

        if (!await _approver.ApproveSensitiveAsync("Чтение вне проекта", path, _guard.Root, ct))
            throw new ToolException("Пользователь не разрешил чтение вне рабочей папки.");
        // The confirmation may have been open while the path changed.
        RejectLinks(path);
    }

    public async Task<ToolResult> ListDirAsync(ToolArgs args, CancellationToken ct)
    {
        var dir = Absolute(args.Required("path", "pc_list_dir"));
        var pattern = args.Str("pattern") is { Length: > 0 } p ? p : "*";
        if (pattern is "." or ".." || pattern.Contains('/') || pattern.Contains('\\') || pattern.Contains(':'))
            return ToolResult.Fail("Укажите шаблон имени файла без пути.");
        await AllowReadAsync(dir, ct);
        if (!Directory.Exists(dir))
            return ToolResult.Fail($"Папка не найдена: {dir}");

        var sb = new StringBuilder(dir).AppendLine();
        var count = 0;
        var entries = Directory.EnumerateDirectories(dir).Select(path => (Path: path, Directory: true))
            .Concat(Directory.EnumerateFiles(dir, pattern).Select(path => (Path: path, Directory: false)))
            .Take(501);
        foreach (var (path, directory) in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (++count > 500) { sb.AppendLine("  … (обрезано на 500)"); break; }
            try { RejectLinks(path); }
            catch (ToolException) { continue; }
            if (directory)
                sb.AppendLine($"  [dir]  {Path.GetFileName(path)}/");
            else
            {
                var info = new FileInfo(path);
                sb.AppendLine($"  {info.Length,10:N0}  {info.LastWriteTime:yyyy-MM-dd HH:mm}  {info.Name}");
            }
        }
        return ToolResult.Ok(sb.ToString().TrimEnd());
    }

    public async Task<ToolResult> ReadFileAsync(ToolArgs args, CancellationToken ct)
    {
        var file = Absolute(args.Required("path", "pc_read_file"));
        await AllowReadAsync(file, ct);
        if (!File.Exists(file))
            return ToolResult.Fail($"Файл не найден: {file}");

        const string tooLarge = "Файл больше 8 МиБ. Выберите меньший журнал или выгрузите нужный фрагмент.";
        var text = new StringBuilder();
        await using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                         bufferSize: 4096, useAsync: true))
        using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
        {
            if (stream.Length > MaxReadFileBytes)
                return ToolResult.Fail(tooLarge);
            var buffer = new char[4096];
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) != 0)
            {
                if (stream.Position > MaxReadFileBytes || text.Length + count > MaxReadFileBytes)
                    return ToolResult.Fail(tooLarge);
                if (Array.IndexOf(buffer, '\0', 0, count) >= 0)
                    return ToolResult.Fail("Файл бинарный — текст не прочитать.");
                text.Append(buffer, 0, count);
            }
        }

        return FormatRead(file, text.ToString(), args);
    }

    private static ToolResult FormatRead(string file, string text, ToolArgs args)
    {
        // Count lines without allocating a proportional array, and copy only the requested text.
        var total = 1;
        foreach (var character in text)
            if (character == '\n') total++;
        var tail = args.Int("tail_lines") is { } requestedTail and > 0
            ? Math.Clamp(requestedTail, 1, 10000)
            : 0;
        var first = tail > 0 ? Math.Max(1, total - tail + 1) : Math.Max(1, args.Int("offset") ?? 1);
        var limit = tail > 0 ? tail : Math.Clamp(args.Int("limit") ?? 2000, 1, 10000);
        var output = new StringBuilder();
        var cursor = 0;
        for (var line = 1; line <= total && line - first < limit; line++)
        {
            var next = text.IndexOf('\n', cursor);
            if (next < 0) next = text.Length;
            if (line >= first)
            {
                var end = next > cursor && text[next - 1] == '\r' ? next - 1 : next;
                output.Append(line.ToString().PadLeft(6)).Append('\t');
                var remaining = Math.Max(0, MaxReadChars - output.Length);
                var count = Math.Min(remaining, end - cursor);
                output.Append(text, cursor, count).AppendLine();
                if (count < end - cursor || output.Length >= MaxReadChars)
                {
                    output.AppendLine("[… обрезано; используйте offset/limit или tail_lines]");
                    break;
                }
            }

            cursor = next + 1;
        }
        return ToolResult.Ok($"{file} ({total} строк)\n{output}");
    }

    public async Task<ToolResult> CopyToProjectAsync(ToolArgs args, CancellationToken ct)
    {
        var source = Absolute(args.Required("source", "pc_copy_to_project"));
        var destination = _guard.ResolveForWrite(args.Required("destination", "pc_copy_to_project"), snapshot: false);
        RejectLinks(source);
        RejectLinks(destination);
        var isDirectory = Directory.Exists(source);
        if (!isDirectory && !File.Exists(source))
            return ToolResult.Fail($"Не найдено: {source}");
        if (!isDirectory && Directory.Exists(destination))
            destination = Path.Combine(destination, Path.GetFileName(source));
        if (source.Equals(destination, Cmp) || (isDirectory && destination.StartsWith(source + Path.DirectorySeparatorChar, Cmp)))
            return ToolResult.Fail("Нельзя копировать файл на себя или папку в саму себя.");

        var files = new List<(string Source, string Target)>();
        void AddFile(string path, string target)
        {
            ct.ThrowIfCancellationRequested();
            RejectLinks(path);
            var checkedTarget = _guard.ResolveForWrite(target, snapshot: false);
            RejectLinks(checkedTarget);
            files.Add((path, checkedTarget));
        }

        if (isDirectory)
        {
            var dirs = new Stack<string>();
            dirs.Push(source);
            var count = 0;
            while (dirs.TryPop(out var dir))
            {
                ct.ThrowIfCancellationRequested();
                RejectLinks(dir);
                foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    ct.ThrowIfCancellationRequested();
                    if (++count > MaxCopyEntries)
                        return ToolResult.Fail($"Слишком много объектов (> {MaxCopyEntries}); ничего не скопировано.");
                    RejectLinks(entry);
                    if (Directory.Exists(entry))
                    {
                        dirs.Push(entry);
                        continue;
                    }
                    AddFile(entry, Path.Combine(destination, Path.GetRelativePath(source, entry)));
                }
            }
        }
        else
            AddFile(source, destination);

        if (!await _approver.ApproveSensitiveAsync("Копирование в проект",
                $"{source}\n→ {_guard.Relative(destination)} ({files.Count} файлов)", _guard.Root, ct))
            return ToolResult.Fail("Пользователь отклонил копирование.");

        foreach (var (input, target) in files)
        {
            ct.ThrowIfCancellationRequested();
            RejectLinks(input);
            RejectLinks(target);
            _guard.ResolveForWrite(target);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            RejectLinks(target);
            File.Copy(input, target, overwrite: true);
        }
        return ToolResult.Ok($"Скопировано файлов: {files.Count} → {_guard.Relative(destination)}");
    }

    // ── Скачивание и установка ──────────────────────────────────────────────

    // DOWNLOAD_RESUME: добавлено 2026-12-07 — скачивание больших файлов (модели, архивы) обрывалось:
    // жёсткий таймаут 30 минут и запись только внутри проекта. Клиент — с редиректами (GitHub/CDN),
    // таймаутом 6 часов на попытку и докачкой `Range` с места обрыва; до 3 повторов на сетевые сбои.
    private const int DownloadRetries = 3;

    /// <summary>
    /// Клиент скачивания: редиректы включены (иначе ссылка на релиз не отдаёт файл), длинный таймаут —
    /// не 30 минут, как у коротких HTTP-запросов; прокси берётся системный, как и у остальных запросов.
    /// </summary>
    private static HttpClient CreateDownloadClient()
    {
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromHours(6) };
        // Часть CDN (в т.ч. GitHub) отдаёт 403 без User-Agent — представляемся обычным клиентом.
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; ConexyAI)");
        return http;
    }

    private static bool IsTransientDownloadError(Exception ex) =>
        ex is HttpRequestException or IOException;

    public async Task<ToolResult> DownloadAsync(ToolArgs args, CancellationToken ct)
    {
        var url = args.Required("url", "download_file");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return ToolResult.Fail("Нужен http(s) URL.");

        var name = Path.GetFileName(uri.LocalPath);
        if (string.IsNullOrWhiteSpace(name)) name = "download.bin";
        var requested = args.Str("destination")?.Trim();
        string target;
        try
        {
            target = _guard.ResolveDownloadTarget(requested);
        }
        catch (Exception ex) when (ex is ToolException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ToolResult.Fail(ex.Message);
        }
        // Пустой destination — папка «Загрузки»; явный слэш на конце или существующая папка — кладём файл внутрь.
        // DOWNLOAD_TARGET: абсолютный путь без расширения и без существующего файла — это папка («качай на D:\models»),
        // иначе модель записывала бы файл с именем папки прямо в корень диска.
        var looksLikeDirectory = string.IsNullOrWhiteSpace(requested)
            || Directory.Exists(target)
            || requested.EndsWith('/') || requested.EndsWith('\\')
            || (Path.IsPathRooted(requested) && !File.Exists(target) && Path.GetExtension(target).Length == 0);
        if (looksLikeDirectory)
            target = Path.Combine(target, name);

        // Пользователь видит реальный путь назначения — это и есть единственный гейт для путей вне проекта.
        await Require("Скачивание", $"{url}\n→ {target}", ct);

        Exception? lastError = null;
        for (var attempt = 1; attempt <= DownloadRetries + 1; attempt++)
        {
            var resumed = File.Exists(target) ? new FileInfo(target).Length : 0;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                // Докачка: 206 — дописываем с места обрыва, 200 — сервер не поддержал Range, качаем заново.
                if (resumed > 0)
                    request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(resumed, null);
                using var http = CreateDownloadClient();
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && resumed > 0)
                    return ToolResult.Ok($"Скачано: {target} ({resumed:N0} байт)");
                if (!response.IsSuccessStatusCode)
                    return ToolResult.Fail($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}: {url}");
                var append = resumed > 0 && response.StatusCode == HttpStatusCode.PartialContent;
                // Потоково на диск: большие файлы не буферизуются в памяти.
                await using (var src = await response.Content.ReadAsStreamAsync(ct))
                await using (var dst = new FileStream(target, append ? FileMode.Append : FileMode.Create,
                                 FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    await src.CopyToAsync(dst, 81920, ct);
                return ToolResult.Ok($"Скачано: {target} ({new FileInfo(target).Length:N0} байт)");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // отмена хода/приложения — не глушим и не повторяем
            }
            catch (Exception ex) when ((IsTransientDownloadError(ex) || ex is OperationCanceledException) && attempt <= DownloadRetries)
            {
                // Транзиентная сетевая ошибка или таймаут попытки: докачиваем с того же места.
                lastError = ex;
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            catch (Exception ex)
            {
                return ToolResult.Fail($"Скачивание не удалось ({ex.GetType().Name}): {ex.Message}");
            }
        }
        return ToolResult.Fail($"Скачивание не удалось за {DownloadRetries + 1} попыток ({lastError?.GetType().Name}): {lastError?.Message}");
    }

    public async Task<ToolResult> InstallAsync(ToolArgs args, CancellationToken ct)
    {
        var package = args.Required("package", "install_software").Trim();
        if (package.Any(c => !(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or '+')))
            return ToolResult.Fail("Некорректный id пакета.");
        if (!OperatingSystem.IsWindows())
            return ToolResult.Fail("install_software работает через winget (Windows). На этой ОС установи через пакетный менеджер командой bash (с подтверждением).");

        await Require("Установка программы", $"winget install --id {package}", ct);
        var result = await _shell.RunApprovedAsync(
            $"winget install --id {package} -e --accept-source-agreements --accept-package-agreements --disable-interactivity",
            ShellTool.MaxTimeoutSeconds, ct);
        if (result.Output.Contains("winget") && result.Output.Contains("не распознано", StringComparison.OrdinalIgnoreCase))
            return ToolResult.Fail("winget не найден на этом ПК. Используй download_file с официальным установщиком (затем запуск — с подтверждением).");
        return new ToolResult(result.Output + "\nPATH обновляется автоматически: новые команды доступны в следующих вызовах bash.", result.IsError);
    }

    // ── Запуск приложения через терминал ────────────────────────────────────

    // APP_LAUNCH: добавлено 2026-12-13 — запуск приложения без /control on и без управления экраном:
    // прямое Process.Start (как dsh-native-command в DeepSeek Harness), а не набор имени в «Пуске» с
    // эмуляцией клавиатуры. Классификацию цели и подтверждение запускающего кода берём у computer_open.
    public async Task<ToolResult> LaunchAppAsync(ToolArgs args, CancellationToken ct)
    {
        var target = args.Required("target", "app_launch");
        if (!ComputerTools.TryClassifyOpenTarget(target, _guard.Root, out var parsed, out var why))
            return ToolResult.Fail(why ?? "Цель для запуска не разрешена.");

        // Запускающий код целевой объект (exe, ярлык, скрипт, имя программы) — с подтверждением;
        // документы, каталоги и сайты открываются сразу (это просмотр, как в computer_open).
        if (ComputerTools.NeedsOpenApproval(parsed))
        {
            // APP_CONSENT: один раз разрешили приложение — на сессию больше не спрашиваем.
            if (_consent?.IsConsented(parsed.Launch) != true)
            {
                if (!await _approver.ApproveSensitiveAsync(
                        parsed.Kind == ComputerTools.ComputerOpenKind.LocalPath ? "Открыть файл на ПК" : "Запуск программы",
                        $"Запустить на ПК?\n{parsed.Launch}",
                        _guard.Root, ct))
                    return ToolResult.Fail("Пользователь не разрешил запуск. Не повторяй его; предложи другой способ.");
                _consent?.Grant(parsed.Launch);
            }
        }

        try
        {
            // ShellExecute без оболочки: документы/сайты открываются ассоциированной программой, exe запускается.
            // Возвращается сразу (не блокируем агента, пока приложение работает) — как фоновый запуск из терминала.
            var psi = new ProcessStartInfo(parsed.Launch) { UseShellExecute = true };
            using var process = Process.Start(psi);
            if (process is null)
                return ToolResult.Fail($"Не удалось запустить «{parsed.Launch}».");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return ToolResult.Fail(
                $"Не удалось запустить «{parsed.Launch}»: {ex.Message}. " +
                "Если это программа по имени, уточни полный путь к .exe или используй computer_open.");
        }
        return ToolResult.Ok($"Запущено: {parsed.Launch}");
    }

    public void Dispose()
    {
        foreach (var bg in _background.Values)
        {
            try
            {
                if (!bg.Process.HasExited)
                    bg.Process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
        }
        _background.Clear();
        _http.Dispose();
    }
}
