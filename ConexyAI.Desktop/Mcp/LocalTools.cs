using ConexyAI.Desktop.Tools;

namespace ConexyAI.Desktop.Mcp;

/// <summary>
/// Все инструменты, которые десктоп предлагает агенту сверх файлов и терминала: встроенные Google, почта и сервисы
/// РФ, а также локальные MCP-серверы из mcp.json. Живёт весь сеанс (процессы MCP не перезапускаются на каждый ход).
/// </summary>
public sealed class LocalTools : IAsyncDisposable
{
    private const int MaxOutputChars = 60_000;

    private readonly Dictionary<string, IMcpServerClient> _servers = new(StringComparer.Ordinal);
    private readonly ICommandApprover _approver;

    /// <summary>
    /// MCP_OPENCODE: корень проекта — из него берётся проектный mcp.json (записи перекрывают глобальные).
    /// Демон работает с несколькими проектами и использует только глобальный конфиг.
    /// </summary>
    public string? ProjectDir { get; set; }

    public LocalTools(ICommandApprover approver)
    {
        _approver = approver;
        Google = new GoogleConnector(approver);
        Mail = new MailConnector(approver);
        Services = new ServiceConnector(approver);
    }

    // The visual window and background agent can run in separate processes.
    private static (DateTime, DateTime, DateTime, DateTime) ConnectionVersions() => (
        File.GetLastWriteTimeUtc(Path.Combine(ProjectStore.ConfigDir, "google.json")),
        File.GetLastWriteTimeUtc(Path.Combine(ProjectStore.ConfigDir, "mail.json")),
        File.GetLastWriteTimeUtc(ServicesState.DefaultPath),
        File.GetLastWriteTimeUtc(McpConfig.FilePath));

    private (DateTime, DateTime, DateTime, DateTime) versions = ConnectionVersions();
    internal bool ConnectionsChanged => versions != ConnectionVersions();

    internal async Task RefreshConnectionsAsync(CancellationToken ct)
    {
        var next = ConnectionVersions();
        if (next.Item1 != versions.Item1) Google = new GoogleConnector(_approver);
        if (next.Item2 != versions.Item2) Mail = new MailConnector(_approver);
        if (next.Item3 != versions.Item3) Services = new ServiceConnector(_approver);
        if (next.Item4 == versions.Item4)
        {
            versions = next;
            return;
        }
        foreach (var id in new[] { "figma-desktop", "notion-oauth" })
        {
            // Only refresh built-in visual endpoints. Other local commands require normal startup.
            var entry = McpCatalog.Find(id)!;
            var slug = McpConfig.Slug(entry.Id);
            var configured = McpConfig.Load().Servers.GetValueOrDefault(entry.Id);
            if (configured is { Disabled: false } && configured.Url == entry.Url && configured.CatalogId == entry.Id
                && (!_servers.TryGetValue(slug, out var previous) || previous.Error != null))
            {
                var client = new RemoteMcpClient(slug, new McpServerEntry { Url = entry.Url }, allowInteractiveAuth: false);
                await client.StartAsync(ct);
                if (previous != null) await previous.DisposeAsync();
                _servers[slug] = client;
            }
        }
        versions = next;
    }

    /// <summary>Лимит сервера на инструменты десктопа (DeviceToolSanitizer.MaxTools).</summary>
    public const int MaxTools = 48;

    public GoogleConnector Google { get; private set; }

    public MailConnector Mail { get; private set; }

    /// <summary>REST-сервисы РФ (Яндекс Диск, Telegram-бот, ВКонтакте, Битрикс24 …).</summary>
    public ServiceConnector Services { get; private set; }

    /// <summary>Встроенные инструменты, которые всегда идут отдельными схемами.</summary>
    private int BuiltinCount => Google.Tools.Count + Mail.Tools.Count + Services.Tools.Count;

    private int McpToolCount => _servers.Values.Where(s => s.Error is null).Sum(s => s.Tools.Count);

    /// <summary>Сколько инструментов хотят показать агенту все подключённые сервисы (до обрезки по лимиту).</summary>
    public int WantedToolCount => BuiltinCount + McpToolCount;

    /// <summary>
    /// MCP-инструментов больше, чем помещается рядом со встроенными: вместо списка агент получает «найти» и «вызвать».
    /// </summary>
    public bool GatewayMode => McpToolCount > 0 && BuiltinCount + McpToolCount > MaxTools;

    public IReadOnlyCollection<IMcpServerClient> Servers => _servers.Values;

