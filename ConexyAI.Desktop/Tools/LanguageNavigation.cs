using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace ConexyAI.Desktop.Tools;

internal static class LanguageNavigation
{
    public static async Task<ToolResult> RunAsync(PathGuard guard, ShellTool shell, ToolArgs args, CancellationToken ct)
    {
        var path = guard.Resolve(args.Required("path", "code_intelligence"));
        var language = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".cs" => "csharp", ".py" => "python", ".js" => "javascript", ".ts" => "typescript",
            ".tsx" => "typescriptreact", ".jsx" => "javascriptreact", _ => throw new ToolException("Unsupported language")
        };
        var key = "CONEXY_LSP_" + language.Replace("react", "").ToUpperInvariant();
        var config = Environment.GetEnvironmentVariable(key);
        if (string.IsNullOrEmpty(config)) return ToolResult.Fail($"No {key} configured. Use grep instead.");
        string[]? command;
        try { command = JsonSerializer.Deserialize<string[]>(config); }
        catch (JsonException) { return ToolResult.Fail($"Invalid JSON in {key}"); }
        if (command is not { Length: > 0 } || !Path.IsPathFullyQualified(command[0]) || !File.Exists(command[0]))
            return ToolResult.Fail("LSP configuration requires an absolute executable path.");
        var op = args.Required("operation", "code_intelligence");
        var doc = new { uri = new Uri(path).AbsoluteUri };
        var position = new { line = (args.Int("line") ?? 1) - 1, character = (args.Int("column") ?? 1) - 1 };
        object parameters = op switch
        {
            "workspaceSymbol" => new { query = args.Str("query") ?? "" },
            "documentSymbol" => new { textDocument = doc },
            "renamePreview" => new { textDocument = doc, position, newName = args.Required("new_name", "code_intelligence") },
            "references" => new { textDocument = doc, position, context = new { includeDeclaration = true } },
            "definition" or "implementation" or "hover" or "prepareCallHierarchy" => new { textDocument = doc, position },
            _ => throw new ToolException("Unsupported LSP operation")
        };
        if (new FileInfo(path).Length > 2_000_000) return ToolResult.Fail("File too large");
        if (!await shell.ApproveAsync("Запуск LSP", $"{config}\n{guard.Root}\nСервер может исполнять код проекта.", ct))
            return ToolResult.Fail("USER_REJECTED: LSP");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        var token = limit.Token;
        var start = new ProcessStartInfo(command[0]) { WorkingDirectory = guard.Root, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in command.Skip(1)) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new ToolException("LSP failed to start");
        try
        {
            _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            var input = process.StandardInput.BaseStream;
            var output = process.StandardOutput.BaseStream;
            async Task Send(object msg)
            {
                var body = JsonSerializer.SerializeToUtf8Bytes(msg);
                await input.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"), token);
                await input.WriteAsync(body, token);
                await input.FlushAsync(token);
            }
            async Task<JsonElement> Request(int id, string method, object data)
            {
                await Send(new { jsonrpc = "2.0", id, method, @params = data });
                while (true)
                {
                    var header = new StringBuilder();
                    var one = new byte[1];
                    do
                    {
                        await output.ReadExactlyAsync(one, token);
                        header.Append((char)one[0]);
                        if (header.Length > 4096) throw new ToolException("Invalid LSP header");
                    } while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal));
                    var length = header.ToString().Split("\r\n").FirstOrDefault(h => h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                    if (length == null || !int.TryParse(length[15..], out var size) || size is < 1 or > 8000000)
                        throw new ToolException("Invalid LSP payload");
                    var body = new byte[size];
                    await output.ReadExactlyAsync(body, token);
                    var msg = JsonSerializer.Deserialize<JsonElement>(body);
                    if (!msg.TryGetProperty("id", out var rid)) continue;
                    if (msg.TryGetProperty("method", out _))
                    {
                        await Send(new { jsonrpc = "2.0", id = rid, error = new { code = -32601, message = "Unsupported" } });
                        continue;
                    }
                    if (rid.ValueKind != JsonValueKind.Number || rid.GetInt32() != id) continue;
                    if (!msg.TryGetProperty("result", out var result)) throw new ToolException("LSP request failed: " + method);
                    return result;
                }
            }
            var rootUri = new Uri(Path.TrimEndingDirectorySeparator(guard.Root) + Path.DirectorySeparatorChar).AbsoluteUri;
            await Request(1, "initialize", new { processId = Environment.ProcessId, rootUri, capabilities = new { },
                workspaceFolders = new[] { new { uri = rootUri, name = "project" } } });
            await Send(new { jsonrpc = "2.0", method = "initialized", @params = new { } });
            await Send(new { jsonrpc = "2.0", method = "textDocument/didOpen", @params = new {
                textDocument = new { doc.uri, languageId = language, version = 1, text = await File.ReadAllTextAsync(path, token) } } });
            var method = op switch { "workspaceSymbol" => "workspace/symbol", "renamePreview" => "textDocument/rename", _ => "textDocument/" + op };
            var result = await Request(2, method, parameters);
            var json = SecretMask.Mask(result.GetRawText());
            return ToolResult.Ok(json.Length > 24000 ? json[..24000] + "… (truncated)" : json);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return ToolResult.Fail("LSP timeout"); }
        catch (JsonException) { return ToolResult.Fail("Malformed LSP response"); }
        finally { if (!process.HasExited) process.Kill(true); }
    }
}
