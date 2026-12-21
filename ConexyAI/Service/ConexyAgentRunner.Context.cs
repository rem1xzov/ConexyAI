using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ConexyAI.Configuration;
using ConexyAI.Contract;
using ConexyAI.Hub;
using ConexyAI.Model;
using ConexyAI.Repository;
using ConexyAI.Service.Device;
using ConexyAI.Service.Office;
using ConexyAI.Service.Prompts;
using ConexyAI.Service.Web;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace ConexyAI.Service;

public partial class ConexyAgentRunner
{
    private async Task CompactLongRunAsync(List<ChatMessage> messages, int runStart, Guid taskId, IClientProxy group, CancellationToken ct)
    {
        var threshold = AgentHistoryCompactor.PressureThreshold(_contextWindowTokens, _contextReservedTokens);
        if (Math.Max(TokenMeter.Estimate(messages), AgentHistoryCompactor.Size(messages) / TokenMeter.CharsPerToken) < threshold ||
            AgentHistoryCompactor.FindRange(messages, runStart, 0) is not { } range)
            return;

        var before = AgentHistoryCompactor.Size(messages);
        await group.SendAsync(HubEvents.OnLog, "[Compact] История прогона большая — сжимаю старые шаги в пересказ.", ct);
        await SendAgentStatusAsync(taskId, "thinking", "Сжимаю историю работы...", ct: ct);
        try
        {
            var request = new List<ChatMessage>
            {
                new("system", AgentHistoryCompactor.Instruction),
                new("user", AgentHistoryCompactor.Transcript(messages, range.Start, range.End)),
            };
            var response = await _llmClient.SendChatAsync(_job.ModelType, request, new List<object>(), _job.ReasoningEffort, _job.TaskId, ct);
            await _subscriptionService.RecordAgentTokensAsync(_job.UserId, _job.ModelType,
                response.Usage ?? new LlmTokenUsage(UncachedInput: response.TotalTokens), ct);
            var summary = response.Message.Text;
            if (string.IsNullOrWhiteSpace(summary) || summary.Length >= AgentHistoryCompactor.Size(messages.GetRange(range.Start, range.End - range.Start)))
                return;
            AgentHistoryCompactor.Apply(messages, range.Start, range.End, summary);
            _logger.LogInformation("Agent history compacted: {Before} -> {After} chars, {Removed} messages. task={TaskId}",
                before, AgentHistoryCompactor.Size(messages), range.End - range.Start, taskId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Agent history compaction failed; continuing without it. task={TaskId}", taskId);
        }
    }
}
