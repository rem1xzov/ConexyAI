using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Controller;

public partial class PodsController
{
    private sealed record AnswerFrame(Guid Id, string State, string? Answer);
    // This JSON is framed as SSE, not embedded in HTML. Keep the UTF-8 compact.
    private static readonly JsonSerializerOptions StreamJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Streams one owned chat/task, not the whole conversation. The persisted job is
    /// authoritative across API/worker replicas and continues after the client disconnects.
    /// </summary>
    [HttpGet("{id:guid}/messages/{work:guid}/stream")]
    public async Task<IActionResult> AnswerStream(Guid id, Guid work, Guid? thread, CancellationToken ct)
    {
        if (await Gate(ct) is { } denied) return denied;

        var message = db.PodWork.AsNoTracking().Where(m => m.PodId == id && m.Id == work && m.Thread == thread &&
            m.CallId == null && (m.Kind == "chat" || m.Kind == "task") && Mine.Any(p => p.Id == id));
        async Task<AnswerFrame?> Read(CancellationToken token) =>
            await message.Select(m => new AnswerFrame(m.Id, m.State, m.Answer)).SingleOrDefaultAsync(token);

        var current = await Read(ct);
        if (current == null) return NotFound();
        Response.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-store, no-transform";
        Response.Headers["X-Accel-Buffering"] = "no";
        HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(TimeSpan.FromSeconds(45));
        var token = lifetime.Token;
        AnswerFrame? previous = null;
        var lastSent = Environment.TickCount64;
        var unchanged = 0;
        try
        {
            while (current != null)
            {
                if (current != previous)
                {
                    var prefix = previous?.Answer ?? "";
                    var newAnswer = current.Answer ?? "";
                    // Preserve Unicode and avoid cumulative answer payloads on every frame.
                    // A reset or terminal always includes the full authoritative answer.
                    var append = current.State == "running" && previous?.State == "running" &&
                        prefix.Length > 0 && newAnswer.Length > prefix.Length &&
                        !char.IsHighSurrogate(prefix[^1]) && newAnswer.StartsWith(prefix, StringComparison.Ordinal);
                    var frame = append
                        ? JsonSerializer.Serialize(new { current.Id, current.State, offset = prefix.Length, append = newAnswer[prefix.Length..] }, StreamJson)
                        : JsonSerializer.Serialize(new { current.Id, current.State, answer = newAnswer }, StreamJson);
                    await Response.WriteAsync("data: " + frame + "\n\n", token);
                    await Response.Body.FlushAsync(token);
                    previous = current;
                    lastSent = Environment.TickCount64;
                    unchanged = 0;
                }
                else
                {
                    unchanged++;
                    if (Environment.TickCount64 - lastSent >= 10000)
                    {
                        await Response.WriteAsync(": pulse\n\n", token);
                        await Response.Body.FlushAsync(token);
                        lastSent = Environment.TickCount64;
                    }
                }

                if (current.State is not ("queued" or "running")) break;
                // Keep active replies responsive without hammering the DB for long tool calls.
                var delay = current.State == "queued" ? 850 :
                    current.Answer == null || unchanged > 4 ? 550 : 230;
                await Task.Delay(delay, token);
                current = await Read(token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // End the watch, never the job. A visible client may open a fresh snapshot.
        }
        return new EmptyResult();
    }
}
