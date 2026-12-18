using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using ConexyAI.Desktop;
using ConexyAI.Desktop.Mcp;
using ConexyAI.Desktop.Tools;

const string Usage = """
    ConexyAI Desktop — агент правит код на этом ПК, мозг работает на сервере.

      conexy login [--url <адрес>] [--key <ключ>]   сохранить ключ (выпускается на сайте в настройках)
      conexy [--dir <папка>]                        чат с агентом; рабочая папка — текущая или --dir
      conexy --visual [--dir <папка>]               сразу открыть визуальный десктоп (веб-версию в окне)
      conexy --console [--dir <папка>]              сразу открыть консоль (важнее настройки /visual default)
      conexy logout                                 забыть ключ
      conexy selftest                               проверить локальные инструменты без сервера
      conexy doctor [--json]                        проверить вход, сервер, SignalR, папку и обновления
      conexy proxy [set <url>|off]                     прокси для сервера и SignalR (или CONEXY_HTTP_PROXY)
      conexy hooks [trust|status|forget]               хуки проекта .conexy/hooks.json
      conexy mcp add <имя> --url <url> [--header K=V]  удалённый MCP-сервер (вход в браузере)
      conexy mcp add <имя> -- npx -y <пакет>           локальный MCP-сервер (stdio)
      conexy mcp list|remove|auth|logout <имя>         статус, удаление, вход и выход MCP

    Для CI и скриптов (без TUI):
      conexy -p "<задача>" [--dir <папка>]           один ход агента, результат в stdout
        --output-format text|json|stream-json         text — только ответ, json — один объект,
                                                      stream-json — события по строке (JSONL)
        --permission-mode default|auto|plan           auto — команды без подтверждения, plan — только план
        --max-turns <N>                               окно шагов инструментов; окно автоматически продлевается (0 — без счётчика)
        --effort low|high                              сколько «думает» модель (по умолчанию high)
        --agent coder|cowork · --team · --with-mcp · --no-hooks · --timeout <сек>
        stdin дописывается к запросу: git diff | conexy -p "review this"

    Задачи с сайта на этом ПК:
      conexy projects                               список проектов, доступных сайту
      conexy projects add <папка> [--name <имя>]   добавить проект (имя по умолчанию — имя папки)
      conexy projects remove <id|имя>             убрать проект
      conexy daemon                                 фоновый режим: выполнять задачи с сайта, подтверждения — на сайте
      conexy daemon --install | --uninstall         включить/отключить автозапуск демона при входе в систему
      conexy remote [safe|full]                     что демону можно по подтверждению с сайта (по умолчанию safe)

    Агент видит и меняет файлы ТОЛЬКО внутри рабочей папки. Любая команда терминала,
    кроме чтения, выполняется после вашего подтверждения.
    """;

const string DefaultServerUrl = "https://conexyai.ru";

static string? NormalizeUrl(string? url)
{
    url = url?.Trim().Trim('"');
    if (string.IsNullOrEmpty(url))
        return null;
    if (!url.Contains("://"))
        url = "https://" + url;
    // SERVER_URL_HTTPS: ключ по http утекает в сеть открытым текстом — http только для localhost.
    return ClientConfig.IsAllowedServerUrl(url) ? url.TrimEnd('/') : null;
}

static string? Option(string[] args, string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

// INTERNAL_UPDATE_HANDOFF: скрытая команда самообновления обрабатывается раньше Ui.Init, конфига и входа —
// child запускается без окна (CreateNoWindow) и ему не нужны ни ключ, ни сервер. В справку команда не входит.
if (Updater.IsApplyUpdateCommand(args))
    return await Updater.RunApplyUpdateAsync(args);

Ui.Init();

var exitCode = await RunAsync(args);
// Запуск двойным кликом: не закрываем окно, пока пользователь не прочитает сообщение.
if (exitCode != 0 && args.Length == 0 && !Console.IsInputRedirected)
{
    Console.WriteLine("\nНажмите Enter, чтобы закрыть окно...");
    Console.ReadLine();
}
return exitCode;

static async Task<int> RunAsync(string[] args)
{
// HEADLESS: -p/--print — неинтерактивный режим для CI; TUI не запускается вовсе.
if (args.Contains("-p") || args.Contains("--print"))
    return await Headless.RunAsync(args);

// ARG_DISPATCH: подкоманда — только известное имя, и только если оно не является значением опции.
// Иначе `conexy --dir logout` удалял ключ, а папка с именем команды открывала чужую команду.
var command = CommandLine.FindCommand(args);
try
{
    switch (command)
    {
        case "-h" or "--help" or "help":
            Console.WriteLine(Usage);
            return 0;

        case "selftest":
            return await SelfTest.RunAsync(args);

        case "doctor":
            return await Doctor.RunAsync(args);

        case "logout":
        {
            // VISUAL_DESKTOP: вместе с ключом забываем и вход визуального окна, иначе на общем ПК оно
            // осталось бы авторизованным под прежним аккаунтом. Reset возвращает false, если профиль
            // удалить не удалось (его держит браузер не из этого сеанса) — тогда не врём «Ключ удалён»:
            // показываем, что делать, и завершаемся с ошибкой.
            var visualProfileCleared = VisualDesktop.Reset();
            ClientConfig.Delete();
            if (!visualProfileCleared)
            {
                Console.Error.WriteLine("Ключ удалён, но профиль визуального десктопа удалить не удалось: " +
                                        "окно ConexyAI Desktop могло сохранить вход под прежним аккаунтом.");
                Console.Error.WriteLine("Закройте окно (и фоновый процесс браузера этого профиля) и повторите: conexy logout");
                return 1;
            }
            Console.WriteLine("Ключ удалён.");
            return 0;
        }

        case "proxy":
            return ProxyCommand(args);

        case "hooks":
            return HooksCommand(args);

        // MCP_OPENCODE: управление MCP одной командой, как у OpenCode (add/list/remove/auth/logout).
        case "mcp":
            return await McpCli.RunAsync(CommandLine.ArgsAfter(args, "mcp"), Option(args, "--dir"));

        case "updatesign":
            return UpdateSigning.Command(args);

        case "updateverify":
            return UpdateSigning.VerifyCommand(args);

        case "login":
            return await LoginAsync(args);

        // WEB_DEVICE: добавлено 2026-10-18
        case "daemon":
            return await Daemon.RunAsync(args);


        // WEB_DEVICE: добавлено 2026-10-18
        case "projects":
            return ProjectsCommand(args);

        // REMOTE_APPROVAL_POLICY: уровень удалённых подтверждений меняется только локально.
        case "remote":
            return RemoteCommand(args);

        case "updatetest":
        {
            // ARG_DISPATCH: позиционные аргументы берём после подкоманды, а не args[1] — перед ней
            // могут стоять опции (--dir и т.п.), и индексы сместились бы.
            var rest = CommandLine.ArgsAfter(args, "updatetest");
            if (rest.Length < 2)
            {
                Console.Error.WriteLine("Использование: conexy updatetest <цель> <новый файл> (файл должен лежать рядом с целью)");
                return 1;
            }
            return await Updater.TestScheduleAsync(rest[0], rest[1]) ?? 1;
        }

        case "helptest":
            PrintHelp();
            return 0;

        case "cliptest":
            // cliptest --watch [секунды] — как строка ввода следит за буфером: печатает, что прикрепилось.
            if (args.Contains("--watch"))
            {
                var seconds = 10;
                var watchIndex = Array.IndexOf(args, "--watch");
                if (watchIndex + 1 < args.Length && int.TryParse(args[watchIndex + 1], out var parsedSeconds))
                    seconds = Math.Clamp(parsedSeconds, 1, 120);
                Attachments.WatchClipboardFromNow();
                Console.WriteLine($"Слежу за буфером {seconds} с…");
                var deadline = DateTime.UtcNow.AddSeconds(seconds);
                while (DateTime.UtcNow < deadline)
                {
                    if (Attachments.PollClipboard(out var notice))
                        Console.WriteLine("ATTACHED " + notice);
                    await Task.Delay(100);
                }
                Console.WriteLine("ИТОГ: " + (Attachments.Pending.Count == 0 ? "вложений нет" : Attachments.Describe()));
                return 0;
            }
            var (clipText, clipMessage) = Attachments.PasteFromClipboard();
            Console.WriteLine($"text={clipText ?? "-"} message={clipMessage ?? "-"} attached={Attachments.Pending.Count}");
            return 0;

        case "mdtest":
            Ui.AssistantStart();
            Ui.Md.Feed("# Итог\n\n**1. Ассеты** не копируются в `wwwroot`. Это довольно длинный текст, который должен переноситься по ширине окна консоли, а не вылезать за рамки `pony.ini` и `app.js`.\n\n- пункт списка с `кодом` и **жирным** текстом и очень длинным продолжением для проверки переноса строки в списке\n2. нумерованный ✅ пункт\n\n```csharp\nvar x = 1;\n```\n\n> цитата\n\n| a | b |\n|---|---|\n| 1 | 2 |\n");
            Ui.FlushText();
            return 0;

        case "mailtest":
        {
            // Проверка входа в почту: conexy mailtest name@yandex.ru (пароль приложения — в CONEXY_MAIL_PASSWORD).
            var rest = CommandLine.ArgsAfter(args, "mailtest");
            if (rest.Length < 1)
            {
                Console.Error.WriteLine("Использование: conexy mailtest <адрес>");
                return 1;
            }
            var address = rest[0];
            if (MailProvider.ForAddress(address) is not { } testProvider)
            {
                Console.WriteLine("FAIL  неизвестный домен");
                return 1;
            }
            var mailTest = new MailConnector(new ConsoleApprover());
            var (mailOk, mailMessage) = await mailTest.LoginAsync(testProvider, address,
                Environment.GetEnvironmentVariable("CONEXY_MAIL_PASSWORD") ?? "wrong-password", CancellationToken.None);
            Console.WriteLine($"{(mailOk ? "PASS" : "FAIL")}  {mailMessage}");
            return mailOk ? 0 : 1;
        }

        case "capturetest":
        {
            // Проверка снимка окна: conexy capturetest <окно> <файл.png>
            var rest = CommandLine.ArgsAfter(args, "capturetest");
            if (rest.Length < 2)
            {
                Console.Error.WriteLine("Использование: conexy capturetest <окно> <файл.png>");
                return 1;
            }
            var shot = await new WindowTools(new ConsoleApprover { AutoMode = true }, Environment.CurrentDirectory)
                .CaptureAsync(ToolArgs.Parse(System.Text.Json.JsonSerializer.Serialize(new { window = rest[0] })), CancellationToken.None);
            var lines = shot.Output.Split('\n', 2);
            File.WriteAllBytes(rest[1], Convert.FromBase64String(lines[0]["IMAGE_BASE64:image/png:".Length..]));
            Console.WriteLine(lines.ElementAtOrDefault(1));
            return 0;
        }

        case "mcptest":
        {
            // ARG_DISPATCH: --args=... — значение опции; остальные токены — после подкоманды.
            const string argsPrefix = "--args=";
            var rest = CommandLine.ArgsAfter(args, "mcptest");
            return await SelfTest.McpAsync(
                rest.Where(a => !a.StartsWith(argsPrefix, StringComparison.Ordinal)).ToArray(),
                rest.FirstOrDefault(a => a.StartsWith(argsPrefix, StringComparison.Ordinal))?[argsPrefix.Length..]);
        }

        case "downloadtest":
        {
            var rest = CommandLine.ArgsAfter(args, "downloadtest");
            if (rest.Length < 3)
            {
                Console.Error.WriteLine("Использование: conexy downloadtest <url> <файл> <версия>");
                return 1;
            }
            return await Updater.TestDownload(rest[0], rest[1], rest[2]) ? 0 : 1;
        }

        case "timertest":
            // Проверка таймера долгой команды: строка инструмента, таймер после 10 с, итог «за N с».
            if (args.Contains("--ansi"))
                Ui.ForceAnsi();
            Ui.ToolCall("bash .\\gradlew build");
            await Task.Delay(TimeSpan.FromSeconds(13));
            Ui.Idle();
            Ui.ShowToolResult(ToolResult.Ok("BUILD SUCCESSFUL\nExit code: 0"));
            return 0;

        case "teamtest":
            // Проверка панели оркестра без сервера.
            if (args.Contains("--ansi"))
                Ui.ForceAnsi();
            Ui.SetProject(Directory.GetCurrentDirectory());
            Ui.TeamRoster([("worker-1", "backend", "API и база", "src/api"), ("worker-2", "frontend", "интерфейс", "src/ui"), ("worker-3", "qa", "тесты", "tests")]);
            Ui.Busy("Команда работает");
            Ui.AgentStatus("worker-1", "backend", "editing", "Правлю api/users.cs");
            Ui.AgentStatus("worker-2", "frontend", "running", "npm run build");
            Ui.AgentStatus("worker-3", "qa", "running", "dotnet test");
            await Task.Delay(1500);
            Ui.AgentStatus("worker-3", "qa", "idle", "Готово");
            await Task.Delay(1500);
            Ui.AgentStatus("worker-1", "backend", "idle", "Готово");
            Ui.AgentStatus("worker-2", "frontend", "idle", "Готово");
            Ui.Idle();
            return 0;

        case "tuidemo":
            // OPENCODE_TUI: демо нового консольного дизайна без сервера (скриншоты и самопроверка).
            if (args.Contains("--ansi"))
                Ui.ForceAnsi();
            // Перенаправленный вывод (скриншот-превью) иначе уходит в OEM-кодировку и ломает UTF-8.
            if (Console.IsOutputRedirected)
                Console.OutputEncoding = System.Text.Encoding.UTF8;
            Ui.SetProject(Directory.GetCurrentDirectory());
            Ui.Banner(Directory.GetCurrentDirectory(), "conexyai.ru");
            Ui.HistoryLine("user", "переработай дизайн ленты под opencode и покажи, как выглядит");
            Ui.Busy("Размышление");
            // --freeze: кадр с живым спиннером и волной статуса (для превью анимации).
            if (args.Contains("--freeze"))
            {
                await Task.Delay(650);
                return 0;
            }
            await Task.Delay(1400);
            Ui.Idle();
            Ui.Thought("структура ленты и токены темы", TimeSpan.FromSeconds(6),
                "лента уже хронологическая: motion-язык вешаем на существующие строки.\nстрока размышления: радар, мерцающий глагол, живой таймер.\nстроки действий: кроссфейд глагола и пружина ширины.");
            Ui.ToolCall("bash npm run build");
            await Task.Delay(1500);
            Ui.Idle();
            Ui.ShowToolResult(ToolResult.Ok("vite v5.4.21 building for production...\n✓ 2515 modules transformed.\n✓ built in 1m 2s"));
            Ui.ToolCall("read frontend/src/components/motion/motion.css");
            await Task.Delay(500);
            Ui.Idle();
            Ui.ShowToolResult(ToolResult.Ok("696 строк"));
            Ui.ToolCall("edit frontend/src/components/ThinkingStep.tsx");
            await Task.Delay(700);
            Ui.Idle();
            Ui.ShowToolResult(ToolResult.Ok("изменений: 1 · ThinkingStep.tsx (modified)"));
            Ui.AssistantStart();
            Ui.Md.Feed("Готово: консоль говорит на языке opencode.\n\n- размышление — блок с левой линейкой и warning-глаголом\n- инструменты — иконка в две клетки и приглушённый аргумент\n\n```bash\nconexy tuidemo --ansi\n```\n\n> волна статуса идёт за 1200 мс, спиннер — 80 мс на кадр.\n");
            Ui.FlushText();
            Ui.PromptPreview();
            return 0;

        case "update":
            return await UpdateCommandAsync();

        default:
            if (args.Any(a => a is "-h" or "--help"))
            {
                Console.WriteLine(Usage);
                return 0;
            }
            return await ChatAsync(args);
    }
}
catch (AuthRejectedException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
catch (HttpRequestException ex)
{
    Console.Error.WriteLine("Не удалось связаться с сервером: " + ex.Message);
    return 3;
}
// TIMEOUT_VISIBLE: TaskCanceledException — это OperationCanceledException, и раньше он проскакивал
// мимо общего catch. Приложение падало без единой строки, окно закрывалось — со стороны «не открывается».
catch (TaskCanceledException)
{
    Console.Error.WriteLine("Сервер не ответил вовремя. Проверьте интернет и повторите запуск.");
    Console.Error.WriteLine("Если повторяется — перезапустите сервер: docker restart conexy_backend");
    return 5;
}
catch (OperationCanceledException)
{
    return 130;
}
catch (Exception ex) when (ex is not OperationCanceledException)
{
    Console.Error.WriteLine("Ошибка: " + ex.Message);
    return 4;
}
}

// WEB_DEVICE: добавлено 2026-10-18 — conexy projects [add <папка> [--name <имя>] | remove <id|имя>]
static int ProjectsCommand(string[] args)
{
    var store = ProjectStore.Load();
    var rest = args.SkipWhile(a => a != "projects").Skip(1).ToArray();
    switch (rest.FirstOrDefault()?.ToLowerInvariant())
    {
        case null or "list":
            if (store.Projects.Count == 0)
            {
                Console.WriteLine("Проектов нет. Добавьте: conexy projects add <папка> [--name <имя>]");
                return 0;
            }
            for (var i = 0; i < store.Projects.Count; i++)
            {
                var p = store.Projects[i];
                var missing = Directory.Exists(p.Path) ? string.Empty : "  (папка не найдена)";
                Console.WriteLine($"{(i == 0 ? "*" : " ")} {p.Name}  {p.Path}{missing}\n    id: {p.Id}");
            }
            Console.WriteLine("\n* — проект по умолчанию для демона.");
            return 0;

        case "add" when rest.Length >= 2 && !rest[1].StartsWith("--"):
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rest[1].Trim('"')));
            if (!Directory.Exists(path))
            {
                Console.Error.WriteLine($"Папка не найдена: {path}");
                return 1;
            }
            if (Workspace.WhyUnsafe(path) is { } unsafeProject)
            {
                Console.Error.WriteLine($"Папка «{path}» не подходит: {unsafeProject}. Укажите папку проекта, а не системную.");
                return 1;
            }
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (store.Projects.FirstOrDefault(p => p.Path.Equals(path, cmp)) is { } existing)
            {
                Console.WriteLine($"Уже добавлен: {existing.Name} ({existing.Id})");
                return 0;
            }
            var name = Option(rest, "--name") ?? Path.GetFileName(path);
            if (string.IsNullOrWhiteSpace(name))
                name = path;
            var project = new DeviceProject { Id = Guid.NewGuid().ToString(), Name = name, Path = path };
            store.Projects.Add(project);
            store.Save();
            Console.WriteLine($"Добавлен проект «{project.Name}» ({project.Id}).");
            if (Daemon.IsRunning())
                Console.WriteLine("Запущенный демон подхватит его в течение минуты.");
            return 0;

        case "remove" or "rm" when rest.Length >= 2:
            if (store.Find(rest[1]) is not { } target)
            {
                Console.Error.WriteLine($"Проект не найден: {rest[1]}");
                return 1;
            }
            store.Projects.Remove(target);
            store.Save();
            Console.WriteLine($"Удалён проект «{target.Name}».");
            return 0;

        default:
            Console.Error.WriteLine("Использование: conexy projects | projects add <папка> [--name <имя>] | projects remove <id|имя>");
            return 1;
    }
}

