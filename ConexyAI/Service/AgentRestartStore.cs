using ConexyAI.Contract;
using ConexyAI.Model;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;
using System.Text.Json;

namespace ConexyAI.Service;

// A restart ticket exists only while waiting for the model. Invalidate it before dispatch, never replay a tool call.
public sealed class AgentRestartStore(IDataProtectionProvider provider, ILogger<AgentRestartStore> logger)
{
    internal string Root { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ConexyAI", "agent-restart");
    private string FileFor(Guid task) => Path.Combine(Root, task.ToString("N") + ".bin");
    private IDataProtector Protector(Guid task) => provider.CreateProtector("Conexy.Restart.v1." + task.ToString("N"));
    internal sealed record Ticket(Guid User, Guid Chat, string Prompt, string Summary, DateTime Created, string? ChatKind, string? Effort);

    internal static bool Eligible(ConexyJob j) =>
        j.ModelType == ConexyModelType.ConexyCoder && !j.UseDevice && !j.UsePhone && !j.Incognito && !j.Regenerate &&
        j.GoalId == null && !j.PodDelegation && !j.Orchestra && j.GitHubToken == null && j.GitHubRepo == null &&
        j.McpServers is not { Count: > 0 } && j.Attachments is not { Count: > 0 } && j.AssistantPrefix == null &&
        j.Prompt.Length <= 32000 && j.TaskId != Guid.Empty && j.ChatId != Guid.Empty && j.UserId != Guid.Empty;

    internal bool Save(ConexyJob job, string summary)
    {
        if (!Eligible(job)) return false;
        var path = FileFor(job.TaskId);
        try
        {
            Directory.CreateDirectory(Root);
            var ticket = new Ticket(job.UserId, job.ChatId, job.Prompt, summary, DateTime.UtcNow, job.ChatKind, job.ReasoningEffort);
            var data = Protector(job.TaskId).Protect(JsonSerializer.SerializeToUtf8Bytes(ticket));
            File.WriteAllBytes(path, data);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            logger.LogWarning(ex, "Restart checkpoint unavailable for {Task}", job.TaskId);
            return false;
        }
    }

    internal Ticket? Read(Guid task)
    {
        var path = FileFor(task);
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 512000) return null;
            var ticket = JsonSerializer.Deserialize<Ticket>(Protector(task).Unprotect(File.ReadAllBytes(path)));
            return ticket?.Created > DateTime.UtcNow.AddMinutes(-30) ? ticket : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            logger.LogWarning(ex, "Invalid restart checkpoint for {Task}", task);
            return null;
        }
    }

    internal void Invalidate(Guid task)
    {
        if (!Directory.Exists(Root)) return;
        File.Delete(FileFor(task));
    }
}
