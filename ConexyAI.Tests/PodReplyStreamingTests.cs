using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ConexyAI.Contract;
using ConexyAI.Controller;
using ConexyAI.DbContext;
using ConexyAI.Model;
using ConexyAI.Service;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

internal static partial class PodTests
{
    private sealed class ReplyModel : IConexyLlmClient
    {
        public readonly TaskCompletionSource More = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Fallbacks;
        public Task<LlmChatResult> SendChatAsync(ConexyModelType modelType, List<ChatMessage> messages,
            List<object> tools, string? reasoningEffort = null, Guid? taskId = null, CancellationToken ct = default,
            LlmRoute? route = null)
        {
            Fallbacks++;
            throw new InvalidOperationException("valid stream should not call fallback");
        }

        public async IAsyncEnumerable<StreamDelta> StreamChatAsync(List<ChatMessage> messages, ConexyModelType modelType,
            string? reasoningEffort = null, List<object>? tools = null, string? toolChoice = null, Guid? taskId = null,
            [EnumeratorCancellation] CancellationToken ct = default, LlmRoute? route = null)
        {
            yield return new(Reasoning: "private reasoning, never sent");
            yield return new(Content: "Первый ");
            await More.Task.WaitAsync(ct);
            yield return new(Content: "ответ 🚀");
            await Finish.Task.WaitAsync(ct);
            yield return new(Content: ".", FinishReason: "stop");
        }
    }

    private sealed class StreamCapture : MemoryStream
    {
        public readonly Channel<string> Segments = Channel.CreateUnbounded<string>();

        public override void Write(byte[] buffer, int offset, int count) =>
            Segments.Writer.TryWrite(Encoding.UTF8.GetString(buffer, offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) =>
            Segments.Writer.TryWrite(Encoding.UTF8.GetString(buffer));
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public async Task<JsonElement> Frame(CancellationToken ct)
        {
            var text = new StringBuilder();
            while (true)
            {
                text.Append(await Segments.Reader.ReadAsync(ct));
                var contents = text.ToString();
                if (contents.StartsWith("data: ") && contents.EndsWith("\n\n"))
                    return JsonSerializer.Deserialize<JsonElement>(contents[6..]);
            }
        }
    }

    public static async Task ReplyStreaming()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = lifetime.Token;
        var cs = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PODS_TEST_PG")!)
            { Database = "podreply_" + Guid.NewGuid().ToString("N") };
        var options = new DbContextOptionsBuilder<DbConexy>().UseNpgsql(cs.ConnectionString).Options;
        await using var db = new DbConexy(options);
        await using var workerDb = new DbConexy(options);
        await using var watchDb = new DbConexy(options);
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var thread = Guid.NewGuid();
        var model = new ReplyModel();
        var assistant = new PodAssistant(workerDb, model, null, new Push(), MakeSources(workerDb, new Google()));
        static void Check(bool success, string step)
        {
            if (!success) throw new Exception(step);
        }

        PodsController Api(DbConexy context, Guid user) => new(context)
        {
            ControllerContext = new()
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.ToString())], "test")),
                }
            }
        };

        Task<bool>? job = null;
        Task<IActionResult>? watch = null;
        try
        {
            await db.Database.MigrateAsync(ct);
            await AddUser(db, owner, SubscriptionTier.Max);
            await AddUser(db, other, SubscriptionTier.Max);
            var api = Api(db, owner);
            var pod = (Guid)((OkObjectResult)await api.Personal(new("Stream", 0), ct)).Value!;
            var request = Guid.NewGuid();
            Check(await api.Send(pod, new(request, "Ответь в чате", Thread: thread), ct) is AcceptedResult, "queued");
            var work = await db.PodWork.Where(m => m.PodId == pod && m.Request == request).Select(m => m.Id).SingleAsync(ct);
            Check(await Api(db, other).AnswerStream(pod, work, thread, ct) is NotFoundResult &&
                await api.AnswerStream(pod, work, null, ct) is NotFoundResult, "owner and matching temporary thread");

            job = assistant.Process(ct);
            while (!await db.PodWork.AnyAsync(m => m.Id == work && m.State == "running" && m.Answer == "Первый ", ct))
                await Task.Delay(20, ct);
            await using var capture = new StreamCapture();
            var stream = Api(watchDb, owner);
            stream.Response.Body = capture;
            watch = stream.AnswerStream(pod, work, thread, ct);
            var first = await capture.Frame(ct);
            Check(first.GetProperty("state").GetString() == "running" &&
                first.GetProperty("answer").GetString() == "Первый ", "initial persisted prefix");
            await Task.Delay(300, ct);
            model.More.SetResult();
            var more = await capture.Frame(ct);
            Check(more.GetProperty("append").GetString() == "ответ 🚀" &&
                more.GetProperty("offset").GetInt32() == "Первый ".Length && !more.TryGetProperty("answer", out _),
                "send suffix and offset, not a copy of the entire answer");
            model.Finish.SetResult();
            var final = await capture.Frame(ct);
            Check(final.GetProperty("state").GetString() == "done" &&
                final.GetProperty("answer").GetString() == "Первый ответ 🚀.", "single authoritative final, no reasoning");
            Check(await watch is EmptyResult && await job && model.Fallbacks == 0 &&
                await db.PodWork.AnyAsync(m => m.Id == work && m.Answer == "Первый ответ 🚀." && m.State == "done", ct),
                "watch ends, ordinary conversation keeps durable answer");
        }
        finally
        {
            await lifetime.CancelAsync();
            if (watch != null) try { await watch; } catch (OperationCanceledException) { }
            if (job != null) try { await job; } catch (OperationCanceledException) { }
            await db.Database.EnsureDeletedAsync();
        }
    }
}
