using System.Runtime.CompilerServices;
using ConexyAI.Contract;
using ConexyAI.Model;
using ConexyAI.Service;
using ConexyAI.Service.Device;

// TURN_ANSWER: добавлено 2026-11-30 — регрессия на продовый баг «модель написала ответ → гейт отправил
// на доработку → финальный ход пуст → пользователь видит только “Изменения не проверены” + Change
// Summary, а сам ответ исчез». Проверяем архитектуру ответа хода:
//   * последний непустой текст-кандидат сохраняется через гейты;
//   * пустой финальный ход не считается готовым ответом: один возврат, затем финализация с черновиком;
//   * приписки и Change Summary ДОПИСЫВАЮТСЯ к ответу, а не заменяют его;
//   * приписки попадают в сохранённый ответ ровно один раз;
//   * сохранённый OnCompleted-ответ продолжает уже показанный поток (контракт ленты);
//   * изменённый .docx описан как документ, а не только «Бинарный файл».
internal static class TurnAnswerTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("turn answer: a gate push-back and an empty finish keep the drafted answer", DraftSurvivesGateAndEmptyFinishAsync);
        TestRegistry.Add("turn answer: a draft from a tool-call step survives an empty finish with changed files", DraftFromToolStepSurvivesEmptyFinishAsync);
        TestRegistry.Add("turn answer: an empty finish retries the model once and then keeps the draft", EmptyFinishIsRetriedOnceAsync);
        TestRegistry.Add("turn answer: gate notes are appended to the answer exactly once", NotesAppendedOnceAsync);
        TestRegistry.Add("turn answer: a normal dialog answer is returned unchanged", NormalAnswerUnchangedAsync);
        TestRegistry.Add("turn answer: a changed .docx is reported as a document, not only 'Бинарный файл'", DocumentReportAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static int CountOf(string text, string fragment)
    {
        var count = 0;
        for (var i = text.IndexOf(fragment, StringComparison.Ordinal); i >= 0; i = text.IndexOf(fragment, i + fragment.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    /// <summary>Всё, что раннер отправил в чат как OnContentToken — то, что пользователь видел в потоке.</summary>
    private static string StreamedText(RecordingHubContext hub) =>
        string.Concat(hub.Sent
            .Where(m => m.Method == HubEvents.OnContentToken)
            .Select(m => m.Args.Length > 0 ? m.Args[0] as string ?? string.Empty : string.Empty));

    private const string ResumeDraft =
        "Резюме Кравцова: Fullstack/ML инженер, 6 лет опыта. Python, TypeScript, MLOps, Kubernetes.";

    // (a) Ход 1 — правка файла; ход 2 — модель пишет ответ, гейт Definition of Done отправляет на
    // доработку; ход 3 — пустой; после EMPTY_ANSWER-возврата ход 4 снова пуст. Итог обязан содержать
    // текст хода 2 + приписку о проверке + Change Summary, а не одни приписки.
    private static async Task DraftSurvivesGateAndEmptyFinishAsync()
    {
        var root = AgentCapabilityTests.CreateTempRoot();
        try
        {
            var hub = new RecordingHubContext();
            var llm = new TurnScriptLlm(
                AgentCapabilityTests.Turn(AgentCapabilityTests.Call("w1", "file_write", "{\"path\":\"resume.docx\",\"content\":\"x\"}")),
                AgentCapabilityTests.Text(ResumeDraft),
                AgentCapabilityTests.Text(""),
                AgentCapabilityTests.Text(""));
            var (runner, job, context) = AgentCapabilityTests.CreateRunner(root, llm, hub);

            var result = await runner.RunLoopAsync(job, context, AgentCapabilityTests.Guard());

            Assert(llm.Requests.Count == 4,
                $"file step + draft + empty finish + retried empty finish, was {llm.Requests.Count}");
            Assert(result.StartsWith(ResumeDraft, StringComparison.Ordinal),
                $"the drafted answer must open the final answer, got '{result}'");
            Assert(!result.StartsWith("=== Change Summary ===", StringComparison.Ordinal) &&
                   !result.StartsWith("---", StringComparison.Ordinal),
                $"the answer must never be notes + Change Summary alone, got '{result}'");
            Assert(result.Contains("Изменения не проверены", StringComparison.Ordinal),
                $"the system 'not verified' note still has to be there, got '{result}'");
            Assert(result.Contains("=== Change Summary ===", StringComparison.Ordinal) &&
                   result.Contains("resume.docx", StringComparison.Ordinal),
                $"the changed file is listed after the answer, got '{result}'");
            Assert(result.IndexOf(ResumeDraft, StringComparison.Ordinal) <
                   result.IndexOf("Изменения не проверены", StringComparison.Ordinal) &&
                   result.IndexOf("Изменения не проверены", StringComparison.Ordinal) <
                   result.IndexOf("=== Change Summary ===", StringComparison.Ordinal),
                $"order must be answer, notes, Change Summary; got '{result}'");
            Assert(CountOf(result, "Изменения не проверены") == 1,
                $"the verification note must be appended exactly once, got '{result}'");
            Assert(!result.Replace("\r\n", "\n").Contains("\n\n\n", StringComparison.Ordinal),
                $"answer, notes and the summary are separated by single blank lines, got '{result}'");

            // CONTRACT: сохранённый ответ продолжает поток, поэтому лента не должна переписать текст.
            var streamed = StreamedText(hub).Replace("\r\n", "\n");
            Assert(streamed.Length > 0 && result.Replace("\r\n", "\n").StartsWith(streamed, StringComparison.Ordinal),
                $"the stored answer must extend the streamed text, streamed '{streamed}' vs final '{result}'");
            Assert(CountOf(streamed, ResumeDraft) == 1,
                $"the draft must be streamed once, got '{streamed}'");
        }
        finally
        {
            AgentCapabilityTests.DeleteDir(root);
        }
    }

    // (b) Ответ написан в ходе С ВЫЗОВОМ инструмента (так работает десктопный Coder: текст рядом с
    // созданием файла), затем ход заканчивается пустым. Черновик обязан пережить пустой финал и попасть
    // в сохранённый ответ вместе с Change Summary, а не замениться на «Готово».
    private static async Task DraftFromToolStepSurvivesEmptyFinishAsync()
    {
        var root = AgentCapabilityTests.CreateTempRoot();
        try
        {
            var hub = new RecordingHubContext();
            var llm = new TurnScriptLlm(
                AgentCapabilityTests.TurnWithText(ResumeDraft,
                    AgentCapabilityTests.Call("doc", "file_write", "{\"path\":\"resume_Kravtsov_Fullstack_ML.docx\",\"content\":\"x\"}")),
                AgentCapabilityTests.Text(""),
                AgentCapabilityTests.Text(""),
                AgentCapabilityTests.Text(""));
            var (runner, job, context) = AgentCapabilityTests.CreateRunner(root, llm, hub);

            var result = await runner.RunLoopAsync(job, context, AgentCapabilityTests.Guard());

            Assert(result.Contains(ResumeDraft, StringComparison.Ordinal),
                $"the text produced next to the tool call must survive an empty finish, got '{result}'");
            Assert(result.Contains("=== Change Summary ===", StringComparison.Ordinal) &&
                   result.Contains("resume_Kravtsov_Fullstack_ML.docx", StringComparison.Ordinal),
                $"the changed document must be listed after the answer, got '{result}'");
            Assert(!result.StartsWith("Готово.", StringComparison.Ordinal),
                $"a generic 'done' must not replace the drafted answer, got '{result}'");
        }
        finally
        {
            AgentCapabilityTests.DeleteDir(root);
        }
    }

    // EMPTY_ANSWER: пустой финальный ход — не ответ. Система один раз просит текст (короткая подсказка),
    // и только после второго пустого хода финализирует с черновиком. Подсказка не дублируется.
    private static async Task EmptyFinishIsRetriedOnceAsync()
    {
        var root = AgentCapabilityTests.CreateTempRoot();
        try
        {
            var llm = new TurnScriptLlm(
                AgentCapabilityTests.Turn(AgentCapabilityTests.Call("w1", "file_write", "{\"path\":\"a.txt\",\"content\":\"x\"}")),
                AgentCapabilityTests.Text(ResumeDraft),
                AgentCapabilityTests.Text(""),
                AgentCapabilityTests.Text(""));
            var hub = new RecordingHubContext();
            var (runner, job, context) = AgentCapabilityTests.CreateRunner(root, llm, hub);

            var result = await runner.RunLoopAsync(job, context, AgentCapabilityTests.Guard());

            Assert(llm.Requests.Count == 4, $"exactly one empty-answer retry, requests={llm.Requests.Count}");
            var third = llm.Requests[2];
            var fourth = llm.Requests[3];
            Assert(third.All(m => !(m.Text ?? string.Empty).Contains("[Answer Missing]", StringComparison.Ordinal)),
                "the empty finish is not known yet when the third request is built");
            Assert(fourth.Count(m => (m.Text ?? string.Empty).Contains("[Answer Missing]", StringComparison.Ordinal)) == 1,
                "the model must be asked for the missing answer exactly once");
            Assert(result.StartsWith(ResumeDraft, StringComparison.Ordinal),
                $"after the retry the preserved draft is the answer, got '{result}'");
        }
        finally
        {
            AgentCapabilityTests.DeleteDir(root);
        }
    }

    // NOTES: несколько системных приписок (не проверено + не подтверждённое утверждение) дописываются
    // к ответу по одной, в порядке «ответ → приписки → Change Summary».
    private static async Task NotesAppendedOnceAsync()
    {
        var root = AgentCapabilityTests.CreateTempRoot();
        try
        {
            const string answer = "Готово: всё работает, файл a.txt создан.";
            var llm = new TurnScriptLlm(
                AgentCapabilityTests.Turn(AgentCapabilityTests.Call("w1", "file_write", "{\"path\":\"a.txt\",\"content\":\"x\"}")),
                AgentCapabilityTests.Text(answer),
                AgentCapabilityTests.Text(answer),
                AgentCapabilityTests.Text(answer));
            var hub = new RecordingHubContext();
            var (runner, job, context) = AgentCapabilityTests.CreateRunner(root, llm, hub);

            var result = await runner.RunLoopAsync(job, context, AgentCapabilityTests.Guard());

            Assert(CountOf(result, "Изменения не проверены") == 1,
                $"the 'not verified' note must appear once, got '{result}'");
            Assert(CountOf(result, "утверждение не подтверждено") == 1,
                $"the 'unverified claim' note must appear once, got '{result}'");
            Assert(result.Contains("=== Change Summary ===", StringComparison.Ordinal) &&
                   result.Contains("a.txt", StringComparison.Ordinal),
                $"the summary follows the notes, got '{result}'");
            Assert(result.IndexOf(answer, StringComparison.Ordinal) <
                   result.IndexOf("Изменения не проверены", StringComparison.Ordinal),
                $"the answer stays above the notes, got '{result}'");
        }
        finally
        {
            AgentCapabilityTests.DeleteDir(root);
        }
    }

    // Обычный ответ без правок: ни гейтов, ни приписок, ни Change Summary — ровно текст модели.
    private static async Task NormalAnswerUnchangedAsync()
    {
        var root = AgentCapabilityTests.CreateTempRoot();
        try
        {
            const string answer = "Простой ответ без правок.";
            var llm = new TurnScriptLlm(AgentCapabilityTests.Text(answer));
            var hub = new RecordingHubContext();
            var (runner, job, context) = AgentCapabilityTests.CreateRunner(root, llm, hub, prompt: "Расскажи о проекте");

            var result = await runner.RunLoopAsync(job, context, AgentCapabilityTests.Guard());

            Assert(llm.Requests.Count == 1, $"a single answer turn, was {llm.Requests.Count}");
            Assert(result == answer, $"a normal answer must be returned unchanged, got '{result}'");
            Assert(!result.Contains("Change Summary", StringComparison.Ordinal), "no summary without changes");
        }
        finally
        {
            AgentCapabilityTests.DeleteDir(root);
        }
    }

    // OFFICE_FORMATS / BINARY_DOCUMENT_REPORT: .docx — бинарный файл, но в сохранённом ответе он должен
    // читаться как изменённый документ, а не как безымянный «Бинарный файл». Содержимое резюме, если оно
    // есть в ответе, обязано остаться.
    private static Task DocumentReportAsync()
    {
        const string document = "resume_Kravtsov_Fullstack_ML.docx";

        var report = ConexyAgentRunner.BuildFinalReport(
            "Резюме готово: Fullstack/ML инженер, 6 лет опыта.", new[] { document });
        Assert(report.StartsWith("Резюме готово", StringComparison.Ordinal),
            $"the user-facing resume content must survive the report, got '{report}'");
        Assert(report.Contains(document, StringComparison.Ordinal), $"the document is listed, got '{report}'");
        Assert(!report.Contains(DeviceTurnDiff.BinaryPlaceholder, StringComparison.Ordinal),
            $"the report must not be reduced to a binary placeholder, got '{report}'");

        var block = DeviceTurnDiff.BuildStoredSummary(new[]
        {
            new DeviceTurnDiff.FileDiff(document, "added", DeviceTurnDiff.BinaryPlaceholder),
        });
        Assert(block.Contains(document, StringComparison.Ordinal), $"the stored block names the file, got '{block}'");
        Assert(block.Contains("Word", StringComparison.Ordinal),
            $"a .docx must be reported as a Word document, got '{block}'");
        Assert(!block.Contains("```", StringComparison.Ordinal) &&
               !block.Contains(DeviceTurnDiff.BinaryPlaceholder + "\n", StringComparison.Ordinal),
            $"the bare 'Бинарный файл' patch body must be replaced by a short line, got '{block}'");

        var plainBinary = DeviceTurnDiff.BuildStoredSummary(new[]
        {
            new DeviceTurnDiff.FileDiff("setup.exe", "modified", DeviceTurnDiff.BinaryPlaceholder),
        });
        Assert(plainBinary.Contains("setup.exe", StringComparison.Ordinal) &&
               plainBinary.Contains("бинарный файл", StringComparison.Ordinal),
            $"a non-document binary keeps a readable explanation, got '{plainBinary}'");
        return Task.CompletedTask;
    }

    /// <summary>
    /// TURN_ANSWER: сценарная модель. Один ход может нести и текст, и вызовы инструментов (именно так
    /// приходит ответ десктопного Coder: текст рядом с созданием файла). <c>SendChatAsync</c> — аудитор.
    /// </summary>
    internal sealed class TurnScriptLlm : IConexyLlmClient
    {
        private readonly List<(List<LlmToolCall>? Calls, string? Text)> _turns;

        public TurnScriptLlm(params (List<LlmToolCall>? Calls, string? Text)[] turns) => _turns = turns.ToList();

        public List<List<ChatMessage>> Requests { get; } = new();

        public int AuditCalls { get; private set; }

        public Task<LlmChatResult> SendChatAsync(
            ConexyModelType modelType,
            List<ChatMessage> messages,
            List<object> tools,
            string? reasoningEffort = null,
            Guid? taskId = null,
            CancellationToken ct = default,
            LlmRoute? route = null)
        {
            AuditCalls++;
            return Task.FromResult(new LlmChatResult(new ChatMessage("assistant", "{\"verdict\":\"APPROVED\"}"), 10));
        }

        public async IAsyncEnumerable<StreamDelta> StreamChatAsync(
            List<ChatMessage> messages,
            ConexyModelType modelType,
            string? reasoningEffort = null,
            List<object>? tools = null,
            string? toolChoice = null,
            Guid? taskId = null,
            [EnumeratorCancellation] CancellationToken ct = default,
            LlmRoute? route = null)
        {
            await Task.Yield();
            Requests.Add(messages.ToList());
            var turn = _turns[Math.Min(Requests.Count - 1, _turns.Count - 1)];
            if (turn.Calls is not null)
                yield return new StreamDelta(ToolCalls: turn.Calls);
            if (!string.IsNullOrEmpty(turn.Text))
                yield return new StreamDelta(Content: turn.Text);
        }
    }
}