static int RemoteCommand(string[] args)
{
    var level = args.SkipWhile(a => a != "remote").Skip(1).FirstOrDefault()?.ToLowerInvariant();
    switch (level)
    {
        case null:
            Console.WriteLine($"Удалённые подтверждения демона: {ClientConfig.LoadRemoteApprovalLevel()}");
            Console.WriteLine("  safe — с сайта нельзя: установка программ, отправка писем, команды с путями вне проекта,");
            Console.WriteLine("         чтение/копирование файлов вне проекта и сторонние MCP (по умолчанию);");
            Console.WriteLine("  full — всё это тоже выполняется по подтверждению на сайте.");
            Console.WriteLine("Подтверждение с сайта не подписано вами криптографически: при взломе сервера или аккаунта");
            Console.WriteLine("его можно подделать. Включайте full, только если понимаете риск: conexy remote full");
            return 0;
        case ClientConfig.RemoteLevelSafe or ClientConfig.RemoteLevelFull:
            ClientConfig.SaveRemoteApprovalLevel(level);
            Console.WriteLine(level == ClientConfig.RemoteLevelFull
                ? "Включено: демон выполняет любые действия по подтверждению с сайта. Вернуть: conexy remote safe"
                : "Готово: опасные действия с сайта отклоняются демоном без запроса.");
            return 0;
        default:
            Console.Error.WriteLine("Использование: conexy remote [safe|full]");
            return 1;
    }
}

static async Task<int> LoginAsync(string[] args)
{
    var config = ClientConfig.Load();
    var previousKey = config.GetKey();
    var previousServerUrl = config.ServerUrl?.TrimEnd('/');
    // SERVER_URL_HTTPS: адрес из --url, отличный от сохранённого, — громко предупреждаем.
    if (Option(args, "--url") is { } cliUrl && NormalizeUrl(cliUrl) is { } normalizedCli)
        ClientConfig.WarnIfHostChanged(config.ServerUrl, normalizedCli, "--url");
    var url = Option(args, "--url") ?? config.ServerUrl;
    var key = Option(args, "--key");
    if (string.IsNullOrWhiteSpace(url))
    {
        Console.Write($"Адрес сервера [Enter = {DefaultServerUrl}]: ");
        var line = Console.ReadLine()?.Trim();
        // Пользователь мог вставить целую команду «conexy login --url ... --key ...» — разбираем её.
        if (!string.IsNullOrEmpty(line) && line.Contains("--"))
        {
            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            url = Option(tokens, "--url");
            key ??= Option(tokens, "--key");
        }
        else
        {
            url = string.IsNullOrEmpty(line) ? DefaultServerUrl : line;
        }
    }

    if (string.IsNullOrWhiteSpace(key))
    {
        Console.Write("Ключ (cnx_...): ");
        key = ReadSecret();
    }

    url = NormalizeUrl(url);
    if (url is null)
    {
        Console.Error.WriteLine("Неверный адрес сервера: нужен https (http — только для localhost). Пример: https://conexyai.ru");
        return 1;
    }

    if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key))
    {
        Console.Error.WriteLine("Нужны адрес сервера и ключ.");
        return 1;
    }

    // Проверяем сразу, чтобы не сохранить заведомо негодный ключ.
    using (var server = new ServerClient(url, key.Trim()))
        await server.GetTokenAsync();

    config.ServerUrl = url.TrimEnd('/');
    config.SetKey(key.Trim());
    config.Save();
    // VISUAL_DESKTOP: новый ключ или другой сервер могли принадлежать другому аккаунту — стираем вход
    // и профиль визуального окна, чтобы оно не осталось авторизованным под прежним пользователем.
    if (!string.Equals(previousKey, key.Trim(), StringComparison.Ordinal)
        || !string.Equals(previousServerUrl, config.ServerUrl, StringComparison.OrdinalIgnoreCase))
    {
        // Reset возвращает false, если профиль не удалось удалить (его держит браузер не из этого
        // сеанса): говорим об этом явно — иначе старый аккаунт мог остаться вошедшим в окне.
        if (!VisualDesktop.Reset())
        {
            Console.Error.WriteLine("Не удалось удалить профиль визуального десктопа: он мог остаться " +
                                    "вошедшим под прежним аккаунтом. Закройте окно ConexyAI Desktop и выполните: conexy logout");
        }
    }
    if (Option(args, "--proxy") is { } proxy)
    {
        if (!NetProxy.IsValid(proxy))
        {
            Console.Error.WriteLine("Неверный прокси: нужен http://, https://, socks4:// или socks5://.");
            return 1;
        }
        ClientConfig.SaveHttpProxy(proxy);
        Console.WriteLine("Прокси сохранён: " + NetProxy.Describe(proxy));
    }
    Console.WriteLine("Готово: ключ принят и сохранён. Запускайте: conexy");
    return 0;
}

static int ProxyCommand(string[] args)
{
    var value = args.SkipWhile(a => !a.Equals("proxy", StringComparison.OrdinalIgnoreCase)).Skip(1).FirstOrDefault();
    if (value is "set")
        value = args.SkipWhile(a => !a.Equals("set", StringComparison.OrdinalIgnoreCase)).Skip(1).FirstOrDefault();
    if (string.IsNullOrWhiteSpace(value) || value is "status")
    {
        var current = ClientConfig.LoadHttpProxy();
        Console.WriteLine("HTTP-прокси: " + NetProxy.Describe(current));
        Console.WriteLine("Задать: conexy proxy set http://user:pass@proxy:3128 · Убрать: conexy proxy off");
        Console.WriteLine("Переменные CONEXY_HTTP_PROXY / HTTPS_PROXY / HTTP_PROXY важнее файла.");
        return 0;
    }
    if (value is "off")
    {
        ClientConfig.SaveHttpProxy(null);
        Console.WriteLine("Прокси убран: клиент ходит напрямую.");
        return 0;
    }
    if (!NetProxy.IsValid(value))
    {
        Console.Error.WriteLine("Неверный прокси: нужен http://, https://, socks4:// или socks5://.");
        return 1;
    }
    ClientConfig.SaveHttpProxy(value);
    Console.WriteLine("Прокси сохранён: " + NetProxy.Describe(value) + ". Перезапустите клиент.");
    return 0;
}

static int HooksCommand(string[] args)
{
    var sub = args.SkipWhile(a => !a.Equals("hooks", StringComparison.OrdinalIgnoreCase)).Skip(1).FirstOrDefault() ?? "status";
    var root = Path.GetFullPath(Option(args, "--dir") ?? Directory.GetCurrentDirectory());
    var file = HookRunner.FilePathFor(root);
    switch (sub.ToLowerInvariant())
    {
        case "trust":
            if (!File.Exists(file))
            {
                Console.Error.WriteLine("Нет файла " + file);
                return 1;
            }
            HookTrust.Trust(root);
            Console.WriteLine("Хуки проекта доверены: " + root);
            return 0;
        case "forget":
            HookTrust.Forget(root);
            Console.WriteLine("Доверие хукам снято: " + root);
            return 0;
        default:
            Console.WriteLine("Файл хуков: " + (File.Exists(file) ? file : "нет") );
            Console.WriteLine("Доверие: " + (File.Exists(file) && HookTrust.IsTrusted(root, HookTrust.Hash(file)) ? "есть" : "нет"));
            Console.WriteLine("Доверить: conexy hooks trust · Снять: conexy hooks forget");
            return 0;
    }
}

// ISLAND_SURVIVE: фоновая часть приложения — демон. Ждём, пока он возьмёт островок: иначе его
// подхватит этот процесс и он исчезнет вместе с закрытым окном клиента.
static bool EnsureBackgroundUi()
{
    if (!OperatingSystem.IsWindows() || !Daemon.EnsureRunning())
        return false;
    for (var attempt = 0; attempt < 50 && Daemon.IsRunning(); attempt++)
    {
        if (IslandWindow.IsOwnedByOtherProcess || !ClientConfig.LoadIslandEnabled())
            return true;
        Thread.Sleep(100);
    }
    return false;
}

// ISLAND_DESKTOP: «Открыть десктоп» на островке и в трее — показать главное окно приложения:
// сначала поднимаем окно консоли, если оно есть, иначе открываем визуальный десктоп.
static void OpenMainWindow(ServerClient server)
{
    var own = ClientWindow.FindOwnWindow();
    if (own != IntPtr.Zero)
    {
        ClientWindow.Raise(own);
        return;
    }
    _ = VisualDesktop.OpenAsync(server);
}