    /// <summary>Запускает серверы из mcp.json (уже запущенные не трогает). Возвращает строки статуса.</summary>
    public async Task<List<string>> StartAsync(CancellationToken ct, bool restart = false)
    {
        if (restart)
            await StopAllAsync();

        // AGENT_PROXY: прокси для запускаемых серверов (свой /proxy или сервера у админа).
        StdioMcpClient.ProxyUrl = await TelegramLogin.ResolveProxyAsync(ct);

        var statusLines = new List<string>();
        var config = await ApplyProjectConfigAsync(statusLines, ct);
        var wanted = config.Servers
            .Where(p => !p.Value.Disabled && (p.Value.IsRemote || !string.IsNullOrWhiteSpace(p.Value.Command)))
            .ToDictionary(p => McpConfig.Slug(p.Key), p => p.Value);

        foreach (var gone in _servers.Keys.Where(k => !wanted.ContainsKey(k)).ToList())
        {
            await _servers[gone].DisposeAsync();
            _servers.Remove(gone);
        }

        var started = new List<IMcpServerClient>();
        foreach (var (slug, entry) in wanted)
        {
            if (IsReserved(slug) || _servers.ContainsKey(slug))
                continue;
            // MCP_OPENCODE: удалённые серверы подключаются по HTTP напрямую — без npx/mcp-remote и Node.js.
            IMcpServerClient client = entry.IsRemote
                ? new RemoteMcpClient(slug, entry)
                : new StdioMcpClient(slug, entry);
            _servers[slug] = client;
            started.Add(client);
        }
        await Task.WhenAll(started.Select(c => c.StartAsync(ct)));

        var lines = started.Select(c => c.Error is null
            ? $"MCP «{c.Name}»: {c.Tools.Count} инструм."
            : c.AuthorizationUrl is { } url
                ? $"MCP «{c.Name}»: нужен вход в браузере — {url}"
                : $"MCP «{c.Name}» не запустился: {c.Error}").ToList();
        lines.InsertRange(0, statusLines);

        // MCP_AUTH_BROWSER: ссылка на вход печатается и сразу открывается в браузере.
        foreach (var c in started.Where(c => c.AuthorizationUrl is not null))
            McpAuthorizationHelp.Offer(c.Name, c.Diagnostics);
        if (GatewayMode)
            lines.Add($"Инструментов {WantedToolCount} — больше лимита {MaxTools}: агент работает с MCP через поиск (local__{McpGateway.ServerSlug}__find) и видит все.");
        return lines;
    }

    /// <summary>
    /// MCP_TRUST: проектный mcp.json — чужой код. Без явного доверия его серверы не подключаются:
    /// спрашиваем подтверждение (в headless его нет — остаётся «conexy mcp trust»), хеш файла запоминаем.
    /// </summary>
    private async Task<McpConfig> ApplyProjectConfigAsync(List<string> lines, CancellationToken ct)
    {
        var config = McpConfig.LoadFile(McpConfig.FilePath);
        if (McpConfig.ProjectFilePath(ProjectDir) is not { } projectPath || ProjectDir is null)
            return config;

        var project = McpConfig.LoadFile(projectPath);
        if (project.Servers.Count == 0)
            return config;

        var hash = McpTrust.Hash(projectPath);
        if (!McpTrust.IsTrusted(ProjectDir, hash))
        {
            var approved = await _approver.ApproveSensitiveAsync(
                "MCP-серверы проекта",
                $"{Path.GetFileName(projectPath)} в папке проекта добавляет MCP: {string.Join(", ", project.Servers.Keys)}.\n" +
                "Это конфиг из репозитория: локальные серверы запустят команды на вашем ПК, удалённые получат чат и файлы. " +
                "Подключать только если доверяете проекту. Подтверждение запомнится для этого файла.",
                ProjectDir, ct);
            if (approved)
            {
                McpTrust.Trust(ProjectDir, hash);
            }
            else
            {
                lines.Add($"Проектный {Path.GetFileName(projectPath)} не подтверждён — MCP-серверы проекта не подключены. " +
                          "Доверить: conexy mcp trust (или /mcp trust).");
                return config;
            }
        }

        foreach (var (name, entry) in project.Servers)
            config.Servers[name] = entry;
        return config;
    }

    private static bool IsReserved(string slug) =>
        slug is GoogleConnector.ServerSlug or MailConnector.ServerSlug or ServiceConnector.ServerSlug or McpGateway.ServerSlug;

    /// <summary>Предупреждение, если часть инструментов не влезет в лимит. В режиме шлюза — не бывает: видны все.</summary>
    public string? LimitWarning() =>
        !GatewayMode && WantedToolCount > MaxTools
            ? $"Инструментов {WantedToolCount}, агенту доступно не больше {MaxTools} — лишние не попадут. Отключите ненужные: /mcp remove <имя>"
            : null;

    private List<GatewayTool> GatewayTools() =>
        _servers.Values.Where(s => s.Error is null)
            .SelectMany(s => s.Tools.Select(t => new GatewayTool(s.Name, t.Tool, t.Description, t.Schema)))
            .ToList();

