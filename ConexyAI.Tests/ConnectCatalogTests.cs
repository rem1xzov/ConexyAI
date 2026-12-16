using ConexyAI.Desktop;
using System.Runtime.CompilerServices;
using ConexyAI.Desktop.Mcp;

// CONNECT_HUB: единый каталог /connect собирает Google, почту, REST-сервисы РФ и MCP в один список.
internal static class ConnectCatalogTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("connect hub: visual window verifies before persisting", WindowAsync);
        TestRegistry.Add("connect hub: catalog has unique ids and covers every service and MCP entry", CoversAllAsync);
        TestRegistry.Add("connect hub: find and search work by id, title and topic", SearchAsync);
        TestRegistry.Add("connect hub: service and mcp ids are unique across both catalogs", UniqueAsync);
        TestRegistry.Add("connect hub: telegram account entry writes a stdio config with secret placeholders", TelegramAccountAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static IReadOnlyList<ConnectItem> Items(bool google = false) =>
        ConnectCatalog.Build(google, false, _ => false, new McpConfig());

    private sealed class VkStub : HttpMessageHandler
    {
        public bool Accept { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert(request.RequestUri!.Host == "api.vk.com", "VK endpoint");
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(Accept ? """{"response":[{"id":1}]}""" : """{"error":{"error_code":5}}""")
            });
        }
    }

    private static async Task WindowAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        var stub = new VkStub();
        var service = new ServiceConnector(new ConsoleApprover(), stub, path);
        const string origin = "https://conexyai.ru";
        using var window = new PluginWindow(origin, null, service);
        var parts = window.Fragment.Split('=')[1].Split('.');
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        http.DefaultRequestHeaders.Add("Origin", origin);
        http.DefaultRequestHeaders.Add("X-Plugin-Window", parts[1]);
        var url = $"http://127.0.0.1:{parts[0]}/plugins/";
        async Task<bool> Send()
        {
            using var response = await http.PostAsync(url, new StringContent("""{"id":"vk","value":"example"}""", System.Text.Encoding.UTF8, "application/json"));
            response.EnsureSuccessStatusCode();
            using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.GetProperty("ok").GetBoolean();
        }
        try
        {
            using var options = await http.SendAsync(new HttpRequestMessage(HttpMethod.Options, url));
            Assert(options.StatusCode == System.Net.HttpStatusCode.NoContent, "preflight");
            Assert(!await Send() && !File.Exists(path), "rejected token not saved");
            stub.Accept = true;
            Assert(await Send() && ServicesState.Load(path).Services.ContainsKey("vk"), "verified connection saved");
            stub.Accept = false;
            Assert(!await Send() && service.IsConnected(ServiceCatalog.Find("vk")!), "failed retry keeps connection");
        }
        finally { File.Delete(path); }
    }

    private static Task CoversAllAsync()
    {
        var items = Items();
        Assert(items.Count == 2 + ServiceCatalog.Services.Count + McpCatalog.Entries.Count, "every catalog entry is listed");
        Assert(items.Count(i => i.Kind == ConnectKind.Service) == ServiceCatalog.Services.Count, "services listed");
        Assert(Items(google: true).First(i => i.Id == "google").Connected, "google status comes from the caller");
        return Task.CompletedTask;
    }

    private static Task SearchAsync()
    {
        var items = Items();
        Assert(ConnectCatalog.Find(items, "yandex-disk")?.Id == "yandex_disk", "hyphen and underscore ids are equivalent");
        // MCP_CLEANUP: запись figma (Framelink) удалена как дубль официального сервера — проверяем на linear.
        Assert(ConnectCatalog.Find(items, "LINEAR")?.Kind == ConnectKind.Mcp, "find is case-insensitive");
        Assert(ConnectCatalog.Find(items, "nope") is null, "unknown id gives nothing");
        Assert(ConnectCatalog.Search(items, "озон").Any(i => i.Id == "ozon_seller"), "search finds Ozon by its Russian name");
        Assert(ConnectCatalog.Search(items, "почта").Any(i => i.Id == "mail"), "search by topic finds mail");
        Assert(!ConnectCatalog.Search(items, "   ").Any(), "blank query finds nothing");
        Assert(ConnectCatalog.Categories(items).First() == "РФ", "Russian services come first");
        return Task.CompletedTask;
    }

    private static Task UniqueAsync()
    {
        var items = Items();
        var normalized = items.Select(i => i.Id.Replace('-', '_').ToLowerInvariant()).ToList();
        var duplicate = normalized.GroupBy(x => x).FirstOrDefault(g => g.Count() > 1)?.Key;
        Assert(duplicate is null, "duplicate id: " + duplicate);
        return Task.CompletedTask;
    }

    // TELEGRAM_ACCOUNT: пакета нет в npm, поэтому запуск через uvx из закреплённого тега; ключи — только секретами.
    private static Task TelegramAccountAsync()
    {
        Assert(McpCatalog.Find("telegram") is { } entry, "telegram entry exists");
        var telegram = McpCatalog.Find("telegram")!;
        Assert(telegram.Command == "uvx", "telegram runs through uvx");
        Assert(telegram.Args.Contains(McpCatalog.TelegramSource) && telegram.Args.Last() == "telegram-mcp", "pinned telegram source is passed to uvx");
        Assert(telegram.Category == "Мессенджеры", "telegram is listed under messengers");

        var env = telegram.Env ?? new();
        foreach (var name in new[] { "TELEGRAM_API_ID", "TELEGRAM_API_HASH", "TELEGRAM_SESSION_STRING" })
        {
            Assert(env.TryGetValue(name, out var value) && value == "${secret:" + name + "}", name + " is passed as a secret placeholder");
            Assert(telegram.Inputs?.Any(i => i.Name == name) == true, name + " is asked for on install");
        }

        Assert(McpCatalog.Find("telegram")!.Id != ServiceCatalog.Services.First(s => s.Id == "telegram_bot").Id, "bot and account connectors stay separate entries");
        var items = Items();
        Assert(ConnectCatalog.Find(items, "telegram")?.Kind == ConnectKind.Mcp, "/connect telegram opens the account server");
        Assert(items.First(i => i.Id == "telegram").NeedsNode == false, "telegram does not need Node.js");
        return Task.CompletedTask;
    }
}
