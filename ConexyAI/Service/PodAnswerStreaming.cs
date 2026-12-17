using System.Text;
using ConexyAI.Contract;
using ConexyAI.Entity;
using ConexyAI.Model;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Service;

public sealed partial class PodAssistant
{
    private async Task<ChatMessage> StreamAnswerAsync(List<ChatMessage> messages, List<object> tools,
        IQueryable<PodWork> active, CancellationTokenSource limit, CancellationToken ct)
    {
        const ConexyModelType flash = ConexyModelType.ConexyV1Flash;
        const int max = 40000;
        const int writeMs = 240;
        var answer = new StringBuilder();
        var reasoning = new StringBuilder();
        List<LlmToolCall>? calls = null;
        string? published = null;
        var lastCheck = Environment.TickCount64;
        long lastWrite = 0;
        var receivedOutput = false;
        try
        {
            await using var stream = model.StreamChatAsync(messages, flash, tools: tools, ct: limit.Token)
                .GetAsyncEnumerator(limit.Token);
            while (true)
            {
                var move = stream.MoveNextAsync();
                bool hasNext;
                if (move.IsCompletedSuccessfully) hasNext = move.Result;
                else
                {
                    var pending = move.AsTask();
                    using var wake = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
                    while (!pending.IsCompleted)
                    {
                        var untilCheck = Math.Max(1L, 1000 - (Environment.TickCount64 - lastCheck));
                        if (await Task.WhenAny(pending, Task.Delay((int)untilCheck, wake.Token)) == pending) break;
                        if (limit.IsCancellationRequested) break;
                        if (!await active.AnyAsync(ct))
                        {
                            limit.Cancel();
                            break;
                        }
                        lastCheck = Environment.TickCount64;
                    }
                    wake.Cancel();
                    // Finish the outstanding iteration before disposing the enumerator.
                    hasNext = await pending;
                }
                if (!hasNext) break;

                var delta = stream.Current;
                if (tools.Count > 0 && delta.ToolCalls is { Count: > 0 })
                {
                    receivedOutput = true;
                    calls = delta.ToolCalls;
                }
                if (delta.Reasoning is { Length: > 0 } thought && reasoning.Length < max)
                    reasoning.Append(thought.AsSpan(0, Math.Min(max - reasoning.Length, thought.Length)));
                if (string.IsNullOrEmpty(delta.Content) || answer.Length >= max)
                {
                    if (Environment.TickCount64 - lastCheck >= 1000)
                    {
                        if (!await active.AnyAsync(ct)) limit.Cancel();
                        limit.Token.ThrowIfCancellationRequested();
                        lastCheck = Environment.TickCount64;
                    }
                    continue;
                }

                receivedOutput = true;
                var text = delta.Content;
                answer.Append(text.AsSpan(0, Math.Min(max - answer.Length, text.Length)));
                var now = Environment.TickCount64;
                if (now - lastWrite < writeMs || calls != null) continue;
                var preview = TextSanitizer.Clean(answer.ToString()).TrimStart();
                if (preview.Length == 0 || preview == published)
                {
                    if (now - lastCheck >= 1000)
                    {
                        if (!await active.AnyAsync(ct)) limit.Cancel();
                        limit.Token.ThrowIfCancellationRequested();
                        lastCheck = now;
                    }
                    continue;
                }
                if (await active.ExecuteUpdateAsync(s => s.SetProperty(m => m.Answer, preview), ct) == 0)
                {
                    limit.Cancel();
                    limit.Token.ThrowIfCancellationRequested();
                }
                lastCheck = lastWrite = now;
                published = preview;
            }
        }
        catch (Exception ex) when (!receivedOutput && !limit.IsCancellationRequested && !ct.IsCancellationRequested &&
            ex is HttpRequestException or IOException or InvalidOperationException or SafeUserFacingException)
        {
            // Mirror ordinary chat: compatibility fallback only before a visible answer or tool call.
            return (await SendAsync(flash, messages, tools, active, limit, ct)).Message;
        }

        limit.Token.ThrowIfCancellationRequested();
        if (!receivedOutput) return (await SendAsync(flash, messages, tools, active, limit, ct)).Message;
        if (calls != null && published != null &&
            await active.ExecuteUpdateAsync(s => s.SetProperty(m => m.Answer, (string?)null), ct) == 0)
        {
            limit.Cancel();
            limit.Token.ThrowIfCancellationRequested();
        }
        // Only assistant content has been persisted/streamed; tool calls and reasoning stay private.
        return new ChatMessage("assistant", answer.Length == 0 ? null : TextSanitizer.Clean(answer.ToString()), calls,
            ReasoningContent: reasoning.Length == 0 ? null : reasoning.ToString());
    }
}
