namespace ConexyAI.Service.Phone;

// Legacy Android builds may post decisions from previously delivered notification cards.
// Such a decision cannot add a widget, control a phone, or approve any PC action.
public enum PhoneDecisionResult { Applied, AlreadyResolved, NotFound }

public interface IPhoneApprovalService
{
    Task<PhoneDecisionResult> DecideAsync(Guid userId, Guid actionId, bool approved, CancellationToken ct);
    Task<string?> AskQuestionAsync(Guid userId, Guid taskId, string? question, string[]? options, CancellationToken ct);
    bool AnswerQuestion(Guid userId, Guid requestId, string? answer);
}

public sealed class PhoneApprovalService(IUserQuestionService questions) : IPhoneApprovalService
{
    public Task<PhoneDecisionResult> DecideAsync(Guid userId, Guid actionId, bool approved, CancellationToken ct) =>
        Task.FromResult(PhoneDecisionResult.NotFound);

    public Task<string?> AskQuestionAsync(Guid userId, Guid taskId, string? question, string[]? options, CancellationToken ct) =>
        questions.AskAsync(userId, taskId, question, options, ct);

    public bool AnswerQuestion(Guid userId, Guid requestId, string? answer) =>
        questions.Answer(userId, requestId, answer);
}