static async Task<int> ChatAsync(string[] args)
{
    // CONSOLE_OWNERSHIP: интерактивный клиент стартует в консольном режиме — терминал принадлежит
    // подсказке ввода и локальным ходам. Визуальное окно (если включено) переключит владельца в OpenAsync.
    ConsoleOutput.SetOwner(ConsoleOwner.InteractiveConsole, consoleVisible: true);
    // CONSOLE_OWNERSHIP: прямые Console.Write (журнал демона, меню, команды, обновление) тоже должны
    // уважать владельца TUI — ставим единый гейт на Console.Out/Error. Демон, headless и CLI его не ставят.
    ConsoleOutput.InstallConsoleGate();
    // VISUAL_DESKTOP: запоминаем окно терминала, пока фокус в нём: после открытия визуального
    // десктопа Chromium забирает фокус, и найти терминал, чтобы скрыть/вернуть его, уже сложно.
    VisualDesktop.CaptureConsoleWindow();
    var config = ClientConfig.Load();
    var key = config.GetKey();
    if (string.IsNullOrWhiteSpace(config.ServerUrl) || string.IsNullOrWhiteSpace(key))
    {
        // Первый запуск (например двойным кликом): спрашиваем данные прямо здесь.
        Console.WriteLine("Вы ещё не вошли. Ключ выпускается на сайте в настройках.\n");
        var loginCode = await LoginAsync([]);
        if (loginCode != 0)
            return loginCode;
        config = ClientConfig.Load();
        key = config.GetKey();
    }

    // DRAG_DROP: файлы, брошенные на ярлык conexy.exe (или на островок), сразу становятся вложениями.
    // WINDOW_TITLE: по заголовку клиент находит своё окно, чтобы поднять его
    // (GetConsoleWindow в Windows Terminal возвращает невидимое окно).
    try { Console.Title = ClientWindow.WindowTitle; } catch (IOException) { }
    // Восстановление после аварии. Сам оверлей включается при работе с экраном.
    CursorOverlay.Start();
    Attention.Watch();
    // UPDATE_TAKES_EFFECT: демон после обновления крутил старую версию — перезапускаем его.
    Daemon.RestartIfStale();
    var attachIndex = Array.IndexOf(args, "--attach");
    var dropped = attachIndex >= 0 ? args.Skip(attachIndex + 1).TakeWhile(a => !a.StartsWith("--")) : args.Where(File.Exists);
    foreach (var file in dropped.ToList())
        if (Attachments.AddFile(file) is { } attachError)
            Console.Error.WriteLine(attachError);

    var root = Path.GetFullPath(Option(args, "--dir") ?? Directory.GetCurrentDirectory());
    if (!Directory.Exists(root))
    {
        Console.Error.WriteLine($"Папка не найдена: {root}");
        return 1;
    }

    // WORKSPACE_GUARD: системная папка (бывает, если клиент запущен со странным cwd) — не рабочая область.
    if (Workspace.WhyUnsafe(root) is { } unsafeRoot)
    {
        if (Option(args, "--dir") is not null)
        {
            Console.Error.WriteLine($"Папка «{root}» не подходит: {unsafeRoot}. Укажите папку проекта.");
            return 1;
        }
        var safeRoot = Workspace.Suggest();
        Console.Error.WriteLine($"Рабочая папка «{root}» не подходит: {unsafeRoot}.");
        Console.Error.WriteLine($"Беру «{safeRoot}». Сменить: /cd <папка> или запуск с --dir <папка>.");
        root = safeRoot;
    }

    // Раньше до подключения на экране было пусто: при медленном сервере окно выглядело «мёртвым».
    Ui.Info($"  Подключаюсь к {config.ServerUrl}…");

    // Ранняя проверка ключа. Если ключ отозван или заменён — предлагаем ввести новый, а не падаем.
    ServerClient? verified = null;
    for (var attempt = 0; verified is null; attempt++)
    {
        var candidate = new ServerClient(config.ServerUrl!, key!);
        try
        {
            await candidate.GetTokenAsync();
            verified = candidate;
        }
        catch (AuthRejectedException ex) when (ex.Message.Contains("недействителен") && attempt < 4 && !Console.IsInputRedirected)
        {
            candidate.Dispose();
            Ui.Error("Ключ недействителен или отозван.");
            if (Environment.GetEnvironmentVariable("CONEXY_KEY") is { Length: > 0 })
            {
                Console.Error.WriteLine("Ключ задан переменной окружения CONEXY_KEY — обновите её.");
                return 2;
            }

            Console.WriteLine("Введите новый ключ (выпускается на сайте в настройках).\n");
            try
            {
                if (await LoginAsync(["--url", config.ServerUrl!]) != 0)
                    return 1;
            }
            catch (AuthRejectedException loginEx)
            {
                Ui.Error(loginEx.Message);
            }

            config = ClientConfig.Load();
            key = config.GetKey() ?? string.Empty;
        }
    }
    using var server = verified;

    Updater.CleanupOld();
    if (!args.Contains(Updater.SkipFlag) && !Console.IsInputRedirected && await Updater.CheckAsync(server) is { } update)
    {
        Console.Write($"Доступна новая версия v{update.Version} (у вас v{Ui.Version}). Обновить сейчас? [Y/n] ");
        var answer = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (answer is not ("n" or "н" or "no" or "нет"))
        {
            var code = await Updater.ApplyAsync(update, args);
            if (code is not null)
                return code.Value;
        }
    }

    // VISUAL_DESKTOP: визуальный десктоп — та же веб-версия, но в отдельном окне на этом ПК. Окно и
    // консоль работают с одним аккаунтом; VisualDesktop.HotkeyLabel переключает между ними в любой момент.
    // Что открыть при обычном запуске, пользователь решает сам (/visual default); флаги --visual и
    // --console важнее сохранённой настройки — они для ярлыков и скриптов.
    VisualDesktop.StartHotkey();
    // VISUAL_DESKTOP: если окно закрыли крестиком, консоль возвращается на экран сама.
    VisualDesktop.StartWatcher();
    // ISLAND_SURVIVE: трей и островок — фоновая часть приложения. Держим их в демоне: закрытие окна
    // клиента крестиком больше не завершает приложение и не уносит островок с экрана, значок остаётся
    // в трее. Полный выход — только из меню трея («Закрыть Conexy»).
    var backgroundUi = EnsureBackgroundUi();
    if (!backgroundUi)
    {
        // Демона нет (не запускается) — клиент держит островок и трей сам, как раньше.
        IslandWindow.Start(server, CancellationToken.None, openDesktop: () => _ = VisualDesktop.OpenAsync(server));
        // TRAY_ICON: значок в трее — открыть Conexy, включить/выключить островок, «Закрыть Conexy».
        TrayIcon.Start(
            open: () => OpenMainWindow(server),
            toggleIsland: () =>
            {
                var enabled = !ClientConfig.LoadIslandEnabled();
                ClientConfig.SaveIslandEnabled(enabled);
                if (enabled)
                    IslandWindow.Start(server, CancellationToken.None, openDesktop: () => _ = VisualDesktop.OpenAsync(server));
                else
                    IslandWindow.Stop();
                TrayIcon.Refresh();
            },
            islandEnabled: ClientConfig.LoadIslandEnabled,
            quit: () => Environment.Exit(0));
    }
    AppDomain.CurrentDomain.ProcessExit += (_, _) =>
    {
        TrayIcon.Stop();
        // ISLAND_LIFETIME: островок принадлежит демону. Закрыли консоль — демон жив, островок и
        // трей остаются; выключить их можно из трея («скрытые значки») или /island off.
        if (!Daemon.IsRunning())
            IslandWindow.Stop();
    };

    var openVisual = args.Contains("--visual")
                     || (!args.Contains("--console") && !args.Contains("--connect") && ClientConfig.LoadVisualDefault());
    if (openVisual)
        // CONSOLE_OWNERSHIP: окно уже открылось и спрятало консоль; сообщение о переключении — осознанный
        // ответ на команду/флаг пользователя, поэтому оно пишется в консоль даже в скрытом виде (Notice).
        Ui.Notice("  " + await VisualDesktop.OpenAsync(server));

    var approver = new ConsoleApprover { AutoMode = args.Contains("--auto") };
    // EFFORT: флаг на запуск важнее сохранённого значения; /effort меняет его на лету.
    if (Option(args, "--effort") is { } effortFlag)
        ClientConfig.SaveEffort(effortFlag);
    var store = ChatStore.Load();
    // LOCAL_MCP: Google и локальные MCP-серверы живут весь сеанс (не перезапускаются при смене чата).
    await using var local = new LocalTools(approver) { ProjectDir = root };
    foreach (var line in await local.StartAsync(CancellationToken.None))
        Ui.Info("  " + line);
    if (Option(args, "--connect") is { } pluginId)
    {
        if (ConnectCatalog.Find(BuildConnectItems(local), pluginId) is { } plugin)
            await ConnectItemAsync(server, local, plugin);
        else
            Ui.Error("Неизвестный плагин. Откройте /connect для выбора.");
    }
    // NEW_CHAT_ON_START: каждый запуск клиента — свежий чат. Раньше подхватывался последний чат этой
    // папки, и «Подключаюсь к …» продолжало вчерашнюю переписку вместо новой задачи. Прошлый чат никуда
    // не девается: он открывается через /chats (общие с сайтом).
    var previousChat = store.ChatFor(root, ChatIdFor(root));
    var chatId = Guid.NewGuid();
    // Режим агента и оркестр — это настройки работы, а не история чата: переносим их в новый чат,
    // чтобы не включать заново при каждом запуске.
    if (store.Team.Contains(previousChat)) store.SetTeam(chatId, true);
    if (store.ModeOf(previousChat) is var previousMode && previousMode != "coder")
        store.SetMode(chatId, previousMode);
    var firstBanner = true;
    // DESKTOP_SESSION_STATE: /compact продолжает работу в НОВОМ чате (новом сеансе) — пересказ
    // передаём явно, а не через общее статическое поле, как раньше.
    string? carriedNote = null;
    while (true)
    {
        var next = await ChatInFolderAsync(server, approver, store, local, root, chatId, firstBanner, carriedNote);
        carriedNote = null;
        if (next is null)
            return 0;
        var previousRoot = root;
        (root, chatId, carriedNote) = next.Value;
        // MCP_OPENCODE: сменилась папка проекта — подхватываем её mcp.json (записи проекта перекрывают глобальные).
        if (root != previousRoot)
        {
            local.ProjectDir = root;
            foreach (var line in await local.StartAsync(CancellationToken.None))
                Ui.Info("  " + line);
        }
        firstBanner = false;
    }
}

static string Ago(DateTime utc)
{
    var span = DateTime.UtcNow - utc;
    if (span.TotalMinutes < 1) return "только что";
    if (span.TotalHours < 1) return $"{(int)span.TotalMinutes} мин назад";
    if (span.TotalDays < 1) return $"{(int)span.TotalHours} ч назад";
    return $"{(int)span.TotalDays} дн назад";
}

static async Task ShowHistoryAsync(ServerClient server, Guid chatId)
{
    try
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var messages = await server.GetTranscriptAsync(chatId, cts.Token);
        if (messages.Count == 0)
            return;
        var tail = messages.TakeLast(4).ToList();
        Ui.Info($"  История чата (последние {tail.Count} из {messages.Count}):");
        foreach (var m in tail)
            Ui.HistoryLine(m.Role, m.Content);
        Console.WriteLine();
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or AuthRejectedException)
    {
        // История — бонус: без неё работать можно.
    }
}

// /chats: список чатов с сервера (те же, что на сайте) + локальная привязка к папкам.
static async Task<(string Root, Guid ChatId)?> PickChatAsync(ServerClient server, ChatStore store, string root, Guid current)
{
    List<ChatItem> chats;
    try
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        chats = await server.GetChatsAsync(cts.Token);
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or AuthRejectedException)
    {
        Ui.Error("Не удалось загрузить чаты: " + ex.Message);
        return null;
    }

    var items = chats
        .Where(c => c.Kind != "students" && (c.Model is null or "conexy-coder" || store.Folders.ContainsKey(c.Id)))
        .OrderByDescending(c => c.LastActivityAt)
        .Take(30)
        .ToList();

    Console.WriteLine();
    Console.WriteLine(Ui.Bold("Чаты") + Ui.Muted(" (синхронизированы с сайтом)"));
    Console.WriteLine($"  {0,3}. {Ui.Highlight("+ Новый чат")}");
    for (var i = 0; i < items.Count; i++)
    {
        var c = items[i];
        var title = c.Title ?? c.LastMessage ?? "Без названия";
        title = string.Join(' ', title.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        if (title.Length > 42)
            title = title[..42] + "…";
        var folder = store.FolderOf(c.Id);
        var where = folder is null ? Ui.Muted("папка не выбрана") : Ui.Muted(folder);
        var mark = c.Id == current ? Ui.Green_("●") : " ";
        var pin = c.IsPinned ? "* " : string.Empty;
        Console.WriteLine($"  {i + 1,3}. {mark} {pin}{title}  {Ui.Muted($"{c.MessageCount} сообщ. · {Ago(c.LastActivityAt)}")}");
        Console.WriteLine($"         {where}");
    }

    Console.Write("\nНомер чата (Enter — отмена): ");
    var answer = Console.ReadLine()?.Trim();
    if (!int.TryParse(answer, out var n) || n < 0 || n > items.Count)
        return null;

    var chatId = n == 0 ? Guid.NewGuid() : items[n - 1].Id;
    var target = n == 0 ? null : store.FolderOf(chatId);
    if (target is null)
    {
        Console.Write($"Папка проекта для этого чата [Enter = {root}]: ");
        var line = Console.ReadLine()?.Trim().Trim('"');
        target = string.IsNullOrEmpty(line) ? root : Path.GetFullPath(Path.Combine(root, line));
        if (!Directory.Exists(target))
        {
            Ui.Error($"Папка не найдена: {target}");
            return null;
        }
    }

    store.Bind(chatId, target);
    return (target, chatId);
}


static async Task<int> UpdateCommandAsync()
{
    var config = ClientConfig.Load();
    var url = config.ServerUrl ?? DefaultServerUrl;
    using var server = new ServerClient(url, config.GetKey() ?? string.Empty);
    var info = await Updater.CheckAsync(server);
    if (info is null)
    {
        Console.WriteLine($"У вас последняя версия (v{Ui.Version}).");
        return 0;
    }

    var code = await Updater.ApplyAsync(info, [Updater.SkipFlag, "--updated"]);
    return code ?? 1;
}

static async Task<UsageInfo?> TryUsageAsync(ServerClient server)
{
    try
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await server.GetUsageAsync(cts.Token);
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or AuthRejectedException)
    {
        return null;
    }
}

// SHARE_TO_ADMIN: добавлено 2026-11-19 — /share: отправить текущий чат админам (баг или жалоба).
// Комментарий и снимок окна — по желанию; подтверждения не нужны, это собственный отчёт пользователя.
static async Task ShareCommandAsync(ServerClient server, Guid chatId)
{
    if (chatId == Guid.Empty)
    {
        Ui.Info("  Чат ещё не создан — отправьте сообщение.");
        return;
    }

    // Сервер создаёт чат первым сообщением: у нового (пустого) чата делиться ещё нечем.
    var created = true;
    try
    {
        using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        created = (await server.GetChatsAsync(probe.Token)).Any(c => c.Id == chatId);
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or AuthRejectedException)
    {
        // Сеть подвела — не блокируем отчёт: если чат и правда чужой, сервер ответит ошибкой при отправке.
    }
    if (!created)
    {
        Ui.Info("  Чат ещё не создан — отправьте сообщение.");
        return;
    }

    var choice = await Ui.ChooseAsync("Отчёт админам",
        "Отправить этот чат админам? Снимок окна Conexy поможет разобрать проблему.",
        ["Со снимком экрана", "Без снимка", "Отмена"], CancellationToken.None);
    if (choice is not (0 or 1))
    {
        Ui.Info("  Отправка отменена.");
        return;
    }

    Console.WriteLine("  Комментарий для админов: что не так? (Enter — без комментария, Esc — отмена)");
    var comment = Ui.ReadLineEcho(CancellationToken.None);
    if (comment is null)
    {
        Ui.Info("  Отправка отменена.");
        return;
    }
    comment = comment.Trim();
    if (comment.Length > 2000)
    {
        Ui.Error("Комментарий слишком длинный — максимум 2000 символов.");
        return;
    }

    byte[]? png = null;
    if (choice == 0)
    {
        Ui.Info("  Делаю снимок окна…");
        try
        {
            var (shot, _) = WindowTools.CaptureForShare(ClientWindow.WindowTitle);
            if (shot.Length <= WindowTools.MaxShareScreenshotBytes)
                png = shot;
            else
                Ui.Info("  Снимок больше 8 МБ — отправляю отчёт без скриншота.");
        }
        catch (Exception ex) when (ex is ToolException or IOException or InvalidOperationException)
        {
            Ui.Error("Не удалось сделать снимок: " + ex.Message);
        }
    }

    try
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var report = await server.ShareChatWithAdminAsync(chatId, comment.Length == 0 ? null : comment, png, cts.Token);
        Ui.Info($"  Админам отправлен чат {chatId.ToString()[..8]}{(png is null ? string.Empty : " (скриншот приложен)")} · {report}");
    }
    catch (InvalidOperationException ex)
    {
        Ui.Error(ex.Message);
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or AuthRejectedException or System.Text.Json.JsonException)
    {
        Ui.Error("Не удалось отправить отчёт: " + ex.Message);
    }
}

static void DaemonCommand(string arg, string root)
{
    switch (arg.ToLowerInvariant())
    {
        case "on" or "install" or "--install":
            var (project, added) = ProjectStore.Load().Ensure(root);
            if (added)
                Ui.Info($"Папка «{project.Name}» добавлена в проекты: сайт сможет запускать в ней задачи.");
            Daemon.Install();
            Ui.Info("Можно закрывать это окно: демон работает в фоне, задачи и подтверждения — на сайте в режиме «Мой ПК».");
            break;
        case "off" or "uninstall" or "--uninstall":
            Daemon.Uninstall();
            break;
        case "" or "status":
            var projects = ProjectStore.Load().Projects;
            Ui.Info($"Демон: {(Daemon.IsRunning() ? "работает" : "не запущен")} · автозапуск: {(Daemon.AutostartEnabled() ? "включён" : "выключен")} · проектов: {projects.Count}");
            foreach (var p in projects)
                Ui.Info($"  {p.Name}  {Ui.Muted(p.Path)}");
            Ui.Info("/daemon on — работать в фоне и запускаться с Windows · /daemon off — остановить. Журнал: " + Daemon.LogPath);
            break;
        default:
            Ui.Info("/daemon [on|off|status]");
            break;
    }
}

// INIT_COMMAND: /init — задача для агента, а не локальная команда: промпт уходит на сервер как есть,
// сервер разворачивает его в инструкцию «изучи проект и создай CONEXY.md».
static bool IsInitCommand(string prompt)
{
    var text = prompt.TrimStart();
    if (!text.StartsWith("/init", StringComparison.OrdinalIgnoreCase))
        return false;
    return text.Length == 5 || char.IsWhiteSpace(text[5]);
}

