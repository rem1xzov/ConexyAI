using System.Collections.Concurrent;
using ConexyAI.Hub;
using Microsoft.AspNetCore.SignalR;

namespace ConexyAI.Service;

// USER_QUESTIONS: добавлено 2026-12-15 — единый серверный стор вопросов агента (ask_user).
// Раньше вопрос жил только в телефоне (PhoneApprovalService) и на ПК (DeviceRemoteInteractionService),
// поэтому в чате flash/pro и в серверной песочнице инструмент не предлагался и карточка вопроса
// не появлялась нигде. Теперь любой серверный прогон спрашивает через этот сервис; телефон и ПК
// сохраняют свои каналы доставки, но карточка в вебе и ответ — одни и те же
// (OnDeviceQuestion / AnswerDeviceQuestion). Ожидающие вопросы переживают reconnect: хаб переотправляет
// их при JoinTask, иначе перезагрузка страницы теряла карточку навсегда.
public sealed record PendingUserQuestion(Guid RequestId, Guid UserId, Guid TaskId, string Question, string[] Options);

public interface IUserQuestionService
{
    /// <summary>Показывает вопрос в вебе/приложении и ждёт ответ человека. Null — таймаут или отмена.</summary>
    Task<string?> AskAsync(Guid userId, Guid taskId, string? question, string[]? options, CancellationToken ct);

    /// <summary>Ответ из веба. False — вопроса нет или он чужой.</summary>
    bool Answer(Guid userId, Guid requestId, string? answer);

    /// <summary>Неотвеченные вопросы задачи — для переотправки после reconnect/перезагрузки.</summary>
    IReadOnlyList<PendingUserQuestion> PendingFor(Guid taskId);
}

public sealed class UserQuestionService : IUserQuestionService
{
    public static readonly TimeSpan DefaultQuestionTimeout = TimeSpan.FromMinutes(30);
    private const int MaxOptions = 10;
    private const int MaxOptionChars = 200;
    private const int MaxQuestionChars = 4_000;
    private const int MaxAnswerChars = 4_000;

    private sealed record Pending(Guid RequestId, Guid UserId, Guid TaskId, string Question, string[] Options, TaskCompletionSource<string?> Answer);

    private readonly ConcurrentDictionary<Guid, Pending> _questions = new();
    private readonly IHubContext<ConexyHub> _hub;
    private readonly ILogger<UserQuestionService> _logger;
    private readonly TimeSpan _timeout;

    public UserQuestionService(
        IHubContext<ConexyHub> hub,
        ILogger<UserQuestionService> logger,
        TimeSpan? questionTimeout = null)
    {
        _hub = hub;
        _logger = logger;
        _timeout = questionTimeout ?? DefaultQuestionTimeout;
    }

    public async Task<string?> AskAsync(Guid userId, Guid taskId, string? question, string[]? options, CancellationToken ct)
    {
        var requestId = Guid.NewGuid();
        var cleanQuestion = Limit(question, MaxQuestionChars);
        var cleanOptions = (options ?? Array.Empty<string>())
            .Where(o => !string.IsNullOrWhiteSpace(o))
            .Take(MaxOptions)
            .Select(o => Limit(o, MaxOptionChars))
            .ToArray();
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _questions[requestId] = new Pending(requestId, userId, taskId, cleanQuestion, cleanOptions, tcs);
        try
        {
            await SendStatusAsync(taskId, "Жду вашего ответа…");
            // scopeId навешивает ScopeTaggingHubContext: карточка попадает в пузырь своего хода.
            await _hub.Clients.Group($"task_{taskId}").SendAsync(HubEvents.OnDeviceQuestion, new
            {
                requestId,
                taskId,
                question = cleanQuestion,
                options = cleanOptions,
            }, ct);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_timeout);
            await using var registration = timeout.Token.Register(() => tcs.TrySetResult(null));
            return await tcs.Task;
        }
        finally
        {
            _questions.TryRemove(requestId, out _);
        }
    }

    public bool Answer(Guid userId, Guid requestId, string? answer)
    {
        if (!_questions.TryGetValue(requestId, out var q) || q.UserId != userId)
            return false;
        return _questions.TryRemove(new KeyValuePair<Guid, Pending>(requestId, q))
               && q.Answer.TrySetResult(answer is null ? null : Limit(answer, MaxAnswerChars));
    }

    public IReadOnlyList<PendingUserQuestion> PendingFor(Guid taskId) =>
        _questions.Values
            .Where(q => q.TaskId == taskId)
            .Select(q => new PendingUserQuestion(q.RequestId, q.UserId, q.TaskId, q.Question, q.Options))
            .ToList();

    private async Task SendStatusAsync(Guid taskId, string label)
    {
        try
        {
            await _hub.Clients.Group($"task_{taskId}").SendAsync(HubEvents.OnAgentStatus, new { stage = "executing", label }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not send question status for task {TaskId}.", taskId);
        }
    }

    private static string Limit(string? value, int max)
    {
        var v = (value ?? string.Empty).Replace("\0", string.Empty);
        return v.Length <= max ? v : v[..max];
    }
}
