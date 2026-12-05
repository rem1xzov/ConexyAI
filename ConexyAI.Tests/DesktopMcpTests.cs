using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ConexyAI.Desktop.Mcp;
using ICommandApprover = ConexyAI.Desktop.Tools.ICommandApprover;

// MCP_OPENCODE: десктоп подключает MCP как OpenCode — type local/remote в mcp.json, нативный Streamable HTTP,
// OAuth (PKCE + discovery) без моста mcp-remote. Плюс чистка каталога и гейтинг svc-инструментов.
internal static class DesktopMcpTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("mcp config: opencode remote format parses url, headers and disabled", RemoteFormatAsync);
        TestRegistry.Add("mcp config: opencode local command array and environment", LocalArrayFormatAsync);
        TestRegistry.Add("mcp config: claude desktop format still parses and round-trips", ClaudeFormatAsync);
        TestRegistry.Add("mcp config: env and secret placeholders expand", ExpandAsync);
        TestRegistry.Add("mcp config: project mcp.json is found and overlays by name", ProjectConfigAsync);
        TestRegistry.Add("mcp remote: handshake, tools list and call over streamable http", RemoteClientAsync);
        TestRegistry.Add("mcp remote: 401 reports auth hint without opening a browser", RemoteUnauthorizedAsync);
        TestRegistry.Add("mcp oauth: pkce challenge matches rfc 7636 vector", PkceAsync);
        TestRegistry.Add("mcp oauth: discovery candidates follow rfc 9728 and 8414", DiscoveryCandidatesAsync);
        TestRegistry.Add("mcp oauth: server key normalizes host and path", ServerKeyAsync);
        TestRegistry.Add("mcp oauth: www-authenticate resource metadata is parsed", ResourceMetadataAsync);
        TestRegistry.Add("mcp oauth: token store round-trips protected", OAuthStoreAsync);
        TestRegistry.Add("mcp oauth: only https (or loopback) endpoints are accepted", EndpointSecurityAsync);
        TestRegistry.Add("mcp config: authorization header is matched case-insensitively", AuthorizationCaseAsync);
        TestRegistry.Add("mcp trust: project servers need confirmation and a changed file resets it", ProjectTrustAsync);
        TestRegistry.Add("svc tools: hidden until a service is connected", SvcGatingAsync);
        TestRegistry.Add("mcp catalog: duplicates removed and remote entries are native", CatalogCleanupAsync);
        TestRegistry.Add("mcp cli: add writes opencode-style config, remove deletes it", CliAddRemoveAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static McpConfig Parse(string json) => JsonSerializer.Deserialize<McpConfig>(json)!;

    private static Task RemoteFormatAsync()
    {
        var config = Parse("""
            {"mcpServers":{"context7":{"type":"remote","url":"https://mcp.context7.com/mcp","headers":{"CONTEXT7_API_KEY":"{env:CONTEXT7_API_KEY}"},"disabled":true}}}
            """);
        var entry = config.Servers["context7"];
        Assert(entry.IsRemote && entry.Url == "https://mcp.context7.com/mcp", "remote entry is detected by url");
        Assert(entry.Headers!["CONTEXT7_API_KEY"] == "{env:CONTEXT7_API_KEY}", "headers are kept verbatim");
        Assert(entry.Disabled, "disabled is read");
        Assert(entry.Command.Length == 0, "remote entry has no command");

        var enabled = Parse("""{"mcpServers":{"x":{"type":"remote","url":"https://x.test/mcp","enabled":false}}}""");
        Assert(enabled.Servers["x"].Disabled, "enabled:false maps to disabled (opencode uses disabled)");
        return Task.CompletedTask;
    }

    private static Task LocalArrayFormatAsync()
    {
        var config = Parse("""
            {"mcpServers":{"everything":{"type":"local","command":["npx","-y","@modelcontextprotocol/server-everything"],"environment":{"LOG_LEVEL":"info"}}}}
            """);
        var entry = config.Servers["everything"];
        Assert(!entry.IsRemote && entry.Command == "npx", "command array: first item is the executable");
        Assert(entry.Args!.SequenceEqual(new[] { "-y", "@modelcontextprotocol/server-everything" }), "rest of the array is args");
        Assert(entry.Env!["LOG_LEVEL"] == "info", "environment is an alias of env");
        return Task.CompletedTask;
    }

    private static Task ClaudeFormatAsync()
    {
        var config = Parse("""
            {"mcpServers":{"old":{"command":"npx","args":["-y","some-mcp"],"env":{"TOKEN":"${secret:TOKEN}"},"disabled":false,"conexyCatalog":"old"}}}
            """);
        var entry = config.Servers["old"];
        Assert(entry.Command == "npx" && entry.Args!.Count == 2 && entry.Env!["TOKEN"] == "${secret:TOKEN}", "claude desktop format parses");
        Assert(entry.CatalogId == "old", "conexy fields survive");

        // Круговой прогон: удалённый сервер пишется как type+url, локальный — как command+args.
        var remote = new McpConfig();
        remote.Servers["r"] = new McpServerEntry { Url = "https://r.test/mcp", Headers = new() { ["Authorization"] = "Bearer x" } };
        var json = JsonSerializer.Serialize(remote);
        Assert(json.Contains("\"type\": \"remote\"") || json.Contains("\"type\":\"remote\""), "remote entry is written with type");
        var back = Parse(json);
        Assert(back.Servers["r"].IsRemote && back.Servers["r"].Headers!["Authorization"] == "Bearer x", "remote entry round-trips");
        return Task.CompletedTask;
    }

    private static Task ExpandAsync()
    {
        Environment.SetEnvironmentVariable("CONEXY_MCP_TEST_VAR", "from-env");
        try
        {
            var entry = new McpServerEntry();
            Assert(entry.Expand("key={env:CONEXY_MCP_TEST_VAR}") == "key=from-env", "{env:NAME} expands like opencode");
            Assert(entry.Expand("{env:CONEXY_MCP_TEST_MISSING}") == "", "missing env var expands to empty");
            entry.SetSecret("TOKEN", "s3cret");
            Assert(entry.Expand("Bearer ${secret:TOKEN}") == "Bearer s3cret", "secret placeholder expands");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CONEXY_MCP_TEST_VAR", null);
        }
        return Task.CompletedTask;
    }

    private static Task ProjectConfigAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "conexy_mcp_project_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert(McpConfig.ProjectFilePath(dir) is null, "no project config yet");
            var name = "proj_" + Guid.NewGuid().ToString("N")[..8];
            File.WriteAllText(Path.Combine(dir, "mcp.json"),
                "{\"mcpServers\":{\"" + name + "\":{\"type\":\"remote\",\"url\":\"https://project.test/mcp\"}}}");
            Assert(McpConfig.ProjectFilePath(dir) == Path.Combine(dir, "mcp.json"), "project mcp.json is found");
            var merged = McpConfig.Load(dir);
            Assert(merged.Servers.TryGetValue(name, out var entry) && entry.Url == "https://project.test/mcp",
                "project entry is merged into the config");

            // .mcp.json (формат Claude Code) тоже читается.
            File.Delete(Path.Combine(dir, "mcp.json"));
            File.WriteAllText(Path.Combine(dir, ".mcp.json"),
                "{\"mcpServers\":{\"" + name + "\":{\"command\":\"npx\",\"args\":[\"-y\",\"x\"]}}}");
            Assert(McpConfig.ProjectFilePath(dir) == Path.Combine(dir, ".mcp.json"), ".mcp.json is found");
            Assert(McpConfig.Load(dir).Servers[name].Command == "npx", ".mcp.json entry is merged");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
        return Task.CompletedTask;
    }

    // ── RemoteMcpClient на подменном транспорте (без сети) ────────────────────

    private sealed class McpStubHandler : HttpMessageHandler
    {
        public string? SessionId;
        public bool Unauthorized;
        public List<string> Methods { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var method = doc.RootElement.GetProperty("method").GetString()!;
            var id = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetInt32() : 0;
            Methods.Add(method);

            if (Unauthorized)
            {
                var denied = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                denied.Headers.TryAddWithoutValidation("WWW-Authenticate",
                    "Bearer resource_metadata=\"https://auth.test/.well-known/oauth-protected-resource\"");
                return denied;
            }

            string? result = method switch
            {
                "initialize" => $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{{}},\"serverInfo\":{{\"name\":\"stub\",\"version\":\"1\"}}}}}}",
                "tools/list" => $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"tools\":[{{\"name\":\"echo\",\"description\":\"Echo text\",\"inputSchema\":{{\"type\":\"object\",\"properties\":{{\"text\":{{\"type\":\"string\"}}}}}}}}]}}}}",
                // Ответ в SSE-кадре — клиент должен распарсить и его.
                "tools/call" => $"event: message\ndata: {{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"content\":[{{\"type\":\"text\",\"text\":\"pong\"}}],\"isError\":false}}}}\n\n",
                _ => null,
            };

            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (method == "initialize")
            {
                SessionId = "stub-session";
                response.Headers.TryAddWithoutValidation("Mcp-Session-Id", SessionId);
            }
            if (method == "notifications/initialized")
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            if (result is null)
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            response.Content = new StringContent(result, Encoding.UTF8,
                method == "tools/call" ? "text/event-stream" : "application/json");
            return response;
        }
    }

    private static async Task RemoteClientAsync()
    {
        var handler = new McpStubHandler();
        var entry = new McpServerEntry { Url = "https://stub.test/mcp" };
        await using var client = new RemoteMcpClient("stub", entry, handler, allowInteractiveAuth: false);
        await client.StartAsync(CancellationToken.None);
        Assert(client.Error is null, "remote handshake succeeds: " + client.Error);
        Assert(client.Tools.Count == 1 && client.Tools[0].Tool == "echo", "tools/list is parsed");
        Assert(handler.SessionId is not null && handler.Methods.Contains("notifications/initialized"), "session id captured and initialized notification sent");

        var (text, isError) = await client.CallAsync("echo", """{"text":"ping"}""", CancellationToken.None);
        Assert(!isError && text == "pong", "tools/call over SSE is parsed: " + text);
    }

    private static async Task RemoteUnauthorizedAsync()
    {
        var handler = new McpStubHandler { Unauthorized = true };
        // Уникальный адрес: сохранённых токенов для него заведомо нет.
        var entry = new McpServerEntry { Url = "https://unauthorized-" + Guid.NewGuid().ToString("N")[..8] + ".test/mcp" };
        await using var client = new RemoteMcpClient("noauth", entry, handler, allowInteractiveAuth: false);
        await client.StartAsync(CancellationToken.None);
        Assert(client.Error is not null && client.Error.Contains("conexy mcp auth noauth", StringComparison.Ordinal),
            "401 without stored tokens gives the auth command hint, got: " + client.Error);
        Assert(client.Tools.Count == 0, "no tools are exposed before sign-in");
    }

    // ── OAuth: чистые функции и хранение ─────────────────────────────────────

    private static Task PkceAsync()
    {
        // RFC 7636, appendix B.
        Assert(McpOAuthClient.CreateChallenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk") == "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM",
            "S256 challenge matches the RFC vector");
        var verifier = McpOAuthClient.CreateVerifier();
        Assert(verifier.Length is >= 43 and <= 128 && !verifier.Contains('=') && !verifier.Contains('+') && !verifier.Contains('/'),
            "verifier is base64url of the right length");
        return Task.CompletedTask;
    }

    private static Task DiscoveryCandidatesAsync()
    {
        var resource = new Uri("https://mcp.test/mcp");
        var candidates = McpOAuthClient.ResourceMetadataCandidates(resource, "https://from-header.test/.well-known/oauth-protected-resource");
        Assert(candidates[0] == "https://from-header.test/.well-known/oauth-protected-resource", "WWW-Authenticate address goes first");
        Assert(candidates.Contains("https://mcp.test/.well-known/oauth-protected-resource/mcp"), "path-aware RFC 9728 candidate exists");
        Assert(candidates.Contains("https://mcp.test/.well-known/oauth-protected-resource"), "root RFC 9728 candidate exists");

        var issuer = new Uri("https://auth.test/tenant1");
        var asCandidates = McpOAuthClient.AuthorizationServerCandidates(issuer);
        Assert(asCandidates[0] == "https://auth.test/.well-known/oauth-authorization-server/tenant1", "path-aware RFC 8414 candidate goes first");
        Assert(asCandidates.Contains("https://auth.test/.well-known/openid-configuration"), "OIDC fallback exists");
        return Task.CompletedTask;
    }

    private static Task ServerKeyAsync()
    {
        Assert(McpOAuthClient.ServerKey("https://MCP.Example.com/mcp/") == "mcp.example.com/mcp", "host lowercased, trailing slash trimmed");
        Assert(McpOAuthClient.ServerKey("https://mcp.example.com:8443/mcp") == "mcp.example.com:8443/mcp", "non-default port is kept");
        Assert(McpOAuthClient.ServerKey("not a url") == "", "invalid url gives empty key");
        return Task.CompletedTask;
    }

    private static Task ResourceMetadataAsync()
    {
        Assert(McpOAuthClient.ParseResourceMetadataUrl("Bearer resource_metadata=\"https://auth.test/.well-known/oauth-protected-resource\"")
               == "https://auth.test/.well-known/oauth-protected-resource", "quoted parameter is parsed");
        Assert(McpOAuthClient.ParseResourceMetadataUrl("Bearer") is null, "plain bearer gives nothing");
        Assert(McpOAuthClient.ParseResourceMetadataUrl("Bearer resource_metadata=\"ftp://bad.test/x\"") is null, "non-http scheme is rejected");
        return Task.CompletedTask;
    }

    private static Task OAuthStoreAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "conexy_oauth_store_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var store = new McpOAuthStore();
            store.Servers["mcp.test/mcp"] = SecretBox.Protect("""{"accessToken":"a","refreshToken":"r"}""");
            store.Save(path);
            var back = McpOAuthStore.Load(path);
            Assert(SecretBox.Unprotect(back.Servers["mcp.test/mcp"])!.Contains("\"refreshToken\":\"r\""), "tokens survive the round-trip");
            Assert(!File.ReadAllText(path).Contains("\"accessToken\":\"a\""), "tokens are not stored in plain text");
        }
        finally
        {
            File.Delete(path);
        }
        return Task.CompletedTask;
    }

    // ── Чистка: svc-гейтинг и каталог ─────────────────────────────────────────

    private sealed class AutoApprover : ICommandApprover
    {
        public Task<bool> ApproveAsync(string command, string workingDirectory, CancellationToken ct) => Task.FromResult(true);
    }

    private static Task SvcGatingAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "conexy_svc_state_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var connector = new ServiceConnector(new AutoApprover(), statePath: path);
            Assert(connector.Tools.Count == 0, "svc tools are hidden while nothing is connected");
            connector.SaveCredentials(ServiceCatalog.Find("cbr")!, new Dictionary<string, string>());
            Assert(connector.Tools.Count == 2, "svc list/call appear once a service is connected");
            connector.Remove("cbr");
            Assert(connector.Tools.Count == 0, "svc tools disappear after the last service is removed");
        }
        finally
        {
            File.Delete(path);
        }
        return Task.CompletedTask;
    }

    private static async Task CliAddRemoveAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "conexy_mcp_cli_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var code = await ConexyAI.Desktop.McpCli.RunAsync(
                ["add", "remote1", "--url", "https://cli.test/mcp", "--header", "Authorization=Bearer {env:CLI_TOKEN}", "--project", "--dir", dir], null);
            Assert(code == 0, "mcp add --url exits with 0");
            var config = McpConfig.LoadFile(Path.Combine(dir, "mcp.json"));
            Assert(config.Servers["remote1"].Url == "https://cli.test/mcp", "remote entry is written to the project config");
            Assert(config.Servers["remote1"].Headers!["Authorization"] == "Bearer {env:CLI_TOKEN}", "header is kept verbatim");

            // Команда после -- не трогается: свой --dir у сервера — его аргумент, а не опция клиента.
            code = await ConexyAI.Desktop.McpCli.RunAsync(
                ["add", "local1", "--env", "LOG=info", "--project", "--dir", dir, "--", "npx", "-y", "pkg", "--dir", "weird"], null);
            Assert(code == 0, "mcp add -- command exits with 0");
            config = McpConfig.LoadFile(Path.Combine(dir, "mcp.json"));
            var local = config.Servers["local1"];
            Assert(local.Command == "npx" && local.Args!.SequenceEqual(new[] { "-y", "pkg", "--dir", "weird" }), "command args after -- are passed through");
            Assert(local.Env!["LOG"] == "info", "--env is written");

            code = await ConexyAI.Desktop.McpCli.RunAsync(["remove", "remote1", "--dir", dir], null);
            Assert(code == 0 && !McpConfig.LoadFile(Path.Combine(dir, "mcp.json")).Servers.ContainsKey("remote1"), "remove deletes the entry");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static Task EndpointSecurityAsync()
    {
        Assert(McpOAuthClient.IsAllowedEndpoint("https://auth.example.com/token"), "https endpoint is allowed");
        Assert(McpOAuthClient.IsAllowedEndpoint("http://127.0.0.1:9000/auth"), "loopback http endpoint is allowed for a local server");
        Assert(McpOAuthClient.IsAllowedEndpoint("http://localhost:9000/token"), "localhost http endpoint is allowed");
        Assert(!McpOAuthClient.IsAllowedEndpoint("http://auth.example.com/token"), "plain http on a public host is refused");
        Assert(!McpOAuthClient.IsAllowedEndpoint("file:///etc/passwd"), "file scheme is refused");
        Assert(!McpOAuthClient.IsAllowedEndpoint("auth.example.com/token"), "relative endpoint is refused");
        Assert(!McpOAuthClient.IsAllowedEndpoint(null), "missing endpoint is refused");
        return Task.CompletedTask;
    }

    private static Task AuthorizationCaseAsync()
    {
        var lower = Parse("""{"mcpServers":{"x":{"type":"remote","url":"https://x.test/mcp","headers":{"authorization":"Bearer static"}}}}""");
        Assert(lower.Servers["x"].HasStaticAuthorization, "lowercase authorization is still the static key");
        Assert(lower.Servers["x"].Headers!["AUTHORIZATION"] == "Bearer static", "header lookup ignores case");

        var other = Parse("""{"mcpServers":{"y":{"type":"remote","url":"https://y.test/mcp","headers":{"X-Test":"1"}}}}""");
        Assert(!other.Servers["y"].HasStaticAuthorization, "unrelated headers are not authorization");
        return Task.CompletedTask;
    }

    private static async Task ProjectTrustAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "conexy_mcp_trust_" + Guid.NewGuid().ToString("N"));
        var trustFile = Path.Combine(Path.GetTempPath(), "conexy_mcp_trust_" + Guid.NewGuid().ToString("N") + ".json");
        // Глобальный mcp.json у пользователя свой — в тесте он пустой, иначе запустились бы его серверы.
        var globalFile = Path.Combine(Path.GetTempPath(), "conexy_mcp_global_" + Guid.NewGuid().ToString("N") + ".json");
        var previousFile = Environment.GetEnvironmentVariable("CONEXY_MCP_TRUST_FILE");
        var previousConfig = Environment.GetEnvironmentVariable("CONEXY_MCP_CONFIG_FILE");
        var previousEnv = Environment.GetEnvironmentVariable("CONEXY_TRUST_MCP");
        Directory.CreateDirectory(dir);
        try
        {
            // CONEXY_TRUST_MCP проверяется первым — на время теста его быть не должно.
            Environment.SetEnvironmentVariable("CONEXY_TRUST_MCP", null);
            Environment.SetEnvironmentVariable("CONEXY_MCP_TRUST_FILE", trustFile);
            Environment.SetEnvironmentVariable("CONEXY_MCP_CONFIG_FILE", globalFile);

            var projectPath = Path.Combine(dir, "mcp.json");
            File.WriteAllText(projectPath, """{"mcpServers":{"proj":{"type":"remote","url":"http://127.0.0.1:1/mcp"}}}""");

            // Без подтверждения серверы проекта не подключаются, и об этом сказано в статусе.
            await using (var denied = new LocalTools(new SensitiveApprover(false)) { ProjectDir = dir })
            {
                var lines = await denied.StartAsync(CancellationToken.None);
                Assert(denied.Servers.Count == 0, "untrusted project servers are not started");
                Assert(lines.Any(l => l.Contains("не подтверждён", StringComparison.Ordinal)), "status explains missing trust");
            }

            // Доверие запоминается для хеша файла: серверы подключаются (пусть и не отвечают).
            McpTrust.Trust(dir, McpTrust.Hash(projectPath));
            Assert(McpTrust.IsTrusted(dir, McpTrust.Hash(projectPath)), "trust is stored for the file hash");
            await using (var trusted = new LocalTools(new SensitiveApprover(false)) { ProjectDir = dir })
            {
                await trusted.StartAsync(CancellationToken.None);
                Assert(trusted.Servers.Count == 1, "trusted project server is started");
            }

            // Изменили mcp.json — доверие сбрасывается.
            File.WriteAllText(projectPath, """{"mcpServers":{"proj":{"type":"remote","url":"http://127.0.0.1:2/mcp"}}}""");
            Assert(!McpTrust.IsTrusted(dir, McpTrust.Hash(projectPath)), "a modified file loses trust");

            Assert(McpTrust.Forget(dir), "forget removes the trusted entry");
            Assert(!McpTrust.IsTrusted(dir, McpTrust.Hash(projectPath)), "forgotten project stays untrusted");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CONEXY_MCP_TRUST_FILE", previousFile);
            Environment.SetEnvironmentVariable("CONEXY_MCP_CONFIG_FILE", previousConfig);
            Environment.SetEnvironmentVariable("CONEXY_TRUST_MCP", previousEnv);
            try { Directory.Delete(dir, true); } catch (IOException) { }
            try { File.Delete(trustFile); } catch (IOException) { }
            try { File.Delete(globalFile); } catch (IOException) { }
        }
    }

    private sealed class SensitiveApprover(bool answer) : ICommandApprover
    {
        public Task<bool> ApproveAsync(string command, string workingDirectory, CancellationToken ct) => Task.FromResult(answer);

        public Task<bool> ApproveSensitiveAsync(string title, string details, string where, CancellationToken ct) =>
            Task.FromResult(answer);
    }

    private static Task CatalogCleanupAsync()
    {
        foreach (var removed in new[] { "dadata-mcp", "memory", "sequential-thinking", "brave-search", "exa", "apify", "figma", "notion", "airtable", "slack-bot" })
            Assert(McpCatalog.Find(removed) is null, removed + " duplicate is removed from the catalog");

        foreach (var id in new[] { "context7", "sentry", "github", "linear", "notion-oauth", "figma-official", "slack", "deepwiki" })
        {
            var entry = McpCatalog.Find(id);
            Assert(entry is { Url: { Length: > 0 } }, id + " is a native remote entry");
            Assert(entry!.Command.Length == 0, id + " does not need npx/mcp-remote");
        }

        // Старый SSE-транспорт остаётся на мосте: нативный клиент говорит на Streamable HTTP.
        foreach (var id in new[] { "atlassian", "asana", "square", "wix" })
        {
            var entry = McpCatalog.Find(id);
            Assert(entry is { Command: "npx" } && entry.Args.Contains(McpCatalog.RemoteBridge), id + " keeps the mcp-remote bridge for /sse");
        }

        Assert(McpCatalog.Find("github")!.Headers!["Authorization"] == "Bearer ${secret:GITHUB_PAT}", "github key goes into a header placeholder");
        Assert(McpCatalog.Find("telegram")!.Command == "uvx", "telegram stays a stdio entry");
        return Task.CompletedTask;
    }
}
