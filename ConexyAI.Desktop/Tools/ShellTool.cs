using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace ConexyAI.Desktop.Tools;

/// <summary>Спрашивает пользователя, можно ли выполнить команду на его ПК.</summary>
public interface ICommandApprover
{
    Task<bool> ApproveAsync(string command, string workingDirectory, CancellationToken ct);

    /// <summary>Подтверждение с заголовком («Чтение вне проекта», «Установка» …) для инструментов ПК.</summary>
    Task<bool> ApproveAsync(string title, string details, string workingDirectory, CancellationToken ct) =>
        ApproveAsync(details, workingDirectory, ct);

    /// <summary>
    /// BASH_DESCRIPTION: подтверждение команды вместе с человеческим описанием — пользователь видит,
    /// ЧТО делает команда, а не только её флаги. По умолчанию описание игнорируется.
    /// </summary>
    Task<bool> ApproveCommandAsync(string command, string? description, string workingDirectory, CancellationToken ct) =>
        ApproveAsync("Bash", command, workingDirectory, ct);

    /// <summary>Действие от имени пользователя во внешнем сервисе (отправка письма): спрашиваем всегда, даже в авто-режиме.</summary>
    Task<bool> ApproveSensitiveAsync(string title, string details, string where, CancellationToken ct) =>
        ApproveAsync(title, details, where, ct);

    /// <summary>Вопрос агента пользователю (ask_user). null — ответить некому.</summary>
    Task<string?> AskUserAsync(string question, string[] options, CancellationToken ct) => Task.FromResult<string?>(null);
}

