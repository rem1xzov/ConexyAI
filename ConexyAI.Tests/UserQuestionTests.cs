using System.Runtime.CompilerServices;
using System.Text.Json;
using ConexyAI.Service;
using ConexyAI.Shared.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

// USER_QUESTIONS: добавлено 2026-12-15 — общий стор вопросов ask_user: карточка в вебе, ответ владельца,
// переотправка после reconnect и таймаут. Раньше вопрос жил только в телефоне/ПК и в чате не появлялся.
internal static class UserQuestionTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("questions: ask broadcasts the card and waits for the owner's answer", AskAnswerAsync);
        TestRegistry.Add("questions: a stranger cannot answer and a timeout returns null", GuardsAsync);
    }

    private static async Task AskAnswerAsync()
    {
        var hub = new RecordingHubContext();
        var service = new UserQuestionService(hub, NullLogger<UserQuestionService>.Instance);
        var user = Guid.NewGuid();
        var task = Guid.NewGuid();

        var ask = service.AskAsync(user, task, "Какой стек?", new[] { "React", "Vue" }, CancellationToken.None);
        for (var i = 0; i < 200 && !hub.Sent.Any(s => s.Method == HubEvents.OnDeviceQuestion); i++)
            await Task.Delay(10);
        var sent = hub.Sent.FirstOrDefault(s => s.Method == HubEvents.OnDeviceQuestion);
        Assert(sent.Method == HubEvents.OnDeviceQuestion, "the question card must be broadcast");

        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(sent.Args[0]));
        var requestId = payload.RootElement.GetProperty("requestId").GetGuid();
        Assert(payload.RootElement.GetProperty("question").GetString() == "Какой стек?", "question text reaches the card");
        Assert(payload.RootElement.GetProperty("options").GetArrayLength() == 2, "options reach the card");
        Assert(payload.RootElement.GetProperty("taskId").GetGuid() == task, "card is scoped to its task");
        Assert(service.PendingFor(task).Count == 1, "pending question is replayable after reconnect");

        Assert(!service.Answer(Guid.NewGuid(), requestId, "чужой ответ"), "a stranger cannot answer");
        Assert(service.Answer(user, requestId, "React"), "the owner answers");
        Assert(await ask == "React", "the answer reaches the waiting agent");
        Assert(service.PendingFor(task).Count == 0, "an answered question leaves the replay list");
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static async Task GuardsAsync()
    {
        var hub = new RecordingHubContext();
        var service = new UserQuestionService(hub, NullLogger<UserQuestionService>.Instance, TimeSpan.FromMilliseconds(150));
        var task = Guid.NewGuid();
        var answer = await service.AskAsync(Guid.NewGuid(), task, "вопрос", null, CancellationToken.None);
        Assert(answer is null, "no answer in time is null, not a hang");
        Assert(service.PendingFor(task).Count == 0, "an expired question leaves the replay list");
    }
}
