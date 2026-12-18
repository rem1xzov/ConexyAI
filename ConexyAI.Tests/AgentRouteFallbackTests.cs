using System.Runtime.CompilerServices;
using System.Text.Json;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.Model;
using ConexyAI.Service;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

internal static class AgentRouteFallbackTests
{
    [ModuleInitializer]
    internal static void Register() =>
        TestRegistry.Add("llm routes: a failed stream preserves the device transport and effective tool contract", Verify);

    private sealed class NoNetwork : HttpMessageHandler
    {
        public int Attempts;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            Attempts++;
            throw new InvalidOperationException("No HTTP call is permitted in this fixture.");
        }
    }

    private static async Task Verify()
    {
        var dir = AgentCapabilityTests.CreateTempRoot();
        try
        {
            var handler = new NoNetwork();
            using var http = new HttpClient(handler);
            var options = Options.Create(new AiUpstreamOptions());
            var hub = new RecordingHubContext();
            var client = new ConexyLlmClient(http, NullLogger<ConexyLlmClient>.Instance, options, hub, new LlmRouteResolver(options));
            var (runner, job, _) = AgentCapabilityTests.CreateRunner(dir, client, hub, prompt: "Прочитай файл проекта.");
            var worker = new AgentIdentity("tester", "tester", []);
            var sent = new List<JsonElement>();
            bool failNext = false;
            const string response = """{"choices":[{"message":{"role":"assistant","content":"Привет."},"finish_reason":"stop"}],"usage":{"total_tokens":6}}""";
            var device = new LlmRoute("fixture", "device://local", "", "fixture-model", Local:true,
                SupportsToolCalls:true, MaxTokens:128, RawTransport:(body, _) =>
                {
                    using var json = JsonDocument.Parse(body);
                    sent.Add(json.RootElement.Clone());
                    if (failNext) { failNext = false; throw new InvalidOperationException("fixture-private-diagnostic"); }
                    return Task.FromResult(response);
                });
            var ct = AgentCapabilityTests.Guard();
            List<ChatMessage> messages = [new("user","Скажи привет.")];
            await runner.RunWorkerAsync(job, worker, "Прочитай файл проекта.", ct, localModel:true, routeOverride:device);
            TestRegistry.Assert(sent.Count > 0 && sent[0].TryGetProperty("tools", out var enabled) && enabled.GetArrayLength() > 0,
                "positive control: an ordinary local coding turn has a nonempty tool schema");

            sent.Clear();
            failNext = true;
            var final = await runner.StreamAgentTurnAsync(job.TaskId, messages, ct, disableTools:true, route:device);
            TestRegistry.Assert(final.Message.Text == "Привет." && sent.Count == 2 && final.TotalTokens == 6,
                "a first-chunk failure retries one plain completion through the very same device");
            TestRegistry.Assert(sent[0].GetProperty("stream").GetBoolean() && !sent[1].TryGetProperty("stream", out _)
                && sent.All(j => j.GetProperty("model").GetString() == "fixture-model" && !j.TryGetProperty("tools",out _)
                    && !j.TryGetProperty("tool_choice",out _)),
                "neither the model nor the disabled-tool contract may change in a retry");
            TestRegistry.Assert(!hub.Sent.SelectMany(m=>m.Args).OfType<string>().Any(t=>t.Contains("fixture-private-diagnostic")),
                "raw provider exception details are not broadcast");

            var textOnly = device with { SupportsToolCalls = false };
            sent.Clear();
            List<object> requestedTools = [new { type = "function", function = new { name = "read" } }];
            await foreach (var _ in client.StreamChatAsync(messages, ConexyModelType.ConexyCoder, tools:requestedTools, route:textOnly, ct:ct)) { }
            await client.SendChatAsync(ConexyModelType.ConexyCoder, messages, requestedTools, route:textOnly, ct:ct);
            TestRegistry.Assert(sent.Count == 2 && sent.All(j => !j.TryGetProperty("tools",out _) && !j.TryGetProperty("tool_choice",out _)),
                "streaming and plain requests to a text-only route never advertise tools");

            int offlineAttempts = 0;
            var offlineDevice = device with { RawTransport = (_, _) =>
            {
                offlineAttempts++;
                throw new SafeUserFacingException("Тестовое устройство отключено.");
            }};
            bool reportedOffline = false;
            try { await runner.StreamAgentTurnAsync(job.TaskId, messages, ct, route:offlineDevice); }
            catch (SafeUserFacingException) { reportedOffline = true; }
            TestRegistry.Assert(reportedOffline && offlineAttempts == 2 && handler.Attempts == 0,
                "if both attempts fail, the device error propagates and no HTTP transport is tried");

            sent.Clear();
            bool failedClosed = false;
            try { await runner.RunWorkerAsync(job, worker, "Привет.", ct, localModel:true); }
            catch (SafeUserFacingException) { failedClosed = true; }
            TestRegistry.Assert(failedClosed && sent.Count == 0 && handler.Attempts == 0,
                "a missing explicitly requested local route must fail without any HTTP request");
        }
        finally { AgentCapabilityTests.DeleteDir(dir); }
    }
}