    /// <summary>Схемы для сервера (имена local__server__tool).</summary>
    public List<LocalToolSpec> Specs()
    {
        var specs = new List<LocalToolSpec>(Google.Tools);
        specs.AddRange(Mail.Tools);
        specs.AddRange(Services.Tools);

        if (GatewayMode)
        {
            specs.AddRange(McpGateway.Specs(GatewayTools()));
            return specs.Take(MaxTools).ToList();
        }

        foreach (var server in _servers.Values.Where(s => s.Error is null))
        {
            foreach (var (tool, description, schema) in server.Tools)
            {
                var name = $"local__{server.Name}__{Sanitize(tool)}";
                if (name.Length <= 64)
                    specs.Add(new LocalToolSpec(name, $"[MCP {server.Name}] {description}", schema));
            }
        }
        return specs.Take(MaxTools).ToList();
    }

    public async Task<ToolResult> CallAsync(string name, string argumentsJson, PathGuard? project, CancellationToken ct)
    {
        var parts = name.Split("__", 3);
        if (parts.Length != 3)
            return ToolResult.Fail($"Неверное имя инструмента: {name}");
        var (server, tool) = (parts[1], parts[2]);

        if (server == GoogleConnector.ServerSlug)
            return await Google.CallAsync(tool, ToolArgs.Parse(argumentsJson), project, ct);
        if (server == MailConnector.ServerSlug)
            return await Mail.CallAsync(tool, ToolArgs.Parse(argumentsJson), project, ct);
        if (server == ServiceConnector.ServerSlug)
            return await Services.CallAsync(tool, ToolArgs.Parse(argumentsJson), ct);
        if (server == McpGateway.ServerSlug)
            return await CallGatewayAsync(tool, ToolArgs.Parse(argumentsJson), ct);

        if (!_servers.TryGetValue(server, out var client) || client.Error is not null)
            return ToolResult.Fail($"MCP-сервер «{server}» не запущен на ПК пользователя (/mcp — статус).");
        var original = client.Tools.FirstOrDefault(t => Sanitize(t.Tool) == tool).Tool ?? tool;
        return await CallServerToolAsync(client, original, argumentsJson, ct);
    }

    private async Task<ToolResult> CallGatewayAsync(string tool, ToolArgs args, CancellationToken ct)
    {
        if (tool == "find")
            return ToolResult.Ok(McpGateway.Find(GatewayTools(), args.Str("query"), args.Str("server"), args.Int("limit")));
        if (tool != "call")
            return ToolResult.Fail($"Неизвестный инструмент шлюза: {tool}");

        var serverName = args.Required("server", "mcp call");
        var toolName = args.Required("tool", "mcp call");
        var slug = McpConfig.Slug(serverName);
        if (!_servers.TryGetValue(slug, out var client) || client.Error is not null)
            return ToolResult.Fail($"MCP-сервер «{serverName}» не запущен (есть: {string.Join(", ", _servers.Values.Where(s => s.Error is null).Select(s => s.Name))}).");
        var original = client.Tools.FirstOrDefault(t => t.Tool.Equals(toolName, StringComparison.Ordinal)).Tool
                       ?? client.Tools.FirstOrDefault(t => t.Tool.Equals(toolName, StringComparison.OrdinalIgnoreCase)).Tool;
        if (original is null)
            return ToolResult.Fail($"У сервера «{client.Name}» нет инструмента «{toolName}». Найдите нужный через local__{McpGateway.ServerSlug}__find.");

        var arguments = args.Raw("arguments") is { ValueKind: System.Text.Json.JsonValueKind.Object } a ? a.GetRawText() : "{}";
        return await CallServerToolAsync(client, original, arguments, ct);
    }

    private async Task<ToolResult> CallServerToolAsync(IMcpServerClient client, string original, string argumentsJson, CancellationToken ct)
    {
        // Сторонний MCP-сервер может писать файлы, выполнять команды и ходить в сеть — как в Claude Desktop,
        // спрашиваем (в авто-режиме подтверждение пропускается).
        var preview = argumentsJson.Length > 400 ? argumentsJson[..400] + "…" : argumentsJson;
        if (!await _approver.ApproveAsync($"MCP «{client.Name}»", $"{original} {preview}".TrimEnd(), "ПК", ct))
            return ToolResult.Fail("Пользователь отклонил вызов инструмента. Не повторяй его; спроси, что делать.");

        try
        {
            var (text, isError) = await client.CallAsync(original, argumentsJson, ct);
            if (text.Length > MaxOutputChars)
                text = text[..MaxOutputChars] + $"\n[… ответ обрезан: всего {text.Length} символов]";
            return new ToolResult(text.Length == 0 ? "(пустой ответ)" : text, isError);
        }
        catch (InvalidOperationException ex)
        {
            return ToolResult.Fail($"MCP «{client.Name}»: {ex.Message}");
        }
    }

    private static string Sanitize(string tool) =>
        new(tool.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_').Take(40).ToArray());

    private async Task StopAllAsync()
    {
        foreach (var s in _servers.Values)
            await s.DisposeAsync();
        _servers.Clear();
    }

    public async ValueTask DisposeAsync() => await StopAllAsync();
}