// Справка-конспект: разделы, выровненная колонка команд, описание переносится по ширине окна,
// подкоманды — отдельными строками под командой.
static void PrintHelp()
{
    (string Title, (string Command, string Text)[] Items)[] sections =
    [
        ("Проект и файлы", [
            ("/ls [путь]", "содержимое папки, папки пронумерованы"),
            ("/cd <путь|N|..>", "сменить рабочую папку (N — номер из /ls)"),
            ("/pwd", "текущая папка"),
            ("/attach <файл>", "прикрепить файл или картинку; можно перетащить файл в окно или написать @путь"),
            ("/paste", "вложить из буфера обмена (Ctrl+V или Alt+V); картинку и файл клиент подхватывает сам, как только вы их скопировали"),
            ("/detach [N]", "убрать вложение по номеру или все (Ctrl+Z — последнее)"),
            ("/rewind [N]", "откатить правки файлов за последние N ходов (команды терминала не откатываются)"),
        ]),
        ("Чат и агент", [
            ("/pods", "Conexy Pods · чат, поручения и расписание · /pods help"),
            ("/chats", "все чаты (общие с сайтом): переключиться или создать; у каждого своя папка"),
            ("/share", "пожаловаться админам на этот чат: отправить переписку с комментарием и снимком окна"),
            ("/agent coder|cowork", "Coder — код и терминал; Cowork — исследования, документы, почта (платные тарифы)"),
            ("/effort [low|high]", "сколько «думает» модель на каждом шаге; high — качество, low — дешевле и быстрее"),
            ("/compact [фокус]", "сжать длинный чат в пересказ и продолжить в новом — дешевле"),
            ("/init [фокус]", "изучить проект и создать CONEXY.md — правила, которые агент читает в каждом запуске"),
            ("/usage", "тариф и расход токенов"),
        ]),
        ("Режимы работы", [
            ("/plan on|off", "агент только изучает проект и предлагает план; выполняет после вашего одобрения"),
            ("/team on|off", "оркестр: ведущий агент собирает команду субагентов (Max, Ultra, Admin); действует в чате до /team off"),
            ("/auto", "выполнять команды без подтверждения — вкл/выкл (или флаг --auto)"),
            ("/proxy [url|off|reset]", "прокси для Telegram (если он заблокирован); по умолчанию у администратора — прокси сервера"),
            ("/http-proxy [url|off]", "прокси для сервера и SignalR (корпоративная сеть); нужен перезапуск клиента"),
            ("/island on|off|status", "островок-компаньон: отдельное окно демона поверх всех приложений по центру сверху (по умолчанию on) — чаты, виджеты, подтверждения; чаты сохраняются в общем списке. /island off — закрыть и не открывать при следующих запусках демона"),
            ("/control on|off", "полный доступ к ПК: агент сам открывает программы и сайты, кликает, печатает, жмёт клавиши без вопросов; вы видите всё на экране. Стоп — курсор в левый верхний угол"),
            ("/sandbox on|off", "потребовать изоляцию записи для shell-команд и bg_start; пока изоляция недоступна, эти команды не запускаются"),
            // LOCAL_WORKER: локальная модель ПК как субагент облачного агента.
            ("/local [on|off|url|model|test]", "локальная модель на этом ПК (Ollama/LM Studio): облачный ведущий может запускать на ней субагента"),
            ("/permissions", "команды без вопроса в этом проекте\nadd <команда> · remove N · clear"),
        ]),
        ("Консоль и визуальный десктоп", [
            ("/visual", "веб-версия ConexyAI в отдельном окне на этом ПК — как сайт, но без вкладок и адресной строки\n/gui — то же · /visual off — закрыть · /visual status — состояние"),
            ("/visual default [on|off]", "что открывать при обычном запуске conexy (двойной клик по exe): визуальный десктоп или консоль"),
            ("/console", "закрыть визуальное окно и вернуться в консоль; " + VisualDesktop.HotkeyLabel +
                         " переключает консоль ↔ визуальный режим в любой момент"),
        ]),
        ("Фоновая работа с сайта", [
            ("/daemon on", "работать в фоне и запускаться вместе с Windows: задачи с сайта («Мой ПК») выполняются и при закрытом окне; текущая папка становится проектом"),
            ("/daemon off", "остановить и убрать из автозапуска"),
            ("/daemon", "состояние, проекты и журнал"),
        ]),
        ("Подключения", [
            ("/connect", "все сервисы в одном меню: поиск, разделы, статусы\n/connect <название> — подключить (Google, почта, Telegram, MAX, VK, Битрикс24, Figma, Slack, Notion …)\n/connect list · /connect remove <id>"),
            ("/google login|logout", "Gmail, Календарь, Диск; отправка — только с подтверждения, токены только на этом ПК"),
            ("/mail login|logout", "Яндекс, Mail.ru, Рамблер, Timeweb, Beget, Рег.ру по паролю приложения; отправка — с подтверждения"),
            ("/mcp", "MCP-серверы: локальные и удалённые\ncatalog — готовые (Playwright, Context7, Sentry, Supabase, Postgres, Notion, Figma)\nadd <id> — из каталога · add <имя> <url> — удалённый (вход в браузере) · add <имя> <команда> — локальный\nauth <имя> · logout <имя> · remove <имя> · reload · config"),
            ("/skill", "скиллы агента (SKILL.md), общие с сайтом\nadd <файл|папка> · remove <имя> · on|off <имя>"),
        ]),
        ("Прочее", [
            ("/update", "проверить обновления"),
            ("/help", "эта справка"),
            ("/exit", "выход (или exit)"),
        ]),
    ];

    var column = sections.SelectMany(s => s.Items).Max(i => i.Command.Length) + 4;
    int width;
    try { width = Math.Max(60, Console.IsOutputRedirected ? 100 : Console.WindowWidth - 1); }
    catch (IOException) { width = 100; }
    var textWidth = Math.Max(30, width - column);
    var indent = new string(' ', column);

    foreach (var (title, items) in sections)
    {
        Console.WriteLine();
        Console.WriteLine("  " + Ui.Bold(Ui.Accent(title)));
        foreach (var (command, text) in items)
        {
            var lines = text.Split('\n');
            var first = true;
            foreach (var (line, sub) in lines.Select((l, i) => (l, i > 0)))
            {
                var subStart = true;
                foreach (var chunk in Wrap(line, textWidth - (sub ? 2 : 0)))
                {
                    var left = first ? "  " + Ui.Accent(command) + new string(' ', column - 2 - command.Length) : indent;
                    Console.WriteLine(left + (sub ? Ui.Muted((subStart ? "› " : "  ") + chunk) : chunk));
                    first = false;
                    subStart = false;
                }
            }
        }
    }
    Console.WriteLine();
    Console.WriteLine(Ui.Muted("  Всё остальное — задача для агента. Ctrl+C во время ответа — остановить."));
    Console.WriteLine(Ui.Muted("  Токен GitHub и MCP-серверы берутся из настроек на сайте автоматически."));
    Console.WriteLine(Ui.Muted("  Выделение текста: ведите мышью, Enter или правый клик — скопировать, Esc — отмена."));

    static IEnumerable<string> Wrap(string text, int max)
    {
        var line = new System.Text.StringBuilder();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > max)
            {
                yield return line.ToString();
                line.Clear();
            }
            if (line.Length > 0)
                line.Append(' ');
            line.Append(word);
        }
        if (line.Length > 0)
            yield return line.ToString();
    }
}

