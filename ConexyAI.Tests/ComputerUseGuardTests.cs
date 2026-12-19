using ConexyAI.Contract;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ConexyAI.Service;

// COMPUTER_USE: добавлено 2026-11-19
/// <summary>
/// Защита computer use от циклов по наблюдаемому состоянию кадра: клик без изменения экрана,
/// застывший кадр, повтор одной и той же цели. Проверяется на разборе `screen_state:` и на страже.
/// </summary>
internal static class ComputerUseGuardTests
{
    private static async Task Handoff()
    {
        var user = Guid.NewGuid();
        var task = Guid.NewGuid();
        var s = ComputerSession.Open(task, user);
        try
        {
            Assert(ComputerSession.Find(task, Guid.NewGuid()) == null, "wrong owner");
            Assert(await s.EnterAsync("desktop", default), "start");
            Assert(s.Change(true, 0) && s.Status().Executing, "drain");
            Assert(!s.Change(false, 1), "cannot resume during drain");
            s.Exit();
            var pending = s.EnterAsync("desktop", default);
            Assert(!pending.IsCompleted && !s.Change(false, 0), "paused and stale revision");
            Assert(s.Change(false, 1) && !await pending, "old command cancelled");
            Assert(!await s.EnterAsync("desktop", default), "fresh observation mandatory");
            Assert(await s.EnterAsync("desktop", default, true), "read");
            s.Exit(true);
            Assert(await s.EnterAsync("desktop", default), "resume input");
            s.Exit();
        }
        finally { ComputerSession.End(task); }
        Assert(ComputerSession.Find(task, user) == null, "cleanup");
    }