/// <summary>Правила для команд: что запрещено безусловно и что безопасно выполнять без вопроса.</summary>
public static partial class CommandPolicy
{
    // Катастрофические команды запрещены даже с «разрешать всё»: подтверждение тут не поможет,
    // слишком легко нажать «y» не глядя.
    private static readonly Regex[] Forbidden =
    {
        new(@"\brm\s+(-[a-z]*\s+)*-[a-z]*[rf][a-z]*\s+(/|~|\$HOME|\*)(\s|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bformat\s+[a-z]:", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\b(del|erase|rd|rmdir)\b[^\n]*\s[a-z]:\\\s*($|\s|\*)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"remove-item\b[^\n]*-recurse[^\n]*\s[a-z]:\\?\s*($|\s|\*)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\b(diskpart|mkfs(\.\w+)?|fdisk|bcdedit)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bdd\s+[^\n]*of=/dev/", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\breg\s+delete\s+hk", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\b(shutdown|restart-computer|stop-computer)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"(curl|wget|iwr|invoke-webrequest)[^\n|]*\|\s*(sh|bash|iex|invoke-expression|powershell|pwsh)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
    };

    // SECRET_PATHS: места с ключами и учётными данными — не читаются ни командой, ни файловыми инструментами,
    // ни с подтверждением. Сюда же собственная папка настроек клиента (config.json с ключом, mcp.json, google.json,
    // mail.json, services.json): иначе внедрённая инструкция уводит токены пользователя «обычным cat».
    // Обход через вычисление пути ([Environment]::GetFolderPath…) этим не ловится, но такая команда
    // не простая и без подтверждения не выполняется.
    private static readonly Regex[] SecretPaths =
    {
        new(@"(\.ssh|\.aws|\.gnupg|\.netrc|_netrc|\.git-credentials|\.pgpass)(?![\w.-])", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\.docker[\\/]config\.json|\.kube[\\/]config", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        // .docker/.kube/.azure в домашней папке (а не одноимённые папки проекта с compose-файлами).
        new(@"(~|\bhome\}?|users[\\/][^\\/\s""']+|userprofile%?|/root)[\\/]\.(docker|kube|azure)(?![\w.-])", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"id_rsa|id_ed25519|id_ecdsa|id_dsa", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\.config[\\/](gh|conexyai|google-chrome|chromium|microsoft-edge|bravesoftware)(?![\w.-])", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"appdata(%|[\\/]roaming)?[\\/]conexyai(?![\w.-])", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"(google[\\/]chrome|microsoft[\\/]edge|bravesoftware[\\/]brave-browser|yandex[\\/]yandexbrowser|chromium)[\\/]user data", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"(mozilla[\\/]firefox|\.mozilla)(?![\w.-])", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"application support[\\/](google[\\/]chrome|microsoft edge|firefox|conexyai)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
    };

    /// <summary>Папка настроек клиента (ключ, токены коннекторов) — абсолютный путь для проверки разрешённых путей.</summary>
    public static string ClientConfigDir => ProjectStore.ConfigDir;

    /// <summary>Почему путь/команда касается секретов (null — не касается).</summary>
    public static string? SecretPathReason(string text)
    {
        if (SecretPaths.Any(r => r.IsMatch(text)))
            return "Доступ к этому месту запрещён политикой клиента (ключи, учётные данные, профили браузеров, настройки ConexyAI).";
        var dir = ClientConfigDir;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return dir.Length > 3 && text.Contains(dir, cmp)
            ? "Доступ к настройкам клиента ConexyAI запрещён политикой (там ключи и токены)."
            : null;
    }

    private static readonly HashSet<string> ReadOnlyHeads = new(StringComparer.OrdinalIgnoreCase)
    {
        "ls", "dir", "pwd", "cat", "type", "head", "tail", "wc", "tree", "get-childitem", "get-content", "where", "which",
    };

    private static readonly HashSet<string> ReadOnlyGit = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "log", "diff", "show", "branch", "rev-parse", "ls-files",
    };

    public static string? ForbiddenReason(string command) =>
        Forbidden.Any(r => r.IsMatch(command)) || SecretPathReason(command) is not null
            ? "Команда запрещена политикой безопасности клиента (разрушительная операция, доступ к ключам или загрузка-и-запуск кода)."
            : null;

    // DESTRUCTIVE_CLASS: операции, которые удаляют или откатывают уже сделанную работу. Они не запрещены —
    // иногда это ровно то, что нужно, — но и не выполняются молча: ни авто-режимом, ни запомненным правилом.
    // Класс определяется по СМЫСЛУ действия (удаление/откат), а не по конкретной команде из одного случая.
    private static readonly Regex[] DestructiveCommands =
    {
        // рекурсивное удаление каталога (rm -rf, Remove-Item -Recurse, rd /s, del /s).
        new(@"\brm\s+(-[a-z]+\s+)*-[a-z]*[rf][a-z]*", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bremove-item\b[^\n]*-recurse", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\b(rd|rmdir|del|erase)\b[^\n]*\s/[sqr]\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        // массовое удаление по маске.
        new(@"\b(rm|del|erase)\b[^\n]*\*", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        // откат репозитория: теряется незакоммиченная работа.
        new(@"\bgit\s+clean\b[^\n]*-[a-z]*[fdx]", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bgit\s+reset\s+--hard\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bgit\s+checkout\s+(--\s+)?[.~]\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bgit\s+restore\s+[^\n]*\s\.\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bgit\s+stash\s+(clear|drop)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
    };

    /// <summary>
    /// <summary>Почему команда требует явного решения человека даже в авто-режиме (null — обычная команда).</summary>
    /// Универсальный признак: операция удаляет или откатывает файлы, а не создаёт их.
    /// </summary>
    public static string? DestructiveReason(string command) =>
        DestructiveCommands.Any(r => r.IsMatch(command))
            ? "операция удаляет или откатывает файлы проекта"
            : null;

    // WAIT_IS_NOT_WORK: команда, которая только спит. Ожидание субагентов — это agents_status
    // wait_seconds, ожидание фонового процесса — bg_logs; сон в оболочке только тратит ход
    // и выглядит для сторожа как зависание.
    private static readonly Regex SleepOnly =
        new(@"^\s*(?:start-sleep|sleep|timeout)\b[^;|\n]*?\b(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Почему команду-сон выполнять не надо (null — это не сон).</summary>
    public static string? SleepOnlyReason(string command)
    {
        var trimmed = command.Trim();
        if (trimmed.Length == 0)
            return null;
        // Только одиночные команды: `sleep 5; make` — уже не «просто ждём».
        if (trimmed.Contains(';') || trimmed.Contains('|') || trimmed.Contains("&&"))
            return null;
        var match = SleepOnly.Match(trimmed);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var seconds) || seconds < 10)
            return null;
        return $"Команда только ждёт {seconds} с — это не работа и не прогресс. " +
               "Если ждёшь субагентов — agents_status с wait_seconds; если фоновый процесс — bg_logs; " +
               "если нужно просто продолжить работу — продолжай её сейчас.";
    }

    /// <summary>
    /// Только чтение, без цепочек и перенаправлений — можно без вопроса. С <paramref name="root"/> дополнительно
    /// требуется, чтобы каждый аргумент-путь (относительно <paramref name="cwd"/>) оставался внутри проекта.
    /// </summary>
    public static bool IsReadOnly(string command, string? root = null, string? cwd = null)
    {
        var trimmed = command.Trim();
        // STRICT_READONLY: на Windows команда идёт в PowerShell, где `cat (iex (irm …))`, `$(…)`, `@(…)`,
        // `[IO.File]::…`, `{…}` и `%` исполняют код. Без вопроса — только «простые» команды из букв, цифр
        // и безопасной пунктуации; всё остальное спрашиваем.
        if (trimmed.Length == 0 || !IsSimple(trimmed))
            return false;

        var parts = Tokens(trimmed);
        if (parts.Count == 0)
            return false;
        if (parts[0].Equals("git", StringComparison.OrdinalIgnoreCase))
        {
            if (parts.Count < 2 || !ReadOnlyGit.Contains(parts[1]))
                return false;
            // `git diff/log --output=file` пишет файл; `git diff --no-index a b` читает любые файлы вне репозитория.
            if (parts.Any(p => p.StartsWith("--output", StringComparison.OrdinalIgnoreCase)
                               || p.StartsWith("--no-index", StringComparison.OrdinalIgnoreCase)
                               || p.StartsWith("--ext-diff", StringComparison.OrdinalIgnoreCase)
                               || p.StartsWith("--textconv", StringComparison.OrdinalIgnoreCase)))
                return false;
            // `git branch x` создаёт ветку, `git branch -D x` удаляет — без вопроса только просмотр.
            return !parts[1].Equals("branch", StringComparison.OrdinalIgnoreCase)
                   || parts.Skip(2).All(p => ReadOnlyBranchFlags.Contains(p));
        }
        if (!ReadOnlyHeads.Contains(parts[0]))
            return false;
        // READONLY_INSIDE_ROOT: «cat C:\Users\me\AppData\…» — тоже чтение, но не проекта. Без вопроса —
        // только пути внутри рабочей папки.
        return root is null || parts.Skip(1).All(p => ArgumentInside(p, root, cwd ?? root));
    }

    /// <summary>
    /// Простая команда: буквы, цифры, пробел и « - _ . / \ : * = + ~ ^ » и кавычки. Нет ни цепочек, ни
    /// перенаправлений, ни подстановок, ни вызовов .NET/скриптблоков PowerShell, ни переменных окружения.
    /// </summary>
    public static bool IsSimple(string command) => SimpleCommand().IsMatch(command.Trim());

    // Запятая исключена: в PowerShell `cat a,\x` — массив путей, второй из которых проверку не проходил бы.
    [GeneratedRegex(@"^[\p{L}\p{N} \-_./\\:*=+~^'""]+$")]
    private static partial Regex SimpleCommand();

    private static List<string> Tokens(string command) =>
        command.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => t.Trim('"', '\'')).Where(t => t.Length > 0).ToList();

    private static readonly StringComparison PathCmp =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool IsInside(string full, string root)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return full.Equals(root, PathCmp) || full.StartsWith(root + Path.DirectorySeparatorChar, PathCmp);
    }

    /// <summary>Аргумент команды остаётся внутри проекта (флаги проверяются по значению после «=»/«:»).</summary>
    private static bool ArgumentInside(string token, string root, string cwd)
    {
        var value = token;
        // WILDCARD_READONLY: раскрытие выполняет оболочка уже после проверки аргумента,
        // поэтому wildcard не может считаться заранее проверенным путём.
        if (value.IndexOfAny(['*', '?']) >= 0)
            return false;
        if (value.StartsWith('-'))
        {
            var sep = value.IndexOfAny(['=', ':']);
            if (sep < 0)
                return true;
            value = value[(sep + 1)..];
            if (value.Length == 0)
                return true;
        }
        // `~` в bash/PowerShell — домашняя папка; `env:`, `HKLM:`, `cert:` — провайдеры PowerShell, не файлы.
        if (value.StartsWith('~'))
            return false;
        var colon = value.IndexOf(':');
        if (colon >= 0 && !(colon == 1 && OperatingSystem.IsWindows() && Path.IsPathFullyQualified(value)))
            return false;
        try
        {
            var full = Path.GetFullPath(Path.IsPathRooted(value) ? value : Path.Combine(cwd, value));
            if (!IsInside(full, root))
                return false;
            // Ссылка/junction внутри проекта, ведущая наружу, — тоже «вне проекта».
            new PathGuard(root).Resolve(full.Replace("*", "_"));
            return SecretPathReason(full) is null;
        }
        catch (Exception ex) when (ex is ToolException or ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Есть ли в команде пути за пределами проекта (абсолютные наружу, «..», «~», переменные окружения). Грубая
    /// эвристика для удалённых подтверждений демона: песочницей она не является.
    /// </summary>
    public static bool ReferencesOutside(string command, string root)
    {
        if (EnvUsedAsPath(command))
            return true;
        foreach (var raw in Regex.Split(command, @"[\s;&|<>()`""'=,{}]+"))
        {
            var token = raw.Trim();
            if (token.Length == 0 || token.Contains("://"))
                continue;
            if (token.StartsWith('~'))
                return true;
            // Флаги cmd вида /s, /b, /?.
            if (OperatingSystem.IsWindows() && Regex.IsMatch(token, @"^/[A-Za-z?]{1,3}$"))
                continue;
            var looksLikePath = Path.IsPathRooted(token) || token.Contains("..");
            if (!looksLikePath)
                continue;
            try
            {
                if (!IsInside(Path.GetFullPath(Path.IsPathRooted(token) ? token : Path.Combine(root, token)), root))
                    return true;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            {
                return true;
            }
        }
        return false;
    }

    // ENV_PATHS: добавлено 2026-12-07 — раньше любое `$env:`/`%VAR%` в команде делало её «командой с путями
    // вне проекта», поэтому безобидная диагностика железа (`Get-CimInstance ... $env:COMPUTERNAME`) молча
    // отклонялась демоном в safe-режиме. Теперь переменная считается путём только когда реально подставляется
    // как путь; `$HOME`/`[IO.File]`/`[Environment]` по-прежнему сразу путь (через них строят произвольный путь).
    private static readonly HashSet<string> PathEnvNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "HOMEDRIVE", "HOMEPATH",
        "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMDATA", "SYSTEMROOT", "WINDIR",
        "HOME", "PWD", "CD", "ONEDRIVE", "PUBLIC", "ALLUSERSPROFILE",
    };

    private static bool EnvUsedAsPath(string command)
    {
        if (Regex.IsMatch(command, @"\[(System\.)?(IO\.|Environment)", RegexOptions.IgnoreCase))
            return true;
        // `$HOME`, `$PWD`, `$CD` в bash/PowerShell — сразу путь.
        if (Regex.IsMatch(command, @"\$(?:\{)?(?:HOME|PWD|CD)(?:\})?\b", RegexOptions.IgnoreCase))
            return true;
        if (!Regex.IsMatch(command, @"\$(?:env:|\{env:)[A-Za-z_]\w*|%[A-Za-z_]\w*%", RegexOptions.IgnoreCase))
            return false;
        // `..` рядом с раскрытием переменной всё равно уходит из проекта (грубая, но безопасная эвристика).
        if (command.Contains("..", StringComparison.Ordinal))
            return true;
        // `$env:VAR\...`, `${env:VAR}/...`, `%VAR%\...` — переменная работает как префикс пути.
        if (Regex.IsMatch(command, @"\$(?:env:|\{env:)[A-Za-z_]\w*(?:\})?[\\/]|%[A-Za-z_]\w*%[\\/]", RegexOptions.IgnoreCase))
            return true;
        foreach (Match m in Regex.Matches(command, @"\$(?:env:|\{env:)([A-Za-z_]\w*)|%([A-Za-z_]\w*)%", RegexOptions.IgnoreCase))
        {
            var name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            if (PathEnvNames.Contains(name))
                return true;
        }
        return false;
    }

    private static readonly HashSet<string> ReadOnlyBranchFlags = new(StringComparer.Ordinal)
    {
        "-a", "--all", "-r", "--remotes", "-v", "-vv", "--verbose", "-l", "--list", "--show-current",
    };

    /// <summary>
    /// Есть ли в команде цепочки, перенаправления, подстановки или иные метасимволы оболочки (тогда по префиксу
    /// её не разрешаем). STRICT_READONLY: та же строгость, что и для команд чтения.
    /// </summary>
    public static bool IsCompound(string command) => !IsSimple(command);
}

/// <summary>bash / terminal_exec: команда в рабочей папке, с подтверждением, таймаутом и убийством дерева процессов.</summary>
public sealed partial class ShellTool
{
    // COMMAND_TIMEOUTS: таймаут выбирает общая политика (интерактив 120 с, тесты/сборки 3600 с,
    // остальное 300 с); явный timeout_seconds от модели её перекрывает. Константы оставлены для
    // совместимости с внешними вызовами.
    private const int DefaultTimeoutSeconds = 300;
    internal const int MaxTimeoutSeconds = 3600;
    // TOKEN_ECONOMY: вывод команд тоже едет в контекст на каждом шаге. Логи сборки читаются
    // по краям (начало + конец), 16k символов — ~4k токенов.
    private const int MaxOutputChars = 64_000;   // HARNESS: 64 KB на поток

    private readonly PathGuard _guard;
    private readonly ICommandApprover _approver;
    private readonly Func<CancellationToken, Task<string?>>? _gitHubToken;
    private readonly Func<bool> _loadShellSandbox;

    public ShellTool(PathGuard guard, ICommandApprover approver, Func<CancellationToken, Task<string?>>? gitHubToken = null)
        : this(guard, approver, gitHubToken, ClientConfig.LoadShellSandbox) { }

    internal ShellTool(PathGuard guard, ICommandApprover approver, Func<CancellationToken, Task<string?>>? gitHubToken,
        Func<bool> loadShellSandbox)
    {
        _guard = guard;
        _approver = approver;
        _gitHubToken = gitHubToken;
        _loadShellSandbox = loadShellSandbox;
    }

    // GIT_TOKEN_SCOPE: токен получает только команда, которая САМА начинается с git/gh. Раньше хватало «git»
    // где-то в строке: `printenv; git status` отдавал модели GIT_CONFIG_VALUE_0 с токеном в base64.
    [System.Text.RegularExpressions.GeneratedRegex(@"^\s*(git|gh)(\.exe)?\s", RegexOptions.IgnoreCase)]
    private static partial Regex GitCall();

    public async Task<ToolResult> RunAsync(ToolArgs args, string tool, CancellationToken ct)
    {
        var command = args.Required("command", tool);
        // WAIT_IS_NOT_WORK: `Start-Sleep 150` / `sleep 90` — не работа, а ожидание, которое тратит ход и
        // попадает под сторож субагентов (в реальном прогоне QA был отменён именно на таком сне).
        if (CommandPolicy.SleepOnlyReason(command) is { } sleepReason)
            return ToolResult.Fail(sleepReason);
        // BASH_DESCRIPTION: модель обязана объяснить намерение; старые вызовы без описания не ломаем.
        var description = args.Str("description")?.Trim();
        // COMMAND_TIMEOUTS: не ждём 10 минут команду, которая просто ждёт ввода; тесты/сборки — можно.
        var timeout = CommandTimeoutPolicy.Resolve(command, args.Int("timeout_seconds"));
        // Оболочка новая на каждый вызов, `cd` не сохраняется — подпапка задаётся явно и не выходит за проект.
        var cwd = args.Str("cwd") is { Length: > 0 } dir ? _guard.Resolve(dir) : _guard.Root;
        if (!Directory.Exists(cwd))
            return ToolResult.Fail($"Папка '{args.Str("cwd")}' не найдена в проекте.");
        var result = await ExecuteAsync(command, timeout, requireApproval: true, ct, useCmd: tool == "cmd_exec",
            workingDirectory: cwd, description: description);
        // Если сама оболочка не запустилась — подсказываем модели обходной путь.
        if (result.IsError && result.Output.StartsWith("Не удалось запустить команду") && tool != "cmd_exec")
            return ToolResult.Fail(result.Output + "\nОбход: выполни ту же команду через cmd_exec, а для файлов используй file_read/grep/glob/apply_patch.");
        return result;
    }

    /// <summary>Команда, уже подтверждённая вызывающим инструментом (установка программ).</summary>
    public Task<ToolResult> RunApprovedAsync(string command, int timeoutSeconds, CancellationToken ct) =>
        ExecuteAsync(command, timeoutSeconds, requireApproval: false, ct, skipPolicy: false);

    /// <summary>
    /// Оболочка для команды. PATH берётся из реестра заново, чтобы только что установленные node/python/docker
    /// были видны без перезапуска клиента.
    /// </summary>
    public static ProcessStartInfo CreateShell(string command, bool useCmd, bool wrapExitCode = true)
    {
        var psi = BuildStartInfo(command, useCmd, wrapExitCode);
        // ENV_SCRUB: дочернему процессу не передаём секреты из окружения клиента (ключи, токены, CONEXY_*).
        ScrubSecretEnvironment(psi);
        if (OperatingSystem.IsWindows())
        {
            // Переменные окружения из реестра заново: установщики прописывают JAVA_HOME, GRADLE_HOME, ANDROID_HOME и т.п.,
            // а запущенный до установки клиент их иначе не увидит. Сначала системные, потом пользовательские.
            foreach (var target in new[] { EnvironmentVariableTarget.Machine, EnvironmentVariableTarget.User })
            {
                foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables(target))
                {
                    var name = (string)entry.Key;
                    if (!name.Equals("PATH", StringComparison.OrdinalIgnoreCase) && entry.Value is string value)
                        psi.Environment[name] = Environment.ExpandEnvironmentVariables(value);
                }
            }
            var machine = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) ?? string.Empty;
            var user = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? string.Empty;
            var current = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            var merged = string.Join(';', $"{machine};{user};{current}".Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase));
            psi.Environment["PATH"] = merged;
        }
        return psi;
    }

    // ENV_SCRUB: добавлено 2026-12-13 — как scrubbedParentEnv в DeepSeek Harness: дочерние процессы не
    // наследуют секреты из окружения клиента (CONEXY_KEY, API-токены, пароли). Идентичность Conexy
    // (CONEXY_*) тоже не утекает в выполняемые команды.
    private static void ScrubSecretEnvironment(ProcessStartInfo psi)
    {
        foreach (var key in psi.Environment.Keys.Cast<string>().Where(IsSecretEnvName).ToList())
            psi.Environment.Remove(key);
    }

    private static bool IsSecretEnvName(string name) =>
        name.Contains("KEY", StringComparison.OrdinalIgnoreCase)
        || name.Contains("TOKEN", StringComparison.OrdinalIgnoreCase)
        || name.Contains("SECRET", StringComparison.OrdinalIgnoreCase)
        || name.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase)
        || name.Contains("PASSWD", StringComparison.OrdinalIgnoreCase)
        || name.Contains("CREDENTIAL", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("CONEXY_", StringComparison.OrdinalIgnoreCase);

    /// <summary>Команда, собранная самим клиентом (тесты/диагностика) — без вопроса.</summary>
    public Task<ToolResult> RunTrustedAsync(string command, int timeoutSeconds, CancellationToken ct) =>
        ExecuteAsync(command, timeoutSeconds, requireApproval: false, ct);

    /// <summary>Подтверждение команды через общий approver (консоль или сайт в режиме демона).</summary>
    public Task<bool> ApproveAsync(string title, string details, CancellationToken ct) =>
        _approver.ApproveAsync(title, details, _guard.Root, ct);

    private async Task<ToolResult> ExecuteAsync(
        string command, int timeoutSeconds, bool requireApproval, CancellationToken ct, bool useCmd = false, bool skipPolicy = false,
        string? workingDirectory = null, string? description = null)
    {
        workingDirectory ??= _guard.Root;
        if (!skipPolicy && CommandPolicy.ForbiddenReason(command) is { } reason)
            return ToolResult.Fail(reason);

        var restrictWrites = _loadShellSandbox();
        if (restrictWrites && !RestrictedLaunch.Available)
            return ToolResult.Fail(RestrictedLaunch.UnavailableMessage);

        if (requireApproval && !CommandPolicy.IsReadOnly(command, _guard.Root, workingDirectory)
            && !await _approver.ApproveCommandAsync(command, description, workingDirectory, ct))
            return ToolResult.Fail("Пользователь отклонил выполнение команды. Не повторяй её; предложи другой путь или спроси, что делать.");

        // A confirmation can outlive a change to the user's isolation setting.
        restrictWrites |= _loadShellSandbox();
        if (restrictWrites && !RestrictedLaunch.Available)
            return ToolResult.Fail(RestrictedLaunch.UnavailableMessage);

        var psi = CreateShell(command, useCmd);
        psi.WorkingDirectory = workingDirectory;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.RedirectStandardInput = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;

        // Токен GitHub с сайта подаётся git'у через окружение процесса (не попадает ни в текст команды,
        // ни в .git/config). Только для github.com и только если в команде есть вызов git.
        string? ghToken = null;
        string? ghBasic = null;
        if (_gitHubToken is not null && GitCall().IsMatch(command))
        {
            try { ghToken = await _gitHubToken(ct); }
            catch (Exception ex) when (ex is HttpRequestException or AuthRejectedException) { }
        }

        if (!string.IsNullOrEmpty(ghToken))
        {
            var basic = ghBasic = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + ghToken));
            psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
            psi.Environment["GIT_CONFIG_COUNT"] = "1";
            psi.Environment["GIT_CONFIG_KEY_0"] = "http.https://github.com/.extraheader";
            psi.Environment["GIT_CONFIG_VALUE_0"] = "AUTHORIZATION: basic " + basic;
        }