// Возвращает новую пару (папка, чат) и приписку для следующего сеанса (пересказ /compact), или null для выхода.
static async Task<(string Root, Guid ChatId, string? PendingNote)?> ChatInFolderAsync(
    ServerClient server, ConsoleApprover approver, ChatStore store, LocalTools local, string root, Guid chatId, bool firstBanner,
    string? carriedNote = null)
{
    store.Bind(chatId, root);
    approver.ProjectRoot = root;
    // WEB_DEVICE: изменено 2026-10-18 — подтверждения задач с сайта уходят на сайт, своих ходов — в консоль.
    var device = new DeviceTools(daemon: false, approver,
        line => { if (ToolCallContext.Current is not { Remote: true }) Ui.ToolCall(line); },
        server.GetGitHubTokenAsync, local, root);
    var tools = new ToolRunner(root, device.Approver, Ui.ToolCall, server.GetGitHubTokenAsync, local);
    await using var session = new AgentSession(server, tools, chatId, device)
    {
        Local = local,
        Effort = ClientConfig.LoadEffort(),
    };
    // DESKTOP_SESSION_STATE: интерактивный сеанс целиком работает в своём скоупе — ввод, вложения,
    // режимы, баннер и подсказки читают состояние session.State, а не общее на процесс.
    using var sessionScope = DesktopSessionScope.Enter(session.State);
    // Стартовые вложения (--attach и файлы, брошенные на ярлык) прикрепились до подключения — забираем их.
    Attachments.AdoptConsolePending();
    // Пересказ /compact относится к следующему сеансу в новом чате — переносим его сюда.
    if (!string.IsNullOrEmpty(carriedNote))
        session.PendingNote = carriedNote;
    try
    {
        await session.ConnectAsync(CancellationToken.None);
    }
    catch (Microsoft.AspNetCore.SignalR.HubException ex) when (ex.Message.Contains("forbidden", StringComparison.OrdinalIgnoreCase))
    {
        // Чат удалён на сайте или принадлежит другому аккаунту (ключ выпущен на другой аккаунт): забываем привязку, берём новый чат.
        store.Folders.Remove(chatId);
        store.Save();
        Ui.Info("Этот чат недоступен (удалён или чужой). Создаю новый.");
        return (root, Guid.NewGuid(), null);
    }

    Ui.Banner(root, server.BaseUrl.Replace("https://", string.Empty));
    Ui.SetProject(root);
    // VISUAL_DESKTOP: команда должна быть на виду, а не только в /help — пользователь должен видеть,
    // как переключиться в веб-версию и обратно, без поиска по справке.
    Ui.Info(VisualDesktop.IsSupported
        ? "  Визуальный десктоп: /visual — веб-версия в отдельном окне · " + VisualDesktop.HotkeyLabel + " — переключение консоль ↔ окно · /visual default — что открывать при запуске"
        : "  Веб-версия: /visual — открыть ConexyAI в браузере");
    if (firstBanner && approver.AutoMode)
        Ui.Info("  Авто-режим включён: команды выполняются без подтверждения.");
    // WEB_DEVICE: добавлено 2026-10-18 — на сервере побеждает последняя регистрация устройства.
    if (firstBanner && Daemon.IsRunning())
        Ui.Info("  Демон conexy запущен: до конца этого сеанса задачи с сайта идут сюда, демон вернёт их себе в течение минуты после выхода.");
    Ui.Info($"  Чат {chatId.ToString()[..8]} · /chats — список чатов, /cd — сменить проект");
    await ShowHistoryAsync(server, chatId);
    var listed = new List<string>();
    var usage = await TryUsageAsync(server);
    Ui.SetUsage(usage);
    // Оркестр — настройка чата: включённый один раз, он работает до /team off (и переживает перезапуск).
    // Если тариф больше не позволяет — снимаем флаг.
    if (store.Team.Contains(chatId) && usage is { TeamAllowed: false })
        store.SetTeam(chatId, false);
    Ui.TeamMode = session.Orchestra = store.Team.Contains(chatId);
    // Агент — настройка чата; Cowork только на платном тарифе.
    if (store.ModeOf(chatId) == "cowork" && usage is { CoworkAllowed: false })
        store.SetMode(chatId, "coder");
    Ui.AgentMode = session.Mode = store.ModeOf(chatId);
    if (session.Orchestra)
        Ui.Info("  Оркестр агентов включён в этом чате · /team off — выключить");
    if (local.Google.Connected)
        Ui.Info($"  Google подключён: {local.Google.Email} · агент видит Gmail, Календарь и Диск");
    if (local.Mail.Connected)
        Ui.Info($"  Почта подключена: {local.Mail.Email} ({local.Mail.ProviderTitle})");

    while (true)
    {
        var prompt = Ui.ReadPrompt(approver.AutoMode, root);
        if (prompt is null || prompt.Trim().Equals("exit", StringComparison.OrdinalIgnoreCase))
            return null;
        if (string.IsNullOrWhiteSpace(prompt) && Attachments.Pending.Count == 0)
            continue;

        // Команды терминала Windows, набранные внутри клиента («conexy daemon --install», «/ conexy …»).
        if (prompt.TrimStart('/', ' ').StartsWith("conexy ", StringComparison.OrdinalIgnoreCase))
        {
            var shellCommand = prompt.TrimStart('/', ' ')["conexy ".Length..].Trim();
            if (shellCommand.StartsWith("daemon", StringComparison.OrdinalIgnoreCase))
                prompt = shellCommand.Contains("--uninstall") ? "/daemon off" : shellCommand.Contains("--install") ? "/daemon on" : "/daemon";
            else
            {
                Ui.Info("Это команда для терминала Windows (cmd/PowerShell), а не для чата. Внутри conexy — команды со слешем: /help.");
                continue;
            }
        }

        if (prompt.StartsWith('/') && !IsInitCommand(prompt))
        {
            var parts = prompt.Trim().Split(' ', 2, StringSplitOptions.TrimEntries);
            var arg = parts.Length > 1 ? parts[1].Trim('"') : string.Empty;
            switch (parts[0].ToLowerInvariant())
            {
                case "/exit" or "/quit":
                    return null;
                case "/help":
                    PrintHelp();
                    break;
                case "/pwd":
                    Console.WriteLine(root);
                    break;
                case "/attach":
                    if (arg.Length == 0)
                        Ui.Info("Укажите файл: /attach путь  (или перетащите файл в окно, или Ctrl+V / /paste для буфера обмена)");
                    foreach (var file in arg.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var path = Path.IsPathRooted(file.Trim().Trim('"')) ? file : Path.Combine(root, file.Trim().Trim('"'));
                        if (Attachments.AddFile(path) is { } attachError)
                            Ui.Error(attachError);
                    }
                    if (Attachments.Pending.Count > 0)
                        Ui.Info("  Вложения: " + Attachments.Describe());
                    break;
                case "/paste":
                    var (pastedText, pasteMessage) = Attachments.PasteFromClipboard();
                    if (pastedText is not null)
                        Ui.Info("  В буфере текст — вставьте его в строку ввода (Ctrl+V).");
                    else if (pasteMessage is not null)
                        Ui.Info("  " + pasteMessage + (Attachments.Pending.Count > 0 ? " · допишите текст и нажмите Enter" : string.Empty));
                    break;
                case "/detach":
                    if (arg.Length == 0)
                        Attachments.Clear();
                    else if (!int.TryParse(arg, out var number) || !Attachments.Remove(number))
                        Ui.Error("Нет вложения с таким номером.");
                    Ui.Info(Attachments.Pending.Count == 0 ? "  Вложений нет." : "  Вложения: " + Attachments.Describe());
                    break;
                case "/pods":
                    await server.PodsAsync(arg);
                    break;
                case "/chats":
                    if (await PickChatAsync(server, store, root, chatId) is { } picked)
                        return (picked.Root, picked.ChatId, null);
                    break;
                // SHARE_TO_ADMIN: добавлено 2026-11-19 — /share: отчёт админам по текущему чату.
                case "/share":
                    await ShareCommandAsync(server, chatId);
                    break;
                case "/usage":
                    usage = await TryUsageAsync(server);
                    Ui.SetUsage(usage);
                    if (usage is null)
                        Ui.Error("Не удалось получить данные о тарифе.");
                    else
                        Ui.PrintStatus();
                    break;
                case "/agent":
                    var wantMode = arg.ToLowerInvariant() switch
                    {
                        "" => session.Mode == "coder" ? "cowork" : "coder",
                        "coder" or "code" or "кодер" => "coder",
                        "cowork" or "коворк" => "cowork",
                        _ => null,
                    };
                    if (wantMode is null)
                    {
                        Ui.Error("Используйте: /agent, /agent coder или /agent cowork");
                        break;
                    }
                    if (wantMode == "cowork")
                    {
                        usage ??= await TryUsageAsync(server);
                        if (usage is { CoworkAllowed: false })
                        {
                            Ui.Error($"Cowork доступен на платных тарифах (ваш тариф: {usage.Tier}). Подключить — на сайте.");
                            break;
                        }
                    }
                    Ui.AgentMode = session.Mode = wantMode;
                    store.SetMode(chatId, wantMode);
                    Ui.Info(wantMode == "cowork"
                        ? "Агент: Cowork — исследования, документы (.docx/.xlsx/.pptx сохраняются в папку), почта и сервисы. Терминала у Cowork нет."
                          + (session.Orchestra ? " Оркестр работает только в Coder." : string.Empty)
                        : "Агент: Coder — код, файлы и терминал.");
                    break;
                case "/effort":
                {
                    var value = arg.Trim().ToLowerInvariant();
                    if (value is "low" or "high")
                    {
                        session.Effort = value;
                        ClientConfig.SaveEffort(value);
                        Ui.Info("  Усилие модели: " + value + " (сохранено).");
                    }
                    else
                    {
                        Ui.Info("  Текущее усилие: " + session.Effort + " · /effort low|high");
                    }
                    break;
                }
                case "/google":
                    await GoogleCommandAsync(server, local, arg);
                    break;
                case "/connect" or "/connections":
                    await ConnectCommandAsync(server, local, arg);
                    break;
                case "/mcp" when arg.Equals("catalog", StringComparison.OrdinalIgnoreCase):
                    await ConnectMenuAsync(server, local);
                    break;
                case "/mcp":
                    await McpCommandAsync(local, arg);
                    break;
                case "/mail":
                    await MailCommandAsync(local, arg);
                    break;
                case "/skill" or "/skills":
                    await SkillCommandAsync(server, root, arg);
                    break;
                case "/rewind":
                    await RewindCommandAsync(session, tools, arg);
                    break;
                case "/permissions":
                    PermissionsCommand(approver, root, arg);
                    break;
                case "/plan":
                    session.PlanMode = arg.ToLowerInvariant() switch
                    {
                        "on" or "вкл" => true,
                        "off" or "выкл" => false,
                        _ => !session.PlanMode,
                    };
                    Ui.PlanMode = session.PlanMode;
                    Ui.Info(session.PlanMode
                        ? "Режим плана: агент только изучает проект и предлагает план, правки и изменяющие команды заблокированы. После ответа можно одобрить план. /plan — выключить."
                        : "Режим плана выключен: агент снова может менять файлы.");
                    break;
                // HTTP_PROXY: прокси для сервера и SignalR (корпоративная сеть).
                case "/http-proxy":
                {
                    var value = arg.Trim();
                    if (value.Length == 0 || value is "status")
                    {
                        Ui.Info("  HTTP-прокси: " + NetProxy.Describe(ClientConfig.LoadHttpProxy()));
                        Ui.Info("  /http-proxy <url> — задать · /http-proxy off — напрямую. Нужен перезапуск клиента.");
                    }
                    else if (value is "off")
                    {
                        ClientConfig.SaveHttpProxy(null);
                        Ui.Info("  Прокси убран. Перезапустите conexy.");
                    }
                    else if (!NetProxy.IsValid(value))
                    {
                        Ui.Error("Нужен http://, https://, socks4:// или socks5://.");
                    }
                    else
                    {
                        ClientConfig.SaveHttpProxy(value);
                        Ui.Info("  Прокси сохранён: " + NetProxy.Describe(value) + ". Перезапустите conexy.");
                    }
                    break;
                }
                // TELEGRAM_PROXY: свой прокси для Telegram на этом ПК.
                case "/proxy":
                {
                    var value = arg.Trim();
                    if (value.Length == 0)
                    {
                        var current = await TelegramLogin.ResolveProxyAsync(CancellationToken.None);
                        Ui.Info("Прокси для Telegram: " + TelegramLogin.DescribeProxy(current)
                            + (ClientConfig.LoadProxy() is null && current is not null ? " (с сервера)" : string.Empty)
                            + ". /proxy <socks5://логин:пароль@хост:порт> · /proxy off — напрямую · /proxy reset — как на сервере");
                    }
                    else if (value.Equals("reset", StringComparison.OrdinalIgnoreCase))
                    {
                        ClientConfig.SaveProxy(null);
                        Ui.Info("Свой прокси убран.");
                    }
                    else if (value.Equals("off", StringComparison.OrdinalIgnoreCase) || TelegramLogin.IsValidProxy(value))
                    {
                        ClientConfig.SaveProxy(value);
                        Ui.Info("Прокси для Telegram: " + TelegramLogin.DescribeProxy(value.Equals("off", StringComparison.OrdinalIgnoreCase) ? null : value) + ". Уже подключённый Telegram — переподключите: /connect telegram.");
                    }
                    else
                        Ui.Error("Нужен адрес вида socks5://логин:пароль@хост:порт или http://хост:порт.");
                    break;
                }
                // PC_CONTROL: полный доступ агента к экрану, мыши и клавиатуре (сохраняется, действует и на задачи с сайта).
                // ISLAND_WINDOW: островок-компаньон — ОТДЕЛЬНОЕ окно поверх всех приложений по центру
                // сверху (заменил круглый пузырёк), живёт, пока работает демон.
                case "/island":
                {
                    // on/off сохраняются в конфиг: демон поднимает окно при старте, пока выбор не
                    // выключен. В открытом окне островок выключается тумблером в его настройках.
                    var mode = arg.Trim().ToLowerInvariant();
                    if (mode is "on" or "вкл" or "включить" or "show" or "показать")
                    {
                        ClientConfig.SaveIslandEnabled(true);
                        ApprovalBadge.Reset();
                        Attention.Clear();
                        IslandWindow.Start(server, CancellationToken.None, openDesktop: () => _ = VisualDesktop.OpenAsync(server));
                        TrayIcon.Refresh();
                        Ui.Info("Островок включён: он висит поверх всех приложений по центру сверху и при следующих запусках демона тоже.");
                    }
                    else if (mode is "off" or "выкл" or "выключить" or "hide" or "убрать")
                    {
                        ClientConfig.SaveIslandEnabled(false);
                        ApprovalBadge.Reset();
                        Attention.Clear();
                        IslandWindow.Stop();
                        TrayIcon.Refresh();
                        Ui.Info("Островок выключен и закрыт. Вернуть: /island on.");
                    }
                    else if (mode is "status" or "статус" or "")
                    {
                        Ui.Info(IslandWindow.Describe());
                    }
                    else
                    {
                        Ui.Info("Использование: /island on|off|status — островок-компаньон поверх всех приложений (по умолчанию on).");
                    }
                    break;
                }                // VISUAL_DESKTOP: веб-версия ConexyAI в отдельном окне рядом с консолью.
                case "/visual" or "/gui":
                {
                    // /visual default [on|off] — две части: разбираем глагол и значение отдельно.
                    var space = arg.IndexOf(' ');
                    var verb = (space < 0 ? arg : arg[..space]).ToLowerInvariant();
                    var param = space < 0 ? string.Empty : arg[(space + 1)..].Trim().ToLowerInvariant();
                    switch (verb)
                    {
                        case "off" or "close" or "закрыть":
                            Ui.Info(VisualDesktop.Close()
                                ? "Визуальный десктоп закрыт. Вернуться: /visual."
                                : "Визуальный десктоп сейчас не открыт. /visual — открыть.");
                            break;
                        case "status" or "статус":
                            Ui.Info("  " + VisualDesktop.Describe());
                            break;
                        // VISUAL_DESKTOP: что открывать при обычном запуске (двойной клик по exe) —
                        // решает пользователь, а не разработчик: у кого-то консоль, у кого-то окно.
                        case "default" or "по-умолчанию":
                        {
                            if (param.Length == 0)
                            {
                                Ui.Info("  При обычном запуске conexy сейчас открывается: " +
                                        (ClientConfig.LoadVisualDefault() ? "визуальный десктоп (окно)." : "консоль.") +
                                        " Задать: /visual default on|off");
                                break;
                            }
                            if (param is not ("on" or "вкл" or "визуальный" or "окно" or "off" or "выкл" or "консоль"))
                            {
                                Ui.Info("  Использование: /visual default on|off (on — окно, off — консоль)");
                                break;
                            }
                            var visualByDefault = param is "on" or "вкл" or "визуальный" or "окно";
                            ClientConfig.SaveVisualDefault(visualByDefault);
                            // Переключили на консоль — сразу возвращаем её, чтобы выбор был виден сразу.
                            if (!visualByDefault)
                                VisualDesktop.ShowConsole();
                            Ui.Info(visualByDefault
                                ? "По умолчанию при запуске conexy теперь открывается визуальный десктоп (окно). Флаг --console важнее."
                                : "По умолчанию при запуске conexy теперь открывается консоль — окно закрыто, вы в терминале. Флаг --visual важнее.");
                            break;
                        }
                        default:
                            Ui.Info("  Открываю визуальный десктоп…");
                            // CONSOLE_OWNERSHIP: после открытия окна консоль скрыта — сообщение о
                            // результате всё равно печатаем (Notice), пользователь ждёт ответа на /visual.
                            Ui.Notice("  " + await VisualDesktop.OpenAsync(server));
                            break;
                    }
                    break;
                }
                case "/console":
                    Ui.Info(VisualDesktop.ShowConsole()
                        ? "Закрыл визуальный десктоп — вы в консоли. Вернуться: /visual или " + VisualDesktop.HotkeyLabel + "."
                        : "Визуальный десктоп сейчас не открыт — вы уже в консоли. /visual — открыть веб-версию.");
                    break;
                case "/control":
                {
                    var enable = arg.ToLowerInvariant() switch
                    {
                        "on" or "вкл" => true,
                        "off" or "выкл" => false,
                        _ => !ClientConfig.LoadFullPcControl(),
                    };
                    ClientConfig.SaveFullPcControl(enable);
                    // PC_CONTROL: сервер сразу узнаёт о режиме — промпт агента меняется в этом же чате.
                    _ = Task.Run(async () =>
                    {
                        try { await session.RegisterAsync(); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { }
                    });
                    Ui.Info(enable
                        ? "Полный доступ к ПК включён: агент сам открывает программы, кликает и печатает без вопросов — вы видите всё на экране, каждое действие пишется здесь. " +
                          "Аварийная остановка: уведите курсор в левый верхний угол экрана или нажмите Esc здесь. /control off — выключить."
                        : "Полный доступ выключен: каждое действие агента на экране (клик, текст, клавиши) сначала подтверждаете вы.");
                    break;
                }
                case "/sandbox":
                {
                    var enable = arg.ToLowerInvariant() switch
                    {
                        "on" or "вкл" => true,
                        "off" or "выкл" => false,
                        _ => !ClientConfig.LoadShellSandbox(),
                    };
                    try { ClientConfig.SaveShellSandbox(enable); }
                    catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
                    {
                        Ui.Error("Не удалось сохранить настройку изоляции. Проверьте, что файл настроек Desktop доступен и не повреждён.");
                        break;
                    }
                    Ui.Info(enable
                        ? "Требование изоляции записи сохранено. Изолированный запуск пока недоступен: shell-команды и bg_start не будут запускаться. /sandbox off снимает это требование."
                        : "Требование изоляции записи снято. Shell-команды и bg_start используют обычные права и действующие правила подтверждения.");
                    break;
                }
                case "/compact":
                    if (await CompactCommandAsync(session, arg) is { } fresh)
                        return (root, fresh, session.PendingNote);
                    break;
                case "/team":
                    bool wantTeam;
                    switch (arg.ToLowerInvariant())
                    {
                        case "": wantTeam = !session.Orchestra; break;
                        case "on" or "вкл": wantTeam = true; break;
                        case "off" or "выкл": wantTeam = false; break;
                        default:
                            Ui.Error("Используйте: /team, /team on или /team off");
                            continue;
                    }
                    if (wantTeam)
                    {
                        usage ??= await TryUsageAsync(server);
                        if (usage is { TeamAllowed: false })
                        {
                            Ui.Error($"Оркестр агентов доступен на Max и Ultra (ваш тариф: {usage.Tier}).");
                            break;
                        }
                    }
                    if (wantTeam == session.Orchestra)
                    {
                        Ui.Info(wantTeam ? "Оркестр уже включён в этом чате." : "Оркестр уже выключен.");
                        break;
                    }
                    Ui.TeamMode = session.Orchestra = wantTeam;
                    store.SetTeam(chatId, wantTeam);
                    Ui.Info(wantTeam
                        ? "Оркестр включён: ведущий агент собирает команду субагентов. Работает в этом чате, пока не выключите: /team off"
                        : "Оркестр выключен: субагенты больше не запускаются, работает один агент.");
                    break;
                // LOCAL_WORKER: локальная модель на этом ПК, которую облачный ведущий берёт субагентом.
                case "/local":
                {
                    var localParts = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    var action = localParts.Length > 0 ? localParts[0].ToLowerInvariant() : string.Empty;
                    var value = localParts.Length > 1 ? localParts[1] : string.Empty;
                    switch (action)
                    {
                        case "":
                        {
                            var current = ClientConfig.LoadLocalModel();
                            var status = current.Enabled ? "включена" : "выключена";
                            Ui.Info($"Локальная модель {status}: {current.Model} @ {current.Url}. " +
                                    "Команды: `/local on|off`, `/local url <адрес>`, `/local model <имя>`, `/local test`.");
                            break;
                        }
                        case "on" or "вкл":
                            ClientConfig.SaveLocalModel(enabled: true);
                            Ui.Info("Локальная модель включена: облачный ведущий может запускать на ней субагента.");
                            break;
                        case "off" or "выкл":
                            ClientConfig.SaveLocalModel(enabled: false);
                            Ui.Info("Локальная модель выключена: помощники работают только на облачных моделях.");
                            break;
                        case "url":
                            if (string.IsNullOrWhiteSpace(value))
                            {
                                Ui.Error("Используйте: /local url http://127.0.0.1:11434/v1");
                                break;
                            }
                            ClientConfig.SaveLocalModel(url: value);
                            Ui.Info($"Адрес локальной модели: {ClientConfig.LoadLocalModel().Url}");
                            break;
                        case "model":
                            if (string.IsNullOrWhiteSpace(value))
                            {
                                Ui.Error("Используйте: /local model qwen2.5-coder:7b");
                                break;
                            }
                            ClientConfig.SaveLocalModel(model: value);
                            Ui.Info($"Модель: {ClientConfig.LoadLocalModel().Model}");
                            break;
                        case "test":
                        {
                            Ui.Info("Проверяю локальную модель…");
                            var (ok, detail) = await ConexyAI.Desktop.Tools.LocalModelClient.ProbeAsync();
                            if (ok)
                                Ui.Info(detail);
                            else
                                Ui.Error(detail);
                            break;
                        }
                        default:
                            Ui.Error("Используйте: /local, /local on|off, /local url <адрес>, /local model <имя>, /local test");
                            break;
                    }
                    break;
                }
                case "/update":
                    if (await Updater.CheckAsync(server) is { } found)
                    {
                        var code = await Updater.ApplyAsync(found, [Updater.SkipFlag]);
                        if (code is not null)
                            Environment.Exit(code.Value);
                    }
                    else
                        Ui.Info($"У вас последняя версия (v{Ui.Version}).");
                    break;
                case "/daemon":
                    DaemonCommand(arg, root);
                    break;
                case "/auto":
                    approver.AutoMode = !approver.AutoMode;
                    Ui.Info(approver.AutoMode
                        ? "Авто-режим включён: команды выполняются без подтверждения (опасные по-прежнему блокируются)."
                        : "Авто-режим выключен: команды требуют подтверждения.");
                    break;
                case "/ls":
                    ListFolder(arg.Length == 0 ? root : ResolveFolder(root, arg, listed), listed);
                    break;
                case "/cd":
                    var target = ResolveFolder(root, arg, listed);
                    if (Directory.Exists(target))
                    {
                        var full = Path.GetFullPath(target);
                        return (full, store.ChatFor(full, ChatIdFor(full)), null);
                    }
                    Console.Error.WriteLine($"Папка не найдена: {target}");
                    break;
                default:
                    Console.Error.WriteLine("Неизвестная команда. /help — список.");
                    break;
            }
            continue;
        }

        // Пути файлов в тексте (перетащили в окно / @файл) становятся вложениями.
        var attachedBefore = Attachments.Pending.Count;
        var attachErrors = new List<string>();
        prompt = Attachments.ExtractFiles(prompt, root, attachErrors);
        foreach (var message in attachErrors)
            Ui.Error(message);
        if (Attachments.Pending.Count > attachedBefore)
            Ui.Info("  + " + string.Join(", ", Attachments.Pending.Skip(attachedBefore).Select(a => a.FileName)));
        if (prompt.Length == 0)
        {
            if (Attachments.Pending.Count == 0)
                continue;
            prompt = "Посмотри вложения.";
        }

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            string? next = prompt;
            while (next is not null)
            {
                var error = await session.AskAsync(next, cts.Token);
                next = null;
                if (error is not null)
                {
                    Ui.Error(error);
                    break;
                }

                // Режим плана: план готов — человек решает, выполнять ли его (как «exit plan mode» в Claude Code).
                if (session.PlanMode && session.LastAnswer.Length > 0)
                {
                    var choice = await Ui.ChooseAsync("План готов", "Выполнить предложенный план?",
                        ["Да — выполнить план", "Нет — доработать план (напишите, что изменить)", "Выйти из режима плана"], cts.Token);
                    if (choice is 0 or 2)
                        Ui.PlanMode = session.PlanMode = false;
                    if (choice == 0)
                        next = "План одобрен. Выполни его полностью, шаг за шагом, и проверь результат.";
                }
            }
        }
        catch (InvalidOperationException ex)
        {
            Ui.Error(ex.Message);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
        usage = await TryUsageAsync(server) ?? usage;
        Ui.SetUsage(usage);
    }
}

// /google: вход в Google (OAuth в браузере), выход и статус.
static async Task GoogleCommandAsync(ServerClient server, LocalTools local, string arg)
{
    switch (arg.ToLowerInvariant())
    {
        case "" or "status":
            Ui.Info(local.Google.Connected
                ? $"  Google подключён: {local.Google.Email}. Агент может читать почту, календарь и диск. /google logout — отключить."
                : "  Google не подключён. /google login — войти (откроется браузер).");
            break;
        case "login":
            var id = Environment.GetEnvironmentVariable("CONEXY_GOOGLE_CLIENT_ID");
            var secret = Environment.GetEnvironmentVariable("CONEXY_GOOGLE_CLIENT_SECRET");
            if (string.IsNullOrWhiteSpace(id))
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                try
                {
                    var info = await server.GetClientInfoAsync(cts.Token);
                    (id, secret) = (info?.GoogleClientId, info?.GoogleClientSecret);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
            }
            if (string.IsNullOrWhiteSpace(id))
            {
                Ui.Error("Вход в Google ещё не настроен на сервере. Можно указать свой OAuth-клиент (тип «Desktop app») в переменных CONEXY_GOOGLE_CLIENT_ID и CONEXY_GOOGLE_CLIENT_SECRET.");
                break;
            }
            var (ok, message) = await local.Google.LoginAsync(id.Trim(), string.IsNullOrWhiteSpace(secret) ? null : secret.Trim(), CancellationToken.None);
            if (ok)
                Ui.Info("  " + Ui.Green_(message) + Ui.Muted(" · попробуйте: «что нового в почте?»"));
            else
                Ui.Error(message);
            break;
        case "logout":
            await local.Google.LogoutAsync();
            Ui.Info("  Google отключён, доступ отозван.");
            break;
        default:
            Ui.Error("Используйте: /google, /google login или /google logout");
            break;
    }
}

// /mcp: локальные MCP-серверы из mcp.json.
static async Task McpCommandAsync(LocalTools local, string arg)
{
    var parts = arg.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    switch (parts.FirstOrDefault()?.ToLowerInvariant())
    {
        case null or "list":
            Console.WriteLine(Ui.Bold("MCP на этом ПК"));
            Console.WriteLine("  " + (local.Google.Connected
                ? Ui.Green_("●") + $" google (встроенный): {local.Google.Email} · {local.Google.Tools.Count} инструм."
                : Ui.Muted("○ google (встроенный): не подключён — /google login")));
            Console.WriteLine("  " + (local.Mail.Connected
                ? Ui.Green_("●") + $" mail (встроенный): {local.Mail.Email} · {local.Mail.Tools.Count} инструм."
                : Ui.Muted("○ mail (встроенный): Яндекс/Mail.ru не подключены — /mail login")));
            foreach (var s in local.Servers)
                Console.WriteLine("  " + (s.Error is null
                    ? Ui.Green_("●") + $" {s.Name}: {s.Tools.Count} инструм. " + Ui.Muted(string.Join(", ", s.Tools.Take(6).Select(t => t.Tool)) + (s.Tools.Count > 6 ? ", …" : string.Empty))
                    : Ui.Highlight("×") + $" {s.Name}: {s.Error}"));
            if (local.Servers.Count == 0)
                Ui.Info("  Своих серверов нет. Добавить: /mcp add <имя> <url> · готовые: /mcp catalog");
            if (local.LimitWarning() is { } warning)
                Ui.Error(warning);
            Ui.Info($"  Конфиг: {McpConfig.FilePath}" +
                    (McpConfig.ProjectFilePath(local.ProjectDir) is { } projectPath ? $" + проектный {projectPath}" : string.Empty));
            // MCP_TRUST: неподтверждённый проектный конфиг виден сразу — иначе «серверы пропали» без причины.
            if (McpConfig.ProjectFilePath(local.ProjectDir) is { } untrustedPath
                && McpConfig.LoadFile(untrustedPath).Servers.Count > 0
                && !McpTrust.IsTrusted(local.ProjectDir, McpTrust.Hash(untrustedPath)))
                Ui.Error("  Проектный mcp.json не подтверждён — его серверы не подключены. Подтвердить: /mcp trust");
            break;
        case "catalog":
            var installed = McpConfig.Load().Servers;
            Console.WriteLine(Ui.Bold("Каталог MCP") + Ui.Muted(" · установить: /mcp add <id>"));
            foreach (var e in McpCatalog.Entries)
            {
                var has = installed.Values.Any(s => s.CatalogId == e.Id) || installed.ContainsKey(e.Id);
                Console.WriteLine($"  {(has ? Ui.Green_("●") : Ui.Muted("○"))} {Ui.Bold(e.Id),-12} {e.Title}");
                Console.WriteLine("      " + Ui.Muted(e.Description));
            }
            Ui.Info("  Удалённые серверы подключаются по URL (вход в браузере, Node.js не нужен); локальным нужен Node.js (npx), «Telegram (личный аккаунт)» — ещё и uv. Ключи хранятся зашифрованными.");
            break;
        case "add" when parts.Length == 2:
            if (McpCatalog.Find(parts[1]) is not { } entry)
            {
                Ui.Error($"В каталоге нет «{parts[1]}» (список: /mcp catalog). Свой сервер: /mcp add <имя> <команда ...>");
                break;
            }
            await InstallFromCatalogAsync(local, entry);
            break;
        case "add" when parts.Length == 3:
            var config = McpConfig.Load();
            // MCP_OPENCODE: /mcp add <имя> <url> — удалённый сервер напрямую (вход в браузере при запуске).
            if (parts[2].StartsWith("http://", StringComparison.OrdinalIgnoreCase) || parts[2].StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                config.Servers[parts[1]] = new McpServerEntry { Url = parts[2].Trim() };
                config.Save();
                Ui.Info($"  Добавлен «{parts[1]}» (удалённый), подключаю…");
            }
            else
            {
                var commandLine = SplitCommandLine(parts[2]);
                config.Servers[parts[1]] = new McpServerEntry { Command = commandLine[0], Args = commandLine.Skip(1).ToList() };
                config.Save();
                Ui.Info($"  Добавлен «{parts[1]}», запускаю…");
            }
            foreach (var line in await local.StartAsync(CancellationToken.None))
                Ui.Info("  " + line);
            break;
        case "auth" when parts.Length >= 2:
        {
            var authEntry = McpConfig.Load(local.ProjectDir).Servers.GetValueOrDefault(parts[1]);
            if (authEntry is not { IsRemote: true })
            {
                Ui.Error($"«{parts[1]}» — не удалённый сервер. Вход в браузере нужен только серверам с url (type: remote).");
                break;
            }
            var (ok, error) = await McpOAuthClient.LoginAsync(McpConfig.Slug(parts[1]), authEntry.Url!, null, CancellationToken.None);
            if (ok)
            {
                Ui.Info("  Вход выполнен, перезапускаю сервер…");
                foreach (var line in await local.StartAsync(CancellationToken.None, restart: true))
                    Ui.Info("  " + line);
            }
            else Ui.Error("  " + error);
            break;
        }
        case "logout" when parts.Length >= 2:
        {
            var logoutEntry = McpConfig.Load(local.ProjectDir).Servers.GetValueOrDefault(parts[1]);
            if (logoutEntry?.Url is not { Length: > 0 } url || !McpOAuthClient.Logout(url))
            {
                Ui.Info($"  У «{parts[1]}» нет сохранённого входа в браузере.");
                break;
            }
            Ui.Info($"  Вход «{parts[1]}» забыт. Повторить: /mcp auth {parts[1]}");
            break;
        }
        // MCP_TRUST: проектный mcp.json — чужой код; доверие подтверждается здесь, если агент спросил при старте.
        case "trust":
        {
            if (McpConfig.ProjectFilePath(local.ProjectDir) is not { } trustedPath)
            {
                Ui.Error("  В папке проекта нет mcp.json (или .mcp.json) — доверять нечего.");
                break;
            }
            McpTrust.Trust(local.ProjectDir!, McpTrust.Hash(trustedPath));
            Ui.Info($"  Проектный {Path.GetFileName(trustedPath)} подтверждён, подключаю серверы…");
            foreach (var line in await local.StartAsync(CancellationToken.None, restart: true))
                Ui.Info("  " + line);
            break;
        }
        case "forget":
            Ui.Info(McpTrust.Forget(local.ProjectDir!)
                ? "  Доверие к проектному mcp.json снято."
                : "  Доверенного проектного mcp.json не было.");
            break;
        case "remove" or "rm" when parts.Length >= 2:
            var cfg = McpConfig.Load();
            if (!cfg.Servers.Remove(parts[1]))
            {
                Ui.Error($"Нет сервера «{parts[1]}».");
                break;
            }
            cfg.Save();
            await local.StartAsync(CancellationToken.None);
            Ui.Info($"  «{parts[1]}» удалён.");
            break;
        case "reload":
            foreach (var line in await local.StartAsync(CancellationToken.None, restart: true))
                Ui.Info("  " + line);
            if (local.Servers.Count == 0)
                Ui.Info("  В mcp.json нет серверов.");
            break;
        case "config":
            if (!File.Exists(McpConfig.FilePath))
                new McpConfig().Save();
            try { Process.Start(new ProcessStartInfo(McpConfig.FilePath) { UseShellExecute = true }); }
            catch (Exception) { /* путь напечатан ниже */ }
            Ui.Info($"  {McpConfig.FilePath} — после правки: /mcp reload");
            break;
        default:
            Ui.Error("Используйте: /mcp, /mcp catalog, /mcp add <id>, /mcp add <имя> <url|команда ...>, /mcp auth <имя>, /mcp logout <имя>, /mcp trust, /mcp forget, /mcp remove <имя>, /mcp reload, /mcp config");
            break;
    }
}

// /mcp add <id>: сервер из каталога — спрашиваем ключи, шифруем их и запускаем.
static async Task InstallFromCatalogAsync(LocalTools local, CatalogEntry entry)
{
    // MCP_OPENCODE: удалённый сервер из каталога ставится по URL — Node.js не нужен, вход откроется в браузере.
    if (entry.Url is { Length: > 0 })
    {
        await InstallRemoteFromCatalogAsync(local, entry);
        return;
    }
    if (entry.Command == "npx" && OperatingSystem.IsWindows() && StdioMcpClient.FindNpxCli() is null)
    {
        Ui.Error("Не найден Node.js (npx). Установите: winget install OpenJS.NodeJS.LTS — или попросите агента «установи Node.js», затем повторите.");
        return;
    }
    // CATALOG_UV: Telegram (личный аккаунт) ставится через uvx — без uv нечего и спрашивать ключи.
    if (entry.Command == "uvx" && !StdioMcpClient.IsOnPath("uvx"))
    {
        Ui.Error("Не найден uv (команда uvx). Установите: winget install --id=astral-sh.uv — затем повторите.");
        return;
    }

    Console.WriteLine(Ui.Bold(entry.Title) + " — " + entry.Description);
    var telegramKeys = new Dictionary<string, string>();
    var server = new McpServerEntry
    {
        Command = entry.Command,
        Args = entry.Args.ToList(),
        Env = entry.Env is null ? null : new Dictionary<string, string>(entry.Env),
        CatalogId = entry.Id,
    };
    // TELEGRAM_LOGIN: строку сессии больше не спрашиваем — клиент сам проводит вход по api_id/api_hash.
    var telegram = entry.Id == "telegram";
    foreach (var input in entry.Inputs ?? [])
    {
        if (telegram && input.Name == "TELEGRAM_SESSION_STRING")
            continue;
        Ui.Info("  " + input.Help);
        Console.Write($"  {input.Prompt}: ");
        var value = (input.Secret ? ReadSecret() : Console.ReadLine() ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            if (input.Optional)
                continue;
            Ui.Error("Без этого сервер не заработает — установка отменена.");
            return;
        }
        server.SetSecret(input.Name, value);
        if (input.ArgIfSet is { } arg)
            server.Args!.Add(arg);
        if (telegram)
            telegramKeys[input.Name] = value;
    }

    if (telegram)
    {
        await TelegramConsoleLoginAsync(local, telegramKeys.GetValueOrDefault("TELEGRAM_API_ID") ?? string.Empty,
            telegramKeys.GetValueOrDefault("TELEGRAM_API_HASH") ?? string.Empty);
        return;
    }

    var config = McpConfig.Load();
    config.Servers[entry.Id] = server;
    config.Save();
    Ui.Info($"  Добавлен «{entry.Id}», запускаю (первый запуск скачивает пакет — до минуты)…");
    // Перезапуск именно этого сервера, если он уже был запущен со старыми ключами.
    var restart = local.Servers.Any(s => s.Name == McpConfig.Slug(entry.Id));
    foreach (var line in await local.StartAsync(CancellationToken.None, restart))
        Ui.Info("  " + line);
    if (entry.Note is { } note)
        Ui.Info("  " + Ui.Muted(note));
}

// MCP_OPENCODE: удалённый сервер из каталога — только URL и (если нужен) ключ в заголовок; вход в браузере при запуске.
static async Task InstallRemoteFromCatalogAsync(LocalTools local, CatalogEntry entry)
{
    Console.WriteLine(Ui.Bold(entry.Title) + " — " + entry.Description);
    var server = new McpServerEntry
    {
        Url = entry.Url,
        Headers = entry.Headers is null ? null : new Dictionary<string, string>(entry.Headers, StringComparer.OrdinalIgnoreCase),
        CatalogId = entry.Id,
    };
    foreach (var input in entry.Inputs ?? [])
    {
        Ui.Info("  " + input.Help);
        Console.Write($"  {input.Prompt}: ");
        var value = (input.Secret ? ReadSecret() : Console.ReadLine() ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            if (input.Optional)
                continue;
            Ui.Error("Без этого сервер не заработает — установка отменена.");
            return;
        }
        server.SetSecret(input.Name, value);
    }

    var config = McpConfig.Load();
    config.Servers[entry.Id] = server;
    config.Save();
    Ui.Info($"  Добавлен «{entry.Id}», подключаю…");
    var restart = local.Servers.Any(s => s.Name == McpConfig.Slug(entry.Id));
    foreach (var line in await local.StartAsync(CancellationToken.None, restart))
        Ui.Info("  " + line);
    if (entry.Note is { } note)
        Ui.Info("  " + Ui.Muted(note));
}

// TELEGRAM_LOGIN: вход в аккаунт прямо здесь — QR в консоли (или ссылка для телефона), пароль 2FA, сохранение.
static async Task TelegramConsoleLoginAsync(LocalTools local, string apiId, string apiHash)
{
    TelegramLogin.Attempt attempt;
    var proxy = await TelegramLogin.ResolveProxyAsync(CancellationToken.None);
    Ui.Info("  Подключение к Telegram: " + TelegramLogin.DescribeProxy(proxy) + (proxy is null ? " (если Telegram у вас заблокирован — /proxy socks5://логин:пароль@хост:порт)" : string.Empty));
    try
    {
        attempt = TelegramLogin.Start(apiId, apiHash, showQr: true, proxy);
    }
    catch (InvalidOperationException ex)
    {
        Ui.Error(ex.Message);
        return;
    }

    using (attempt)
    {
        Ui.Info("  Вход в Telegram (первый раз скачивает пакеты — до минуты)…");
        string? shownUrl = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(10);
        while (attempt.State is not (TelegramLogin.State.Done or TelegramLogin.State.Failed) && DateTime.UtcNow < deadline)
        {
            if (attempt.State == TelegramLogin.State.WaitingScan && attempt.Url != shownUrl)
            {
                shownUrl = attempt.Url;
                Ui.Info("  Отсканируйте QR выше в Telegram на телефоне: Настройки → Устройства → Подключить устройство. Это один раз — без него Telegram не пускает ни одну программу в аккаунт.");
            }
            if (attempt.State == TelegramLogin.State.NeedPassword)
            {
                if (attempt.BadPassword)
                    Ui.Error("  Неверный пароль.");
                Console.Write("  Пароль двухэтапной проверки Telegram: ");
                attempt.SubmitPassword(ReadSecret().Trim());
            }
            await attempt.WaitChangeAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
        }

        if (attempt.State != TelegramLogin.State.Done || attempt.Session is null)
        {
            var blocked = attempt.Error?.Contains("ConnectionError", StringComparison.Ordinal) == true
                || attempt.Error?.Contains("Proxy", StringComparison.OrdinalIgnoreCase) == true;
            Ui.Error("  Вход в Telegram не завершён: " + (attempt.Error ?? "время вышло") + ".");
            if (blocked)
                Ui.Info(proxy is null
                    ? "  ПК не достаёт до Telegram (заблокирован). Задайте прокси: /proxy socks5://логин:пароль@хост:порт (или http://…) — или включите VPN в режиме «весь трафик» (TUN), затем /connect telegram."
                    : "  Прокси " + TelegramLogin.DescribeProxy(proxy) + " не пропустил соединение с Telegram. Проверьте его или задайте другой: /proxy <url>.");
            else
                Ui.Info("  Повторите /connect telegram.");
            return;
        }

        Ui.Info($"  Вошли как {attempt.User}. Сохраняю и запускаю Telegram MCP…");
        foreach (var line in await TelegramLogin.SaveAsync(local, attempt.ApiId, attempt.ApiHash, attempt.Session, CancellationToken.None, proxy))
            Ui.Info("  " + line);
    }
}

// /connect: единое место подключения сервисов: меню по разделам, поиск, статусы, отключение.
// За именем сервиса может стоять Google, почта, REST-коннектор или MCP-сервер — пользователю этого знать не нужно.
static IReadOnlyList<ConnectItem> BuildConnectItems(LocalTools local) =>
    ConnectCatalog.Build(local.Google.Connected, local.Mail.Connected, local.Services.IsConnected, McpConfig.Load());

static async Task ConnectCommandAsync(ServerClient server, LocalTools local, string arg)
{
    var items = BuildConnectItems(local);
    var parts = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    var verb = parts.FirstOrDefault()?.ToLowerInvariant();

    if (verb is null)
    {
        await ConnectMenuAsync(server, local);
        return;
    }
    if (verb == "list")
    {
        PrintConnectList(items);
        return;
    }
    if (verb is "remove" or "rm" or "off" or "disconnect")
    {
        if (parts.Length < 2 || ConnectCatalog.Find(items, parts[1]) is not { } target)
        {
            Ui.Error("Укажите сервис: /connect remove <id> (список — /connect list)");
            return;
        }
        await DisconnectItemAsync(server, local, target);
        return;
    }

    var found = ConnectCatalog.Find(items, arg);
    if (found is null)
    {
        var hits = ConnectCatalog.Search(items, arg).ToList();
        if (hits.Count == 0)
        {
            Ui.Error($"Ничего не найдено по «{arg}». Весь список: /connect list, меню: /connect");
            return;
        }
        found = hits.Count == 1
            ? hits[0]
            : await PickConnectItemAsync("Найдено", $"По запросу «{arg}». • — уже подключено.", hits);
        if (found is null)
            return;
    }
    await ConnectItemAsync(server, local, found);
}

static string ConnectLabel(ConnectItem item)
{
    var description = item.Description.Length > 70 ? item.Description[..69] + "…" : item.Description;
    return $"{(item.Connected ? "●" : "○")} {item.Title}{(item.Vpn ? " · нужен VPN" : string.Empty)} — {description}";
}

static void PrintConnectList(IReadOnlyList<ConnectItem> items)
{
    Console.WriteLine(Ui.Bold("Подключения") + Ui.Muted(" · подключить: /connect <название или id> · отключить: /connect remove <id>"));
    foreach (var category in ConnectCatalog.Categories(items))
    {
        Console.WriteLine();
        Console.WriteLine("  " + Ui.Bold(Ui.Accent(category)));
        foreach (var item in items.Where(i => i.Category == category))
            Console.WriteLine($"  {(item.Connected ? Ui.Green_("●") : Ui.Muted("○"))} {Ui.Bold(item.Id),-18} {item.Title}" + (item.Vpn ? Ui.Muted(" · VPN") : string.Empty));
    }
    Console.WriteLine();
    Ui.Info("  " + Ui.Muted("● подключено. Сервисы из раздела «РФ» работают без Node.js; ключи хранятся зашифрованными только на этом ПК."));
}

// Список по 9 штук: меню не прокручивается, и цифры 1–9 выбирают пункт напрямую.
static async Task<ConnectItem?> PickConnectItemAsync(string title, string body, IReadOnlyList<ConnectItem> list)
{
    const int pageSize = 9;
    const string next = "Ещё…";
    const string previous = "← Назад по списку";
    var offset = 0;
    while (true)
    {
        var slice = list.Skip(offset).Take(pageSize).ToList();
        var options = slice.Select(ConnectLabel).ToList();
        if (offset + pageSize < list.Count)
            options.Add(next);
        if (offset > 0)
            options.Add(previous);
        var header = list.Count > pageSize ? $"{body} Показано {offset + 1}–{offset + slice.Count} из {list.Count}." : body;
        var picked = await Ui.ChooseAsync(title, header, options.ToArray(), CancellationToken.None);
        if (picked < 0)
            return null;
        if (picked < slice.Count)
            return slice[picked];
        offset = options[picked] == next ? offset + pageSize : Math.Max(0, offset - pageSize);
    }
}

static async Task ConnectMenuAsync(ServerClient server, LocalTools local)
{
    while (true)
    {
        var items = BuildConnectItems(local);
        var connected = items.Where(i => i.Connected && (i.Kind != ConnectKind.Service || ServiceConnector.NeedsLogin(ServiceCatalog.Find(i.Id)!))).ToList();
        var categories = ConnectCatalog.Categories(items).ToList();

        var options = new List<string> { "Найти по названию или теме…" };
        var actions = new List<Func<Task<bool>>> { () => ConnectSearchAsync(server, local, items) };
        options.Add("Популярные плагины · Google, GitHub, Telegram, Figma…");
        actions.Add(async () =>
        {
            string[] ids = ["google", "github", "telegram", "figma-desktop", "mail", "yandex_disk", "vk", "notion-oauth", "linear"];
            var popular = ids.Select(id => ConnectCatalog.Find(items, id)).OfType<ConnectItem>().ToList();
            if (await PickConnectItemAsync("Популярные плагины", "Google объединяет Gmail, Диск и Календарь. Для Figma включите локальный MCP в Figma Desktop.", popular) is { } choice)
                await ConnectItemAsync(server, local, choice);
            return true;
        });
        if (connected.Count > 0)
        {
            options.Add($"Подключено ({connected.Count}) — управление");
            actions.Add(async () =>
            {
                if (await PickConnectItemAsync("Подключено", "Выберите сервис, чтобы переподключить или отключить.", connected) is { } chosen)
                    await ConnectItemAsync(server, local, chosen);
                return true;
            });
        }
        foreach (var category in categories)
        {
            var inCategory = items.Where(i => i.Category == category).ToList();
            var on = inCategory.Count(i => i.Connected && (i.Kind != ConnectKind.Service || ServiceConnector.NeedsLogin(ServiceCatalog.Find(i.Id)!)));
            options.Add($"{category} — {inCategory.Count}" + (on > 0 ? $" (подключено {on})" : string.Empty));
            actions.Add(async () =>
            {
                if (await PickConnectItemAsync(category, "● — уже подключено. Выберите сервис.", inCategory) is { } chosen)
                    await ConnectItemAsync(server, local, chosen);
                return true;
            });
        }
        options.Add("Готово");
        var picked = await Ui.ChooseAsync("Подключения", "Выберите раздел или ищите по названию. Google, почта, сервисы РФ, мессенджеры и MCP — в одном месте.", options.ToArray(), CancellationToken.None);
        if (picked < 0 || picked >= actions.Count)
            return;
        await actions[picked]();
    }
}

static async Task<bool> ConnectSearchAsync(ServerClient server, LocalTools local, IReadOnlyList<ConnectItem> items)
{
    Console.Write("  Что нужно подключить? (название или тема, например «почта», «figma», «задачи»): ");
    var query = (Console.ReadLine() ?? string.Empty).Trim();
    if (query.Length == 0)
        return true;
    var hits = ConnectCatalog.Search(items, query).ToList();
    if (hits.Count == 0)
    {
        Ui.Error($"Ничего не найдено по «{query}».");
        return true;
    }
    if (await PickConnectItemAsync("Найдено", $"По запросу «{query}». ● — уже подключено.", hits) is { } chosen)
        await ConnectItemAsync(server, local, chosen);
    return true;
}

// Подключение одного сервиса. Уже подключённый — предлагаем переподключить или отключить.
static async Task ConnectItemAsync(ServerClient server, LocalTools local, ConnectItem item)
{
    var needsLogin = item.Kind != ConnectKind.Service || ServiceConnector.NeedsLogin(ServiceCatalog.Find(item.Id)!);
    if (!needsLogin)
    {
        Ui.Info($"  {item.Title} работает без ключей — просто попросите агента.");
        return;
    }
    if (item.Connected)
    {
        var action = await Ui.ChooseAsync(item.Title, "Уже подключено.", ["Переподключить (новые ключи)", "Отключить", "Отмена"], CancellationToken.None);
        if (action == 1)
            await DisconnectItemAsync(server, local, item);
        if (action != 0)
            return;
    }

    switch (item.Kind)
    {
        case ConnectKind.Google:
            await GoogleCommandAsync(server, local, "login");
            break;
        case ConnectKind.Mail:
            await MailCommandAsync(local, "login");
            break;
        case ConnectKind.Service:
            await ConnectServiceAsync(local, ServiceCatalog.Find(item.Id)!);
            break;
        case ConnectKind.Mcp:
            if (McpCatalog.Find(item.Id) is { } entry)
                await InstallFromCatalogAsync(local, entry);
            break;
    }
}

// REST-сервис без Node.js: спрашиваем ключи, проверяем безобидным запросом и сохраняем зашифрованно.
static async Task ConnectServiceAsync(LocalTools local, ServiceDef def)
{
    Console.WriteLine(Ui.Bold(def.Title) + " — " + def.Description);
    if (def.Note is { } note)
        Ui.Info("  " + note);
    var values = new Dictionary<string, string>();
    foreach (var input in def.Inputs ?? [])
    {
        Ui.Info("  " + input.Help);
        while (true)
        {
            Console.Write($"  {input.Prompt}: ");
            var value = (input.Secret ? ReadSecret() : Console.ReadLine() ?? string.Empty).Trim();
            if (value.Length == 0)
            {
                if (input.Optional)
                    break;
                Ui.Error("Без этого подключить нельзя — отменено.");
                return;
            }
            if (input.Pattern is { } pattern && !System.Text.RegularExpressions.Regex.IsMatch(value, pattern))
            {
                Ui.Error("Непохоже на нужное значение — проверьте и введите ещё раз (пустой ввод — отмена).");
                continue;
            }
            values[input.Name] = value;
            break;
        }
    }

    local.Services.SaveCredentials(def, values);
    Ui.Info("  Проверяю…");
    var (ok, message) = await local.Services.CheckAsync(def, CancellationToken.None);
    if (ok)
    {
        Ui.Info("  " + Ui.Green_($"{def.Title} подключён") + Ui.Muted($" · {message}. Просто попросите агента."));
        return;
    }
    local.Services.Remove(def.Id);
    Ui.Error($"{def.Title}: ключ не принят — {message}");
    Ui.Info("  Ключи не сохранены. Попробуйте ещё раз: /connect " + def.Id);
}

static async Task DisconnectItemAsync(ServerClient server, LocalTools local, ConnectItem item)
{
    switch (item.Kind)
    {
        case ConnectKind.Google:
            await GoogleCommandAsync(server, local, "logout");
            break;
        case ConnectKind.Mail:
            MailLogoutQuiet(local);
            break;
        case ConnectKind.Service:
            Ui.Info(local.Services.Remove(item.Id) ? $"  {item.Title} отключён, ключи удалены с этого ПК." : $"  {item.Title} и так не подключён.");
            break;
        case ConnectKind.Mcp:
            var cfg = McpConfig.Load();
            var keys = cfg.Servers.Where(s => s.Key == item.Id || s.Value.CatalogId == item.Id).Select(s => s.Key).ToList();
            if (keys.Count == 0)
            {
                Ui.Info($"  {item.Title} и так не подключён.");
                break;
            }
            foreach (var key in keys)
                cfg.Servers.Remove(key);
            cfg.Save();
            await local.StartAsync(CancellationToken.None);
            Ui.Info($"  {item.Title} отключён.");
            break;
    }
}

static void MailLogoutQuiet(LocalTools local)
{
    local.Mail.Logout();
    Ui.Info("  Почта отключена. Пароль приложения удалён с этого ПК.");
}

// /skill: скиллы агента (SKILL.md). Хранятся на сервере — те же, что на сайте («+» → «Скиллы»).
static async Task SkillCommandAsync(ServerClient server, string root, string arg)
{
    var parts = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    var command = parts.FirstOrDefault()?.ToLowerInvariant();
    var rest = parts.Length > 1 ? parts[1].Trim().Trim('"', '\'') : string.Empty;
    try
    {
        // «/skill <путь>» без слова add — тоже добавление (удобно перетащить файл в окно).
        if (command is not (null or "list" or "add" or "remove" or "rm" or "delete" or "on" or "off" or "show"))
        {
            rest = arg.Trim().Trim('"', '\'');
            command = "add";
        }

        switch (command)
        {
            case null or "list":
            {
                var skills = await server.GetSkillsAsync(CancellationToken.None);
                Console.WriteLine(Ui.Bold("Скиллы агента") + Ui.Muted(" · общие с сайтом"));
                if (skills.Count == 0)
                    Ui.Info("  Пока нет. Добавить: /skill add <путь к SKILL.md или папке со скиллом> (можно перетащить файл в окно)");
                foreach (var s in skills)
                {
                    var description = s.Description.Length > 90 ? s.Description[..90] + "…" : s.Description;
                    Console.WriteLine($"  {(s.Enabled ? Ui.Green_("●") : Ui.Muted("○"))} {Ui.Bold(s.Name)} " + Ui.Muted("— " + description));
                }
                if (skills.Count > 0)
                    Ui.Info("  " + Ui.Muted("Агент сам берёт нужный скилл по описанию. /skill off <имя> — выключить, /skill remove <имя> — удалить"));
                break;
            }
            case "add":
            {
                if (rest.Length == 0)
                {
                    Ui.Error("Укажите файл: /skill add C:\\skills\\review\\SKILL.md (или папку, где лежит SKILL.md)");
                    break;
                }
                var path = Path.IsPathRooted(rest) ? rest : Path.Combine(root, rest);
                // Папка скилла в формате Claude: внутри SKILL.md.
                if (Directory.Exists(path))
                {
                    var inner = Path.Combine(path, "SKILL.md");
                    if (!File.Exists(inner))
                    {
                        Ui.Error($"В папке нет SKILL.md: {path}");
                        break;
                    }
                    path = inner;
                }
                if (!File.Exists(path))
                {
                    Ui.Error($"Файл не найден: {path}");
                    break;
                }
                if (new FileInfo(path).Length > 256 * 1024)
                {
                    Ui.Error("Файл скилла больше 256 КБ.");
                    break;
                }
                // Для SKILL.md без имени во frontmatter подсказываем серверу имя папки скилла.
                var uploadName = Path.GetFileName(path).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase)
                    ? (Path.GetFileName(Path.GetDirectoryName(path)) ?? "skill") + ".md"
                    : Path.GetFileName(path);
                var (skill, error) = await server.UploadSkillAsync(uploadName, await File.ReadAllBytesAsync(path), CancellationToken.None);
                if (skill is null)
                {
                    Ui.Error("Скилл не добавлен: " + error);
                    break;
                }
                Ui.Info("  " + Ui.Green_($"Скилл «{skill.Name}» добавлен") + Ui.Muted($" — {skill.Description}"));
                Ui.Info("  " + Ui.Muted("Агент применит его, когда задача подойдёт под описание. Доступен и на сайте."));
                break;
            }
            case "remove" or "rm" or "delete" or "on" or "off":
            {
                var skills = await server.GetSkillsAsync(CancellationToken.None);
                var skill = skills.FirstOrDefault(s => s.Name.Equals(rest, StringComparison.OrdinalIgnoreCase));
                if (skill is null)
                {
                    Ui.Error($"Нет скилла «{rest}». Список: /skill");
                    break;
                }
                if (command is "on" or "off")
                {
                    await server.SetSkillEnabledAsync(skill.Id, command == "on", CancellationToken.None);
                    Ui.Info($"  «{skill.Name}» {(command == "on" ? "включён" : "выключен — агент его не увидит")}.");
                }
                else
                {
                    await server.DeleteSkillAsync(skill.Id, CancellationToken.None);
                    Ui.Info($"  Скилл «{skill.Name}» удалён.");
                }
                break;
            }
        }
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or AuthRejectedException or IOException)
    {
        Ui.Error("Скиллы недоступны: " + ex.Message + " (нужен обновлённый сервер)");
    }
}