    private static Task FrameBudget()
    {
        var history = new ScreenHistory();
        var attachment = new ChatMessage("user", "original");
        var first = new ChatMessage("user", "a");
        var second = new ChatMessage("user", "b");
        var third = new ChatMessage("user", "c");
        foreach (var frame in new[] { first, second, third }) history.Track(frame, true);
        List<ChatMessage> messages = [attachment, first, second, third];
        var comparison = messages.ToList();
        var batch = messages.ToList();
        history.Prune(messages, [third], "fill form");
        history.Prune(comparison, [third], "сравни два кадра");
        history.Prune(batch, [second, third], "fill form");
        Assert(messages.SequenceEqual([attachment, third]), "current frame and user attachment");
        Assert(comparison.SequenceEqual([attachment, second, third]), "preserve comparison");
        Assert(batch.SequenceEqual(comparison), "keep all new frames");
        return Task.CompletedTask;
    }

    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("computer use: frame budget preserves comparisons and attachments", FrameBudget);
        TestRegistry.Add("computer use: pause drains, drops stale input and requires observation", Handoff);
        TestRegistry.Add("computer use: the state line is parsed from the tool output", ParseAsync);
        TestRegistry.Add("computer use: a click that changes nothing twice is refused once", NoEffectAsync);
        TestRegistry.Add("computer use: a changed frame clears the no-effect counter", ChangedClearsAsync);
        TestRegistry.Add("computer use: a frozen screen is refused even by different targets", FrozenAsync);
        TestRegistry.Add("computer use: observation and wait never refuse, and only real changes are progress", ProgressAsync);
        TestRegistry.Add("computer use: refusals escalate instead of resetting the counters", EscalationAsync);
        TestRegistry.Add("computer use: repeated identical screenshots are blocked until an action", ScreenLoopAsync);
        TestRegistry.Add("computer use: changing frames are never mistaken for a screenshot loop", ScreenLoopProgressAsync);
        TestRegistry.Add("computer use: repeated identical screen_capture images are blocked too", ScreenCaptureLoopAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static string Output(string frame, bool? changed) =>
        "IMAGE_BASE64:image/png:AAAA\nnote\nscreen_state:" + JsonSerializer.Serialize(new { frame, changed, shot = 1 });

    private static Task ParseAsync()
    {
        var state = ScreenStateParser.Parse(Output("0123456789ABCDEF", false));
        Assert(state is not null, "the structured line must parse");
        Assert(state!.Frame == "0123456789ABCDEF" && state.Changed == false, "frame and changed must be read");
        Assert(ScreenStateParser.Parse("no state here") is null, "missing state parses to null");
        Assert(ScreenStateParser.Parse("screen_state:{broken") is null, "broken json parses to null");
        return Task.CompletedTask;
    }

    private static Task NoEffectAsync()
    {
        var guard = new ComputerUseGuard();
        const string click = """{"x":120,"y":80}""";
        guard.Record("computer_click", click, Output("AAAA000000000001", false), isError: false);
        Assert(guard.Refuse("computer_click", click) is null, "one no-op click is not a loop yet");

        guard.Record("computer_click", click, Output("AAAA000000000001", false), isError: false);
        var refusal = guard.Refuse("computer_click", click);
        Assert(refusal is not null && refusal.Contains("не изменился", StringComparison.Ordinal),
            "the second no-op click must produce an actionable refusal: " + refusal);
        Assert(guard.Refuse("computer_click", click) is null, "the refusal is one-shot and resets the counters");
        return Task.CompletedTask;
    }

    private static Task ChangedClearsAsync()
    {
        var guard = new ComputerUseGuard();
        const string click = """{"x":120,"y":80}""";
        guard.Record("computer_click", click, Output("AAAA000000000001", false), isError: false);
        guard.Record("computer_click", click, Output("BBBB000000000002", true), isError: false);
        Assert(guard.LastActionChanged, "a changed frame counts as progress");
        Assert(guard.Refuse("computer_click", click) is null,
            "an effective click clears the no-effect counter, so the repeat is allowed");
        return Task.CompletedTask;
    }

    private static Task FrozenAsync()
    {
        var guard = new ComputerUseGuard();
        const string same = "0123456789ABCDEF";

        // FROZEN: наблюдения сами по себе не «застывшие действия» — их ловит отдельная петля снимков.
        for (var i = 0; i < ComputerUseGuard.FrozenThreshold; i++)
            guard.Record("computer_screen", "{}", Output(same, null), isError: false);
        Assert(guard.Refuse("computer_click", """{"x":10,"y":10}""") is null,
            "observations alone must not trigger the frozen-actions refusal");

        // Три ДЕЙСТВИЯ подряд с неизменным кадром — отказ (даже для разных целей).
        guard.Record("computer_click", """{"x":10,"y":10}""", Output(same, false), isError: false);
        guard.Record("computer_click", """{"x":400,"y":300}""", Output(same, false), isError: false);
        guard.Record("computer_click", """{"x":800,"y":500}""", Output(same, false), isError: false);

        var refusal = guard.Refuse("computer_click", """{"x":900,"y":600}""");
        Assert(refusal is not null && refusal.Contains("не меняется", StringComparison.Ordinal),
            "a frozen frame must be reported even for different targets: " + refusal);
        return Task.CompletedTask;
    }

    // FOTOS: отказ не должен возвращать прежний запас попыток (раньше счётчики сбрасывались и петля
    // продолжалась). Разрешается одна попытка сменить подход, затем отказ повторяется и эскалирует,
    // пока страж не потребует остановиться.
    private static Task EscalationAsync()
    {
        var guard = new ComputerUseGuard();
        const string click = """{"x":120,"y":80}""";
        guard.Record("computer_click", click, Output("AAAA000000000001", false), isError: false);
        guard.Record("computer_click", click, Output("AAAA000000000001", false), isError: false);

        var first = guard.Refuse("computer_click", click);
        Assert(first is not null && first.Contains("№1", StringComparison.Ordinal),
            "the first refusal is numbered: " + first);
        Assert(guard.Refuse("computer_click", click) is null,
            "one attempt to change the approach is allowed");

        var second = guard.Refuse("computer_click", click);
        Assert(second is not null && second.Contains("№2", StringComparison.Ordinal),
            "the counters were not reset, so the next refusal escalates: " + second);

        string? last = second;
        for (var i = 0; i < ComputerUseGuard.MaxActionRefusals * 2 + 4; i++)
            last = guard.Refuse("computer_click", click) ?? last;
        Assert(last is not null && last.Contains("останови работу", StringComparison.Ordinal),
            "after the refusal budget the guard requires stopping and reporting: " + last);
        return Task.CompletedTask;
    }

    private static Task ProgressAsync()
    {
        var guard = new ComputerUseGuard();
        guard.Record("computer_screen", "{}", Output("1111111111111111", null), isError: false);
        Assert(guard.Refuse("computer_screen", "{}") is null, "observation is never refused");
        Assert(guard.Refuse("computer_wait", """{"ms":500}""") is null, "waiting is never refused");

        guard.Record("computer_click", """{"x":50,"y":50}""", Output("2222222222222222", true), isError: false);
        Assert(guard.LastActionChanged, "a changed frame counts as progress");

        guard.Record("computer_click", """{"x":50,"y":50}""", Output("2222222222222222", false), isError: false);
        Assert(!guard.LastActionChanged, "a no-op click is not progress");

        // Аргументы не JSON — ключ берётся по тексту, защита не падает.
        guard.Record("computer_type", "hello", Output("3333333333333333", false), isError: false);
        Assert(guard.Refuse("computer_type", "hello") is null, "a single no-effect typing is not refused");
        return Task.CompletedTask;
    }

    // SCREEN_LOOP: живой баг — агент делал одинаковые снимки экрана без действий десятки раз. Наблюдение
    // само по себе не действие, но повтор одинаковых кадров без ввода — та же петля, и снимки перестают
    // отдаваться с указанием, что делать (действие, window_list/window_focus или остановка).
    private static Task ScreenLoopAsync()
    {
        var guard = new ComputerUseGuard();
        const string same = "ABCDEF0000000001";

        for (var i = 0; i < ComputerUseGuard.ScreenLoopThreshold; i++)
        {
            Assert(guard.Refuse("computer_screen", "{}") is null, $"screenshot #{i + 1} before the threshold is allowed");
            guard.Record("computer_screen", "{}", Output(same, null), isError: false);
        }

        var refusal = guard.Refuse("computer_screen", "{}");
        Assert(refusal is not null, "identical screenshots after the threshold are refused");
        Assert(refusal!.Contains("window_list", StringComparison.Ordinal),
            "the refusal must point at window_list: " + refusal);
        Assert(refusal.Contains("window_focus", StringComparison.Ordinal),
            "the refusal must point at window_focus: " + refusal);

        // FOTOS: счётчик не сбрасывается — повторный снимок без действия отклоняется снова (эскалация).
        var repeated = guard.Refuse("computer_screen", "{}");
        Assert(repeated is not null && repeated.Contains("уже отклонялись", StringComparison.Ordinal),
            "the counters are not reset: a repeated look is refused again: " + repeated);

        // Действие — прогресс: снимки снова доступны, и новый цикл ловится заново.
        guard.Record("computer_click", """{"x":10,"y":10}""", Output("1234567800000002", true), isError: false);
        const string afterAction = "9999999900000003";
        for (var i = 0; i < ComputerUseGuard.ScreenLoopThreshold; i++)
        {
            Assert(guard.Refuse("computer_screen", "{}") is null, $"after an action screenshot #{i + 1} is allowed again");
            guard.Record("computer_screen", "{}", Output(afterAction, null), isError: false);
        }

        Assert(guard.Refuse("computer_screen", "{}") is not null, "a new frozen streak is caught after the threshold");
        return Task.CompletedTask;
    }

    private static Task ScreenLoopProgressAsync()
    {
        var guard = new ComputerUseGuard();
        for (var i = 0; i < 10; i++)
        {
            Assert(guard.Refuse("computer_screen", "{}") is null, $"a live screen frame #{i + 1} is never refused");
            guard.Record("computer_screen", "{}", Output($"00000000000000{i:X2}", null), isError: false);
        }

        // Ожидание не отказывается само по себе (легитимная пауза загрузки) — оно лишь не считается действием.
        guard.Record("computer_wait", """{"ms":500}""", Output("00000000000000AA", null), isError: false);
        Assert(guard.Refuse("computer_wait", """{"ms":500}""") is null, "waiting is never refused by the screen loop");

        // Порог настраивается: на маленьких порогах защита срабатывает раньше.
        var eager = new ComputerUseGuard(screenLoopThreshold: 1);
        eager.Record("computer_screen", "{}", Output("AAAA0000000000AA", null), isError: false);
        Assert(eager.Refuse("computer_screen", "{}") is not null, "the screen-loop threshold is configurable");
        return Task.CompletedTask;
    }

    // SCREEN_LOOP: у screen_capture нет screen_state — отпечаток считается по самому изображению.
    private static Task ScreenCaptureLoopAsync()
    {
        var guard = new ComputerUseGuard();
        const string args = """{"window":"App"}""";
        var same = ImageOutput(2048);

        for (var i = 0; i < ComputerUseGuard.ScreenLoopThreshold; i++)
        {
            Assert(guard.Refuse("screen_capture", args) is null, $"window capture #{i + 1} before the threshold is allowed");
            guard.Record("screen_capture", args, same, isError: false);
        }

        var refusal = guard.Refuse("screen_capture", args);
        Assert(refusal is not null, "identical window captures after the threshold are refused");
        Assert(refusal!.Contains("window_list", StringComparison.Ordinal),
            "the refusal must point at window_list: " + refusal);
        // SCREEN_DEDUP: по этому признаку сервер не прикладывает второй раз ту же картинку.
        Assert(guard.LastScreenRepeated, "a repeated capture is reported as a repeated frame");

        // Ввод с клавиатуры в окно (window_keys) — действие, а не наблюдение: снимки снова разрешены.
        guard.NoteInputAction();
        Assert(guard.Refuse("screen_capture", args) is null,
            "a window_keys input action clears the capture loop");

        // Другое изображение — это новые данные, а не петля: счётчик начинается заново.
        guard.Record("screen_capture", args, ImageOutput(2049), isError: false);
        Assert(guard.Refuse("screen_capture", args) is null,
            "a changed image clears the capture loop");
        Assert(!guard.LastScreenRepeated, "a changed frame is not reported as repeated");
        return Task.CompletedTask;
    }

    private static string ImageOutput(int payloadLength) =>
        "IMAGE_BASE64:image/png:" + new string('A', payloadLength) + "\nСнято окно: «App» — app.exe (pid 1).";
}
