using ConexyAI.Desktop.Mcp;

namespace ConexyAI.Desktop;

// MCP_OPENCODE: добавлено 2026-12-05 — управление MCP одной командой, как `opencode mcp add/list/auth/logout`:
//   conexy mcp add context7 --url https://mcp.context7.com/mcp
//   conexy mcp add everything --env LOG_LEVEL=info -- npx -y @modelcontextprotocol/server-everything
// По умолчанию запись идёт в глобальный mcp.json; --project — в mcp.json текущей папки (как project config).

internal static class McpCli
{
    private const string Usage = """
        Использование:
          conexy mcp add <имя> --url <url> [--header K=V]... [--project]   удалённый сервер (Streamable HTTP, вход в браузере)
          conexy mcp add <имя> [--env K=V]... [--project] -- <команда> [аргументы...]   локальный сервер (stdio)
          conexy mcp list                     серверы из глобального и проектного mcp.json
          conexy mcp remove <имя>             убрать сервер
          conexy mcp auth <имя>               войти в удалённый сервер через браузер
          conexy mcp logout <имя>             забыть сохранённый вход
          conexy mcp trust|forget             доверить проектный mcp.json или снять доверие
        """;

    internal static async Task<int> RunAsync(string[] rest, string? dirOption)
    {
        // --dir может стоять и после подкоманды (conexy mcp add x --url y --dir папка) — забираем его здесь.
        var tokens = new List<string>();
        for (var i = 0; i < rest.Length; i++)
        {
            // После -- идёт команда сервера: её аргументы (в т.ч. свой --dir) не трогаем.
            if (rest[i] == "--")
            {
                tokens.AddRange(rest[i..]);
                break;
            }
            if (rest[i] == "--dir" && i + 1 < rest.Length)
            {
                dirOption = rest[++i];
                continue;
            }
            tokens.Add(rest[i]);
        }
        var dir = dirOption ?? Directory.GetCurrentDirectory();
        var sub = tokens.FirstOrDefault()?.ToLowerInvariant();
        var args = tokens.Skip(1).ToArray();
        switch (sub)
        {
            case "add":
                return Add(args, dir);
            case null or "list":
                return List(dir);
            case "remove" or "rm":
                return Remove(args, dir);
            case "auth":
                return await AuthAsync(args, dir);
            case "logout":
                return Logout(args, dir);
            case "trust":
                return Trust(dir);
            case "forget":
                return ForgetTrust(dir);
            default:
                Console.Error.WriteLine(Usage);
                return 1;
        }
    }

    private static int Add(string[] args, string dir)
    {
        string? name = null, url = null;
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var command = new List<string>();
        var project = false;
        var afterSeparator = false;

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (afterSeparator)
            {
                command.Add(token);
                continue;
            }
            switch (token)
            {
                case "--":
                    afterSeparator = true;
                    break;
                case "--url" when i + 1 < args.Length:
                    url = args[++i];
                    break;
                case "--header" when i + 1 < args.Length:
                    if (!KeyValue(args[++i], headers)) return 1;
                    break;
                case "--env" when i + 1 < args.Length:
                    if (!KeyValue(args[++i], env)) return 1;
                    break;
                case "--project":
                    project = true;
                    break;
                case "--global":
                    project = false;
                    break;
                default:
                    if (token.StartsWith('-'))
                    {
                        Console.Error.WriteLine($"Неизвестная опция: {token}\n{Usage}");
                        return 1;
                    }
                    if (name is not null)
                    {
                        Console.Error.WriteLine($"Лишний аргумент: {token} (команду локального сервера передавайте после --)\n{Usage}");
                        return 1;
                    }
                    name = token;
                    break;
            }
        }

        if (name is null || name.Trim().Length == 0)
        {
            Console.Error.WriteLine("Нужно имя сервера.\n" + Usage);
            return 1;
        }
        if (url is null && command.Count == 0)
        {
            Console.Error.WriteLine("Нужен --url <url> (удалённый сервер) или команда после -- (локальный сервер).\n" + Usage);
            return 1;
        }
        if (url is not null && command.Count > 0)
        {
            Console.Error.WriteLine("Выберите одно: --url или команда после --.\n" + Usage);
            return 1;
        }