// /rewind [N]: откат файлов проекта к состоянию до последних ходов агента.
static async Task RewindCommandAsync(AgentSession session, ToolRunner tools, string arg)
{
    var turns = tools.Checkpoints.Turns;
    if (turns.Count == 0)
    {
        Ui.Info("  Откатывать нечего: в этой сессии агент не менял файлы проекта.");
        return;
    }

    int count;
    if (int.TryParse(arg, out var n) && n >= 1)
    {
        count = Math.Min(n, turns.Count);
    }
    else
    {
        // Список с новых: выбор k откатывает k последних ходов.
        var recent = turns.Reverse().Take(9).ToList();
        var options = recent.Select((t, i) =>
            $"до хода «{t.Prompt}» ({t.At:HH:mm}, файлов: {t.Originals.Count}){(i > 0 ? $" — отменит {i + 1} хода" : string.Empty)}").ToArray();
        var picked = await Ui.ChooseAsync("Откат изменений",
            "К какому моменту вернуть файлы проекта? Откатываются правки агента; изменения от команд (npm install, сборка, git) не откатываются.",
            options, CancellationToken.None);
        if (picked < 0)
        {
            Ui.Info("  Отменено.");
            return;
        }
        count = picked + 1;
    }

    var undone = turns.Reverse().Take(count).Select(t => t.Prompt).ToList();
    var (restored, deleted, failed, untracked) = tools.Checkpoints.Rewind(count);
    Ui.Info("  " + Ui.Green_($"Откачено ходов: {count}") + $" · восстановлено файлов: {restored}, удалено созданных: {deleted}");
    if (failed.Count > 0)
        Ui.Error("Не удалось вернуть (заняты другой программой?): " + string.Join(", ", failed.Select(Path.GetFileName)));
    if (untracked.Count > 0)
        Ui.Info("  " + Ui.Muted("Слишком большие для снимка и не откачены: " + string.Join(", ", untracked.Select(Path.GetFileName))));
    // Агент помнит свои правки — предупреждаем его в следующем сообщении, иначе он будет считать их на месте.
    session.PendingNote = "[Пользователь откатил (/rewind) все твои правки файлов из ходов: "
                          + string.Join("; ", undone.Select(p => $"«{p}»")) + ". Файлы снова в состоянии до них — перечитай их, прежде чем снова править.]";
}

