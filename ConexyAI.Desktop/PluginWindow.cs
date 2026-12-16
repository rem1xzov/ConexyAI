using System.Net;
using System.Text;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using ConexyAI.Desktop.Mcp;

namespace ConexyAI.Desktop;

// One short-lived capability per visual window. Only fixed catalog operations, never arbitrary URLs.
internal sealed class PluginWindow : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly string origin;
    private readonly string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim busy = new(1);
    private static PluginWindow? current;
    internal string Fragment { get; }

    internal static string Start(ServerClient server)
    {
        try
        {
            var next = new PluginWindow(new Uri(server.BaseUrl).GetLeftPart(UriPartial.Authority), server);
            Interlocked.Exchange(ref current, next)?.Dispose();
            return next.Fragment;
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            return "";
        }
    }

    private readonly ServiceConnector? services;

    internal PluginWindow(string origin, ServerClient? server, ServiceConnector? services = null)
    {
        this.services = services;
        this.origin = origin;
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Fragment = $"#plugins={port}.{key}";
        _ = ListenAsync(server);
    }

    private async Task ListenAsync(ServerClient? server)
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
                _ = HandleAsync(await listener.AcceptTcpClientAsync(lifetime.Token), server);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    // One bounded HTTP request per connection. Chromium sends a fixed-length JSON body.
    private async Task HandleAsync(TcpClient client, ServerClient? server)
    {
        using var owned = client;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        try
        {
            await using var stream = client.GetStream();
            async Task Reply(string status, byte[]? body = null)
            {
                var headers = $"HTTP/1.1 {status}\r\nConnection: close\r\nCache-Control: no-store\r\n" +
                    $"Access-Control-Allow-Origin: {origin}\r\nAccess-Control-Allow-Methods: POST\r\n" +
                    "Access-Control-Allow-Headers: Content-Type, X-Plugin-Window\r\nAccess-Control-Allow-Private-Network: true\r\n" +
                    $"Content-Type: application/json\r\nContent-Length: {body?.Length ?? 0}\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
                if (body != null) await stream.WriteAsync(body, ct);
            }
            var buffer = new byte[16384];
            int used = 0, end;
            do
            {
                var read = await stream.ReadAsync(buffer.AsMemory(used), ct);
                if (read == 0) return;
                used += read;
                end = buffer.AsSpan(0, used).IndexOf("\r\n\r\n"u8);
            } while (end < 0);
            var lines = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon < 1 || !headers.TryAdd(line[..colon], line[(colon + 1)..].Trim())) return;
            }
            if (headers.GetValueOrDefault("Origin") != origin || headers.GetValueOrDefault("Host") != listener.LocalEndpoint.ToString())
                return;
            if (lines[0] == "OPTIONS /plugins/ HTTP/1.1") { await Reply("204 No Content"); return; }
            if (lines[0] != "POST /plugins/ HTTP/1.1" || headers.GetValueOrDefault("X-Plugin-Window") != key
                || headers.ContainsKey("Transfer-Encoding") || !int.TryParse(headers.GetValueOrDefault("Content-Length"), out var size)
                || size is < 2 or > 16384) { await Reply("403 Forbidden"); return; }
            var body = new byte[size];
            var received = used - end - 4;
            if (received > size) return;
            Buffer.BlockCopy(buffer, end + 4, body, 0, received);
            await stream.ReadExactlyAsync(body.AsMemory(received), ct);
            var input = JsonSerializer.Deserialize<Input>(body);
            if (input is null) return;
            if (!busy.Wait(0)) { await Reply("409 Conflict"); return; }
            try
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(input.id is "google" or "notion-oauth" ? 320 : 45));
                var (ok, message) = await ConnectAsync(input, server, ct);
                await Reply("200 OK", JsonSerializer.SerializeToUtf8Bytes(new { ok, message }));
            }
            finally { busy.Release(); }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Plugin window: {ex.GetType().Name}"); }
    }

    private sealed record Input(string id, string? email, string? value);

    private async Task<(bool, string)> ConnectAsync(Input input, ServerClient? server, CancellationToken ct)
    {
        var approver = new ConsoleApprover();
        switch (input.id)
        {
            case "google":
                var id = Environment.GetEnvironmentVariable("CONEXY_GOOGLE_CLIENT_ID");
                var secret = Environment.GetEnvironmentVariable("CONEXY_GOOGLE_CLIENT_SECRET");
                if (string.IsNullOrWhiteSpace(id) && server != null)
                {
                    var info = await server.GetClientInfoAsync(ct);
                    (id, secret) = (info?.GoogleClientId, info?.GoogleClientSecret);
                }
                if (string.IsNullOrWhiteSpace(id)) return (false, "Google OAuth не настроен на сервере и на ПК.");
                return await new GoogleConnector(approver).LoginAsync(id.Trim(), secret?.Trim(), ct);
            case "mailru" or "yandex":
                if (string.IsNullOrWhiteSpace(input.email) || string.IsNullOrWhiteSpace(input.value))
                    return (false, "Введите почту и пароль приложения.");
                return await new MailConnector(approver).LoginAsync(MailProvider.Find(input.id)!, input.email.Trim(), input.value, ct);
            case "yandex_disk" or "vk":
                if (string.IsNullOrWhiteSpace(input.value)) return (false, "Введите токен.");
                var def = ServiceCatalog.Find(input.id)!;
                var service = services ?? new ServiceConnector(approver);
                var values = new Dictionary<string, string> { [def.Inputs!.Single().Name] = input.value.Trim() };
                var check = await service.CheckBeforeSaveAsync(def, values, ct);
                if (!check) return (false, "Не удалось проверить токен. Проверьте права доступа и подключение.");
                return (true, "Подключено");
            case "notion-oauth" or "figma-desktop":
                var entry = McpCatalog.Find(input.id)!;
                if (input.id == "notion-oauth")
                {
                    try
                    {
                        var auth = await McpOAuthClient.LoginAsync(entry.Id, entry.Url!, null, ct);
                        if (!auth.Ok) return (false, auth.Error ?? "Не удалось войти в Notion.");
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                    {
                        return (false, "С этого ПК нет соединения с Notion. Проверьте сеть и повторите вход.");
                    }
                }
                var target = new McpServerEntry { Url = entry.Url, CatalogId = entry.Id };
                await using (var client = new RemoteMcpClient(entry.Id, target, allowInteractiveAuth: false))
                {
                    await client.StartAsync(ct);
                    if (client.Tools.Count == 0) return (false, input.id == "notion-oauth"
                        ? "Notion не предоставил инструменты. Проверьте доступ к рабочему пространству."
                        : "Включите локальный MCP в Figma Desktop → Dev Mode.");
                }
                var config = McpConfig.Load();
                config.Servers[entry.Id] = target;
                config.Save();
                return (true, entry.Title + " · Подключено");
            default: return (false, "Неизвестный плагин.");
        }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        listener.Stop();
    }
}