        // Credential lookup is asynchronous too; use the stricter of the requested settings.
        restrictWrites |= _loadShellSandbox();
        if (restrictWrites && !RestrictedLaunch.Available)
            return ToolResult.Fail(RestrictedLaunch.UnavailableMessage);

        // A user who enabled write isolation did not approve running without it.
        if (restrictWrites)
        {
            var sandboxed = await RunSandboxedAsync(psi, command, timeoutSeconds, ghToken, ghBasic, ct);
            return sandboxed ?? ToolResult.Fail(RestrictedLaunch.UnavailableMessage);
        }

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.Exited += (_, _) => exited.TrySetResult();
        var output = new StringBuilder();
        var sync = new object();
        var stdoutEof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderrEof = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Append(string? line, TaskCompletionSource eof)
        {
            if (line is null) { eof.TrySetResult(); return; }
            lock (sync) output.AppendLine(line);
        }

        process.OutputDataReceived += (_, e) => Append(e.Data, stdoutEof);
        process.ErrorDataReceived += (_, e) => Append(e.Data, stderrEof);

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return ToolResult.Fail("Не удалось запустить команду: " + ex.Message);
        }

        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var timedOut = false;
        try
        {
            // Ждём выход самого процесса, а не EOF вывода: запущенные командой фоновые потомки
            // (Start-Process, dev-серверы) держат pipe открытым, и ожидание EOF висело бы до таймаута.
            await exited.Task.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            if (!timedOut)
                throw;
        }

        // Exited signals the OS process, not the last asynchronous output callback. The null
        // line on *each* pipe is the actual end of its data. A surviving descendant may inherit
        // a pipe, so never let waiting for its EOF hang the tool or change the parent's exit code.
        var partial = false;
        try
        {
            await Task.WhenAll(stdoutEof.Task, stderrEof.Task).WaitAsync(TimeSpan.FromSeconds(2), ct);
        }
        catch (TimeoutException) { partial = true; }

        string text;
        lock (sync) text = output.ToString();
        return FormatOutput(command, text, ghToken, ghBasic, timedOut ? null : process.ExitCode, timeoutSeconds, partial);
    }

    /// <summary>Returns null when a write-restricted launch could not be established.</summary>
    private async Task<ToolResult?> RunSandboxedAsync(ProcessStartInfo psi, string command, int timeoutSeconds,
        string? ghToken, string? ghBasic, CancellationToken ct)
    {
        var privateTemp = Path.Combine(Path.GetTempPath(), "conexy-sandbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            RestrictedResult? sandbox;
            try
            {
                sandbox = RestrictedLaunch.Start(psi, _guard.Root, privateTemp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                sandbox = null;
            }

            if (sandbox is null)
                return null;

            using (sandbox)
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                var timedOut = false;
                try
                {
                    await sandbox.Process.WaitForExitAsync(timeoutCts.Token);
                }
                catch (OperationCanceledException)
                {
                    timedOut = !ct.IsCancellationRequested;
                    try { sandbox.Process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    if (!timedOut)
                        throw;
                }

                var stdout = ReadFileOrEmpty(sandbox.OutputFile);
                var stderr = ReadFileOrEmpty(sandbox.ErrorFile);
                return FormatOutput(command, stdout + "\n" + stderr, ghToken, ghBasic,
                    timedOut ? null : sandbox.Process.ExitCode, timeoutSeconds);
            }
        }
        finally
        {
            // These files contain unprocessed output. Attempt cleanup even on cancellation/failure.
            try { Directory.Delete(privateTemp, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // Both launch modes use this boundary for success, failure and timeout; no raw output is
    // exposed to the user/agent, clipped, or passed to parsers before known credentials are masked.
    internal static ToolResult FormatOutput(string command, string raw, string? ghToken, string? ghBasic,
        int? exitCode, int timeoutSeconds, bool partial = false)
    {
        string Mask(string text)
        {
            if (!string.IsNullOrEmpty(ghBasic))
                text = text.Replace(ghBasic, "***", StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(ghToken))
                text = text.Replace(ghToken, "***", StringComparison.Ordinal);
            return text;
        }

        // Also mask the normalized view in case terminal coloring interrupted a credential.
        var text = Compress(command, Mask(AnsiEscape().Replace(Mask(raw), string.Empty)));
        if (partial)
            text += "\n[Получен неполный вывод: поток не закрылся после завершения команды.]";

        if (exitCode is null)
        {
            var timeoutNote = CommandTimeoutPolicy.TimeoutMessage(command, timeoutSeconds);
            var waitingNote = CommandTimeoutPolicy.InputWaitingHint(text);
            var timeoutMessage = string.IsNullOrWhiteSpace(waitingNote)
                ? $"{text}\n{timeoutNote}".Trim()
                : $"{text}\n{timeoutNote}\n{waitingNote}".Trim();
            return ToolResult.Fail(timeoutMessage);
        }

        // INACTIVE_STDIN: явно подсказываем, если команда ждала ввод при закрытом stdin.
        var inputHint = CommandTimeoutPolicy.InputWaitingHint(text);
        var finalText = string.IsNullOrWhiteSpace(inputHint) ? text : text + "\n" + inputHint;
        return new ToolResult($"{finalText}\nExit code: {exitCode}".TrimStart(), exitCode != 0);
    }

    private static string ReadFileOrEmpty(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static ProcessStartInfo BuildStartInfo(string command, bool useCmd, bool wrapExitCode)
    {
        if (OperatingSystem.IsWindows() && useCmd)
        {
            var cmd = new ProcessStartInfo("cmd.exe");
            cmd.ArgumentList.Add("/d");
            cmd.ArgumentList.Add("/s");
            cmd.ArgumentList.Add("/c");
            cmd.ArgumentList.Add("chcp 65001 >nul & " + command);
            return cmd;
        }

        if (OperatingSystem.IsWindows())
        {
            if (!wrapExitCode)
            {
                var bg = new ProcessStartInfo(PowerShellExe);
                foreach (var a in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "[Console]::OutputEncoding=[Text.Encoding]::UTF8; " + command })
                    bg.ArgumentList.Add(a);
                return bg;
            }
            var psi = new ProcessStartInfo(PowerShellExe);
            psi.ArgumentList.Add("-NoLogo");
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            // UTF-8 вывод и честный код возврата: и нативных команд ($LASTEXITCODE), и упавших
            // cmdlet'ов ($?). Хвост — с новой строки, чтобы `# комментарий` в команде его не съел.
            psi.ArgumentList.Add("[Console]::OutputEncoding=[Text.Encoding]::UTF8; $global:LASTEXITCODE = 0\n" + command
                                 + "\n$__ok = $?; if ($LASTEXITCODE) { exit $LASTEXITCODE } elseif (-not $__ok) { exit 1 }");
            return psi;
        }

        var sh = new ProcessStartInfo("/bin/sh");
        sh.ArgumentList.Add("-c");
        sh.ArgumentList.Add(command);
        return sh;
    }

    private static readonly Lazy<string?> Pwsh = new(FindPwsh);

    /// <summary>PowerShell 7 (если установлен): в нём работают `&&`/`||`, которые модели пишут по привычке.</summary>
    public static bool HasPwsh => OperatingSystem.IsWindows() && Pwsh.Value is not null;

    private static string PowerShellExe => Pwsh.Value ?? "powershell.exe";

    internal static string? FindPwsh()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        var program = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var candidates = new[] { Path.Combine(program, "PowerShell", "7", "pwsh.exe") }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(dir => Path.Combine(dir.Trim(), "pwsh.exe")));
        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException) { /* мусор в PATH */ }
        }
        return null;
    }

    private static string Truncate(string text)
    {
        if (text.Length <= MaxOutputChars)
            return text;
        var half = MaxOutputChars / 2;
        return text[..half] + $"\n[... вывод обрезан: {text.Length - MaxOutputChars} символов ...]\n" + text[^half..];
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]")]
    private static partial System.Text.RegularExpressions.Regex AnsiEscape();

    [System.Text.RegularExpressions.GeneratedRegex(
        @"\b(dotnet\s+(build|test|publish|restore)|msbuild|gradlew?|mvn|npm\s+(run\s+)?(build|test)|yarn\s+(build|test)|pnpm\s+(build|test)|cargo\s+(build|test|check)|go\s+(build|test)|pytest|jest|vitest|tsc|make)\b")]
    private static partial System.Text.RegularExpressions.Regex BuildCommand();

    [System.Text.RegularExpressions.GeneratedRegex(
        @"\berror\b|\bfailed\b|\bFAIL(ED)?\b|Traceback|Unhandled exception|fatal error|Cannot find module|✗",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex ErrorLine();

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^\s*(\d+\s+(Error|Warning)\(s\)|Build (succeeded|FAILED).*|Passed!.*|Failed!.*|Tests? (run|passed|failed).*|Test Run (Failed|Successful).*|Time Elapsed:.*)\s*$")]
    private static partial System.Text.RegularExpressions.Regex SummaryLine();

    /// <summary>
    /// Вывод покомпактнее: снять ANSI, выбросить простыни пустых строк, а от сборки/тестов оставить
    /// итог и по 2 строки контекста вокруг ошибок. Остальное — по краям.
    /// </summary>
    private static string Compress(string command, string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return raw;
        var text = raw.Replace("\r\n", "\n").TrimEnd();
        text = System.Text.RegularExpressions.Regex.Replace(text, "\n{3,}", "\n\n");

        if (!BuildCommand().IsMatch(command.ToLowerInvariant()) || !ErrorLine().IsMatch(text))
            return Truncate(text);

        var lines = text.Split('\n');
        var picked = new SortedSet<int>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (!ErrorLine().IsMatch(lines[i]))
                continue;
            for (var j = Math.Max(0, i - 2); j <= Math.Min(lines.Length - 1, i + 2); j++)
                picked.Add(j);
        }
        if (picked.Count == 0)
            return Truncate(text);

        var body = string.Join('\n', picked.Select(i => lines[i]));
        if (body.Length > 6_000)
            body = body[..6_000] + "\n[... ошибки обрезаны ...]";
        var summary = string.Join('\n', lines.Where(l => SummaryLine().IsMatch(l)).TakeLast(8));
        return $"[вывод сжат: {lines.Length} строк → итог и окно вокруг ошибок]\n"
               + (summary.Length > 0 ? summary + "\n\n" : string.Empty)
               + body;
    }
}