// /permissions: постоянные разрешения команд для текущего проекта.
static void PermissionsCommand(ConsoleApprover approver, string root, string arg)
{
    var parts = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    switch (parts.FirstOrDefault()?.ToLowerInvariant())
    {
        case null or "list":
            var rules = approver.Permissions.RulesFor(root);
            Console.WriteLine(Ui.Bold("Разрешённые без вопроса команды") + Ui.Muted(" · " + root));
            if (rules.Count == 0)
                Ui.Info("  Пока нет. При подтверждении команды выберите «Да, и всегда разрешать…» или: /permissions add npm test");
            for (var i = 0; i < rules.Count; i++)
                Console.WriteLine($"  {i + 1}. {rules[i]}…");
            Ui.Info("  " + Ui.Muted("Работают только для одиночных команд без ; | && > — цепочки всё равно спрашиваются. /permissions remove N, /permissions clear"));
            break;
        case "add" when parts.Length == 2:
            if (PermissionStore.SuggestRule(parts[1]) is null)
            {
                Ui.Error("Такое правило нельзя: нужна одиночная команда из двух+ слов («npm test») без цепочек и спецсимволов; интерпретаторы (python, node, pwsh…) и запрещённое политикой — нельзя.");
                break;
            }
            approver.Permissions.Add(root, parts[1].Trim());
            Ui.Info($"  Добавлено: «{parts[1].Trim()}…»");
            break;
        case "remove" or "rm" when parts.Length == 2 && int.TryParse(parts[1], out var index):
            Ui.Info(approver.Permissions.Remove(root, index - 1) ? "  Удалено." : "  Нет правила с таким номером.");
            break;
        case "clear":
            approver.Permissions.Clear(root);
            Ui.Info("  Все правила этого проекта удалены.");
            break;
        default:
            Ui.Error("Используйте: /permissions, /permissions add <команда>, /permissions remove N, /permissions clear");
            break;
    }
}