        var entry = new McpServerEntry();
        if (url is not null)
        {
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                Console.Error.WriteLine("URL должен быть абсолютным (https://…).");
                return 1;
            }
            entry.Url = uri.ToString();
            entry.Headers = headers.Count > 0 ? headers : null;
        }
        else
        {
            entry.Command = command[0];
            entry.Args = command.Skip(1).ToList();
            entry.Env = env.Count > 0 ? env : null;
        }

        // Пишем в ОДИН файл (не в объединённый конфиг): --project — в mcp.json папки, иначе в глобальный.
        var path = project ? Path.Combine(dir, "mcp.json") : McpConfig.FilePath;
        var config = McpConfig.LoadFile(path);
        var existed = config.Servers.ContainsKey(name);
        config.Servers[name] = entry;
        config.SaveTo(path);

        Console.WriteLine($"{(existed ? "Обновлён" : "Добавлен")} «{name}» ({(entry.IsRemote ? "удалённый" : "локальный")}) → {path}");
        if (entry.IsRemote)
            Console.WriteLine("Вход в браузере откроется при запуске чата, либо сейчас: conexy mcp auth " + name);
        else
            Console.WriteLine("Сервер запустится при открытии чата (conexy) или в фоне: conexy daemon.");
        return 0;
    }

    private static bool KeyValue(string arg, Dictionary<string, string> target)
    {
        var sep = arg.IndexOf('=');
        if (sep <= 0)
        {
            Console.Error.WriteLine($"Ожидается K=V, получено: {arg}");
            return false;
        }
        target[arg[..sep]] = arg[(sep + 1)..];
        return true;
    }

    private static int List(string dir)
    {
        var config = McpConfig.Load(dir);
        if (config.Servers.Count == 0)
        {
            Console.WriteLine("MCP-серверов нет. Добавить: conexy mcp add <имя> --url <url>");
            return 0;
        }
        foreach (var (name, entry) in config.Servers)
        {
            var kind = entry.IsRemote
                ? "remote " + entry.Url
                : "local  " + entry.Command + (entry.Args is { Count: > 0 } ? " " + string.Join(' ', entry.Args) : string.Empty);
            var state = entry.Disabled ? "выключен" : entry.IsRemote && McpOAuthClient.HasAuthorization(entry.Url!) ? "вход выполнен" : "готов к запуску";
            Console.WriteLine($"  {name,-20} {kind}  [{state}]");
        }
        Console.WriteLine("Конфиг: " + McpConfig.FilePath +
                          (McpConfig.ProjectFilePath(dir) is { } p ? " + проектный " + p : string.Empty));
        return 0;
    }

    private static int Remove(string[] args, string dir)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Использование: conexy mcp remove <имя>");
            return 1;
        }
        var name = args[0];
        var removed = false;
        foreach (var path in new[] { McpConfig.FilePath, Path.Combine(dir, "mcp.json"), Path.Combine(dir, ".mcp.json") })
        {
            if (!File.Exists(path)) continue;
            var config = McpConfig.LoadFile(path);
            if (!config.Servers.Remove(name)) continue;
            config.SaveTo(path);
            removed = true;
        }
        Console.WriteLine(removed ? $"«{name}» удалён." : $"Нет сервера «{name}».");
        return removed ? 0 : 1;
    }

    private static async Task<int> AuthAsync(string[] args, string dir)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Использование: conexy mcp auth <имя>");
            return 1;
        }
        var entry = FindEntry(dir, args[0]);
        if (entry is not { IsRemote: true })
        {
            Console.Error.WriteLine($"«{args[0]}» — не удалённый сервер: вход в браузере нужен только серверам с url.");
            return 1;
        }
        var (ok, error) = await McpOAuthClient.LoginAsync(McpConfig.Slug(args[0]), entry.Url!, null, CancellationToken.None);
        Console.WriteLine(ok ? "Вход выполнен. Сервер подключится при запуске чата." : "Вход не выполнен: " + error);
        return ok ? 0 : 1;
    }

    /// <summary>Поиск по имени, затем по слагу: подсказка при 401 печатает слаг (имя инструмента).</summary>
    private static McpServerEntry? FindEntry(string dir, string name)
    {
        var servers = McpConfig.Load(dir).Servers;
        return servers.GetValueOrDefault(name)
               ?? servers.FirstOrDefault(p => McpConfig.Slug(p.Key) == McpConfig.Slug(name)).Value;
    }

    private static int Logout(string[] args, string dir)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Использование: conexy mcp logout <имя>");
            return 1;
        }
        var entry = FindEntry(dir, args[0]);
        if (entry?.Url is not { Length: > 0 } url || !McpOAuthClient.Logout(url))
        {
            Console.WriteLine($"У «{args[0]}» нет сохранённого входа.");
            return 1;
        }
        Console.WriteLine($"Вход «{args[0]}» забыт. Повторить: conexy mcp auth {args[0]}");
        return 0;
    }

    // MCP_TRUST: явное доверие проектному mcp.json — для headless/CI, где спросить некого.
    private static int Trust(string dir)
    {
        if (McpConfig.ProjectFilePath(dir) is not { } path)
        {
            Console.Error.WriteLine("В этой папке нет проектного mcp.json (или .mcp.json) — доверять нечего.");
            return 1;
        }
        McpTrust.Trust(dir, McpTrust.Hash(path));
        Console.WriteLine($"Проектный {Path.GetFileName(path)} подтверждён: {path}");
        Console.WriteLine("Серверы проекта подключатся при следующем запуске чата.");
        return 0;
    }

    private static int ForgetTrust(string dir)
    {
        Console.WriteLine(McpTrust.Forget(dir)
            ? "Доверие к проектному mcp.json снято — его серверы больше не подключаются."
            : "Доверенного проектного mcp.json не было.");
        return 0;
    }
}