// /compact: сжать длинный чат — агент пишет пересказ, работа продолжается в новом чате с этим пересказом.
// Дешевле и точнее, чем тащить сотни сообщений истории в каждый запрос.
static async Task<Guid?> CompactCommandAsync(AgentSession session, string focus)
{
    Ui.Info("  Сжимаю чат: агент составит пересказ, дальше работа продолжится в новом чате с этим пересказом.");
    var wasPlan = session.PlanMode;
    session.PlanMode = false;
    using var cts = new CancellationTokenSource();
    ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; cts.Cancel(); };
    Console.CancelKeyPress += onCancel;
    try
    {
        var error = await session.AskAsync(
            "Составь сжатый пересказ ВСЕГО этого чата, чтобы продолжить работу в новом чате без потерь: цель, принятые решения, " +
            "изменённые файлы, команды сборки и запуска, текущее состояние, открытые проблемы и следующие шаги. " +
            "Ничего не делай и инструменты не вызывай — только пересказ, без вступлений."
            + (focus.Length > 0 ? " Особое внимание: " + focus : string.Empty),
            cts.Token);
        if (error is not null || session.LastAnswer.Trim().Length < 40)
        {
            Ui.Error("Не получилось составить пересказ — остаёмся в этом чате." + (error is null ? string.Empty : " " + error));
            session.PlanMode = wasPlan;
            return null;
        }
        session.PendingNote = "[Продолжение прошлого чата. Сжатый пересказ всего, что было сделано и решено:]\n"
                              + session.LastAnswer.Trim() + "\n[Конец пересказа.]";
        Ui.Info("  " + Ui.Green_("Чат сжат.") + " Пересказ уйдёт агенту вместе с вашим следующим сообщением. Старый чат остался в /chats.");
        return Guid.NewGuid();
    }
    finally
    {
        Console.CancelKeyPress -= onCancel;
    }
}

// /mail: Яндекс Почта / Mail.ru по IMAP и SMTP с паролем приложения.
static async Task MailCommandAsync(LocalTools local, string arg)
{
    var parts = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    switch (parts.FirstOrDefault()?.ToLowerInvariant())
    {
        case null or "status":
            Ui.Info(local.Mail.Connected
                ? $"  Почта подключена: {local.Mail.Email} ({local.Mail.ProviderTitle}). Агент ищет и читает письма, скачивает вложения; отправка — с вашего подтверждения. /mail logout — отключить."
                : "  Почта не подключена. /mail login — Яндекс Почта или Mail.ru (нужен пароль приложения).");
            break;
        case "login":
            Console.Write("  Адрес почты: ");
            var email = (Console.ReadLine() ?? string.Empty).Trim();
            if (!email.Contains('@'))
            {
                Ui.Error("Нужен адрес вида name@yandex.ru или name@mail.ru.");
                break;
            }
            var provider = (parts.Length > 1 ? MailProvider.Find(parts[1]) : null) ?? MailProvider.ForAddress(email);
            if (provider is null)
            {
                Console.Write("  Почта на своём домене — чей сервис? [y] Яндекс 360 / [m] Mail.ru для бизнеса / [t] Timeweb / [b] Beget / [r] Рег.ру: ");
                provider = (Console.ReadLine() ?? string.Empty).Trim().ToLowerInvariant() switch
                {
                    "y" or "н" or "yandex" => MailProvider.Find("yandex"),
                    "m" or "ь" or "mail" => MailProvider.Find("mailru"),
                    "t" or "timeweb" => MailProvider.Find("timeweb"),
                    "b" or "beget" => MailProvider.Find("beget"),
                    "r" or "regru" => MailProvider.Find("regru"),
                    _ => null,
                };
                if (provider is null)
                {
                    Ui.Error("Поддерживаются Яндекс, Mail.ru, Рамблер, Timeweb, Beget и Рег.ру. Для Gmail — /google login.");
                    break;
                }
            }
            Ui.Info($"  {provider.Title}: нужен пароль приложения, не обычный пароль. {provider.PasswordHelp}");
            Console.Write("  Пароль приложения (символы не отображаются): ");
            // Яндекс показывает пароль группами через пробел — пробелы убираем.
            var password = ReadSecret().Replace(" ", string.Empty);
            if (password.Length == 0)
            {
                Ui.Error("Пароль не введён.");
                break;
            }
            Ui.Info("  Проверяю вход…");
            var (ok, message) = await local.Mail.LoginAsync(provider, email, password, CancellationToken.None);
            if (ok)
                Ui.Info("  " + Ui.Green_(message) + Ui.Muted(" · попробуйте: «что нового в почте?»"));
            else
                Ui.Error(message);
            break;
        case "logout":
            local.Mail.Logout();
            Ui.Info("  Почта отключена. Пароль приложения удалён с этого ПК; в настройках почты его можно отозвать.");
            break;
        default:
            Ui.Error("Используйте: /mail, /mail login или /mail logout");
            break;
    }
}

static List<string> SplitCommandLine(string line)
{
    var result = new List<string>();
    var current = new StringBuilder();
    var quoted = false;
    foreach (var c in line)
    {
        if (c == '"') { quoted = !quoted; continue; }
        if (c == ' ' && !quoted)
        {
            if (current.Length > 0) { result.Add(current.ToString()); current.Clear(); }
            continue;
        }
        current.Append(c);
    }
    if (current.Length > 0)
        result.Add(current.ToString());
    return result;
}

static string ResolveFolder(string root, string arg, List<string> listed)
{
    if (arg.Length == 0)
        return root;
    if (int.TryParse(arg, out var n) && n >= 1 && n <= listed.Count)
        return listed[n - 1];
    if (arg == "~")
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    return Path.GetFullPath(Path.Combine(root, arg));
}

static void ListFolder(string dir, List<string> listed)
{
    if (!Directory.Exists(dir))
    {
        Console.Error.WriteLine($"Папка не найдена: {dir}");
        return;
    }

    listed.Clear();
    Console.WriteLine(dir);
    try
    {
        var parent = Directory.GetParent(dir);
        if (parent is not null)
        {
            listed.Add(parent.FullName);
            Console.WriteLine($"  {listed.Count,3}. ..");
        }
        foreach (var d in Directory.EnumerateDirectories(dir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(d);
            if (name.StartsWith('.') || name is "node_modules" or "bin" or "obj")
                continue;
            listed.Add(d);
            Console.WriteLine($"  {listed.Count,3}. {name}/");
        }
        foreach (var f in Directory.EnumerateFiles(dir).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            Console.WriteLine($"       {Path.GetFileName(f)}");
    }
    catch (UnauthorizedAccessException)
    {
        Console.Error.WriteLine("Нет доступа к папке.");
    }
}

// Один чат на папку: тот же id при каждом запуске, поэтому история диалога продолжается.
static Guid ChatIdFor(string root)
{
    var normalized = OperatingSystem.IsWindows() ? root.ToLowerInvariant() : root;
    return new Guid(MD5.HashData(Encoding.UTF8.GetBytes("conexy-desktop:" + normalized)));
}

static string ReadSecret()
{
    var sb = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter)
        {
            Console.WriteLine();
            return sb.ToString();
        }

        if (key.Key == ConsoleKey.Backspace)
        {
            if (sb.Length > 0) sb.Length--;
        }
        else if (!char.IsControl(key.KeyChar))
        {
            sb.Append(key.KeyChar);
        }
    }
}
