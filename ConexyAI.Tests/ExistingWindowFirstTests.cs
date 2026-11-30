using System.Runtime.CompilerServices;
using System.Text.Json;
using ConexyAI.Service;
using ConexyAI.Service.Prompts;

// EXISTING_WINDOW_FIRST: добавлено 2026-11-30 — живой баг: пользователь попросил «открой duckduckgo,
// там есть вкладка MAX, открой её и посмотри последнее сообщение», браузер с вкладкой УЖЕ был открыт,
// а агент запустил Chrome по умолчанию, сделал десятки скриншотов и бросил задачу.
// Правило «сначала посмотри уже открытые окна» должно быть не только в промпте, но и исполнимым:
// гейт конвейера не даёт открывать, пока агент не проверил окна; window_focus есть в каталоге;
// снимок сообщает, где модель находится; промпт запрещает запуск браузеров, о которых не просили.
internal static class ExistingWindowFirstTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("existing window first: computer_open is refused until windows are checked", GateAsync);
        TestRegistry.Add("existing window first: «there is a tab» requires focusing, not opening", GateAlreadyOpenAsync);
        TestRegistry.Add("existing window first: the task wording is recognised as already-open", WordingAsync);
        TestRegistry.Add("existing window first: without window tools the rule stays prompt-only", GateDisabledAsync);
        TestRegistry.Add("existing window first: window_list and window_focus are in the catalog", CatalogAsync);
        TestRegistry.Add("existing window first: a screenshot result names the active window", MetadataAsync);
        TestRegistry.Add("existing window first: the desktop prompt forbids unrequested apps and new browsers", PromptAsync);
        TestRegistry.Add("desktop audit: server-only tools are not advertised on the PC", DesktopCatalogAsync);
        TestRegistry.Add("desktop audit: observations are classified apart from input actions", ObservationClassAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static Task GateAsync()
    {
        var gate = new ExistingWindowGate(windowToolsAdvertised: true);
        const string open = """{"target":"notepad"}""";

        var refusal = gate.Refuse("computer_open", open);
        Assert(refusal is not null, "computer_open before any window check must be refused");
        Assert(refusal!.Contains("window_list", StringComparison.Ordinal),
            "the refusal must tell the model to call window_list: " + refusal);
        Assert(refusal.Contains("window_focus", StringComparison.Ordinal),
            "the refusal must tell the model to focus the existing window: " + refusal);
        Assert(refusal.Contains("уже открыт", StringComparison.Ordinal),
            "the refusal must explain the already-open case: " + refusal);

        // Настойчивость не помогает: пока окна не проверены, открытие отклоняется снова.
        Assert(gate.Refuse("computer_open", open) is not null,
            "repeating computer_open without checking windows must stay refused");

        // Проверка окон — единственный способ снять запрет; фокус засчитывается так же, как список.
        Assert(gate.Refuse("window_focus", """{"window":"DuckDuckGo"}""") is null,
            "window_focus is always allowed");
        Assert(gate.Refuse("computer_open", open) is null,
            "after a window check the open is allowed");

        Assert(gate.Refuse("bash", """{"command":"ls"}""") is null, "other tools are untouched");
        return Task.CompletedTask;
    }

    private static Task GateAlreadyOpenAsync()
    {
        // Живой сценарий: «открой duckduckgo, там есть вкладка MAX». Даже после window_list открывать
        // нельзя — гейт требует найти и активировать существующее окно.
        var gate = new ExistingWindowGate(windowToolsAdvertised: true, promptSaysAlreadyOpen: true);
        const string open = """{"target":"https://duckduckgo.com"}""";

        gate.Refuse("window_list", "{}");
        var refusal = gate.Refuse("computer_open", open);
        Assert(refusal is not null, "the open must be refused while the already-open window is not focused");
        Assert(refusal!.Contains("window_focus", StringComparison.Ordinal),
            "the refusal must require window_focus: " + refusal);
        Assert(refusal.Contains("УЖЕ открыта", StringComparison.Ordinal),
            "the refusal must say the target is already open: " + refusal);

        // Попытка фокуса засчитывается: задача не может застрять, если окно не нашлось.
        Assert(gate.Refuse("window_focus", """{"window":"DuckDuckGo"}""") is null, "window_focus is allowed");
        Assert(gate.Refuse("computer_open", open) is null,
            "after focusing, an open is allowed (the model should not need it, but it is not locked out)");
        return Task.CompletedTask;
    }

    private static Task WordingAsync()
    {
        Assert(ConexyAgentRunner.PromptSaysAlreadyOpen(
                "открой duckduckgo, там есть вкладка MAX, открой её и посмотри последнее сообщение"),
            "«there is a tab» means the target is already open");
        Assert(ConexyAgentRunner.PromptSaysAlreadyOpen("открой telegram, он уже открыт на втором мониторе"),
            "explicit «already open» wording is recognised");
        Assert(ConexyAgentRunner.PromptSaysAlreadyOpen("the browser is already open, look at the MAX tab"),
            "English wording is recognised");

        Assert(!ConexyAgentRunner.PromptSaysAlreadyOpen("открой блокнот"),
            "a plain open request is not already-open");
        Assert(!ConexyAgentRunner.PromptSaysAlreadyOpen("открой новую вкладку в браузере"),
            "opening a new tab is not already-open");
        Assert(!ConexyAgentRunner.PromptSaysAlreadyOpen(null), "a missing prompt is not already-open");
        return Task.CompletedTask;
    }

    private static Task GateDisabledAsync()
    {
        var gate = new ExistingWindowGate(windowToolsAdvertised: false);
        Assert(gate.Refuse("computer_open", """{"target":"notepad"}""") is null,
            "where window tools are not advertised the rule must not block computer_open forever");
        return Task.CompletedTask;
    }

    private static Task CatalogAsync()
    {
        var windowSchemas = ConexyAgentRunner.SchemaNames(ConexyAgentRunner.WindowToolSchemaList);
        Assert(windowSchemas.Contains("window_list"), "the catalog offers window_list");
        Assert(windowSchemas.Contains("window_focus"), "the catalog offers window_focus");
        Assert(ConexyAgentRunner.SchemaNames(ConexyAgentRunner.DesktopToolSchemaList).Contains("screen_capture"),
            "the desktop catalog still offers screen_capture");

        Assert(ConexyAgentRunner.DeviceToolNames.Contains("window_focus"),
            "the device bridge must route window_focus to the PC");
        Assert(ConexyAgentRunner.WindowToolNames.Contains("window_focus"),
            "window_focus is offered to every PC-controlling mode (Coder/Cowork/worker)");
        Assert(ConexyAgentRunner.WindowToolNames.Contains("window_list"),
            "window_list is offered to every PC-controlling mode (Coder/Cowork/worker)");
        Assert(ConexyAgentRunner.DeviceToolNames.Contains("window_list"),
            "the device bridge must route window_list to the PC");

        // Схема window_focus — контракт вызова: без window модель не сможет его выполнить.
        var focus = ConexyAgentRunner.WindowToolSchemaList
            .First(schema => SchemaName(schema) == "window_focus");
        var parameters = JsonSerializer.SerializeToElement(focus).GetProperty("function").GetProperty("parameters");
        Assert(parameters.GetProperty("required").EnumerateArray().Any(value => value.GetString() == "window"),
            "window_focus requires the window query");
        var description = JsonSerializer.SerializeToElement(focus).GetProperty("function").GetProperty("description").GetString() ?? string.Empty;
        Assert(description.Contains("уже открыт", StringComparison.OrdinalIgnoreCase)
               || description.Contains("УЖЕ ОТКРЫТОЕ", StringComparison.Ordinal),
            "the window_focus description explains it works on an already open window: " + description);
        Assert(description.Contains("не открывает", StringComparison.OrdinalIgnoreCase),
            "the window_focus description says nothing is opened: " + description);

        // window_list обязан объяснять, что заголовок вкладки браузера — это заголовок окна.
        var list = ConexyAgentRunner.WindowToolSchemaList.First(schema => SchemaName(schema) == "window_list");
        var listDescription = JsonSerializer.SerializeToElement(list).GetProperty("function").GetProperty("description").GetString() ?? string.Empty;
        Assert(listDescription.Contains("вкладк", StringComparison.OrdinalIgnoreCase),
            "window_list must mention the browser active-tab title: " + listDescription);

        // screen_capture принимает тот же запрос окна, что window_focus.
        var capture = ConexyAgentRunner.DesktopToolSchemaList.First(schema => SchemaName(schema) == "screen_capture");
        var captureParameters = JsonSerializer.SerializeToElement(capture).GetProperty("function").GetProperty("parameters");
        Assert(captureParameters.GetProperty("required").EnumerateArray().Any(value => value.GetString() == "window"),
            "screen_capture still takes the same window query");
        return Task.CompletedTask;
    }

    private static string SchemaName(object schema) =>
        JsonSerializer.SerializeToElement(schema).GetProperty("function").GetProperty("name").GetString() ?? string.Empty;

    private static Task MetadataAsync()
    {
        const string output = "IMAGE_BASE64:image/png:AAAA\nЭкран 1600×900\nscreen_state:" +
            """{"frame":"0123456789ABCDEF","changed":false,"shot":4,"foreground":"DuckDuckGo","window":"MAX — DuckDuckGo"}""";
        var state = ScreenStateParser.Parse(output);
        Assert(state?.Window == "MAX — DuckDuckGo", "the active window title is parsed from screen_state");
        Assert(state!.Foreground == "DuckDuckGo", "the active process is parsed from screen_state");

        var line = ScreenStateParser.DescribeWindow(state);
        Assert(line.Contains("«MAX — DuckDuckGo»", StringComparison.Ordinal),
            "the metadata line carries the window title: " + line);
        Assert(line.Contains("DuckDuckGo.exe", StringComparison.Ordinal),
            "the metadata line carries the process: " + line);

        Assert(ScreenStateParser.DescribeWindow(null).Length == 0, "no state means no misleading window line");
        var old = ScreenStateParser.Parse("""screen_state:{"frame":"0123456789ABCDEF","changed":false}""");
        Assert(old is not null && old.Window is null, "a client without the window field still parses");
        Assert(ScreenStateParser.DescribeWindow(old).Length == 0, "and no window line is invented");
        return Task.CompletedTask;
    }

    private static Task PromptAsync()
    {
        var text = PromptFragments.DesktopEnvironment("Windows", "C:\\work", "PC");
        Assert(text.Contains("existing window first", StringComparison.OrdinalIgnoreCase),
            "the desktop prompt must name the existing-window-first rule");
        Assert(text.Contains("window_list", StringComparison.Ordinal),
            "the rule must tell the agent to list windows first");
        Assert(text.Contains("window_focus", StringComparison.Ordinal),
            "the rule must tell the agent how to focus the already open window");
        Assert(text.Contains("уже открыт", StringComparison.Ordinal),
            "the rule must cover the already-open case");
        Assert(text.Contains("НЕ открывай новый браузер", StringComparison.Ordinal),
            "the rule must forbid opening a new/default browser");
        Assert(text.Contains("о которых он не просил", StringComparison.Ordinal),
            "the rule must forbid programs the user did not ask for");
        Assert(text.Contains("посмотри последнее сообщение", StringComparison.Ordinal),
            "the rule must cover «look at the last message» style tasks");
        Assert(text.Contains("остановись и честно скажи", StringComparison.Ordinal),
            "the rule must tell the agent to stop and report instead of looping");
        return Task.CompletedTask;
    }

    // DESKTOP_AGENT: аудит 2026-11-30 — на ПК браузерные/серверные инструменты не выполняются, но
    // попадали в каталог и устав советовал их вызывать: модель тратила шаги на гарантированные отказы.
    private static Task DesktopCatalogAsync()
    {
        foreach (var server in new[]
                 {
                     "browser_open", "browser_screenshot", "browser_click", "take_screenshot",
                     "start_service", "stop_service", "github_action",
                 })
        {
            Assert(ConexyAgentRunner.IsServerToolUnavailableOnDevice(server),
                $"{server} must not be advertised for a PC run");
        }

        foreach (var desktop in new[] { "window_list", "window_focus", "computer_screen", "page_screenshot", "bash" })
        {
            Assert(!ConexyAgentRunner.IsServerToolUnavailableOnDevice(desktop),
                $"{desktop} must stay available on the PC");
        }

        return Task.CompletedTask;
    }

    // SCREEN_BUDGET: снимки и пауза — наблюдение (не прогресс), действия — отдельно.
    private static Task ObservationClassAsync()
    {
        foreach (var observation in new[] { "computer_screen", "computer_wait", "screen_capture" })
            Assert(ConexyAgentRunner.IsComputerObservationTool(observation), $"{observation} is an observation");

        foreach (var action in new[] { "computer_click", "computer_type", "computer_key", "computer_scroll", "computer_open" })
            Assert(!ConexyAgentRunner.IsComputerObservationTool(action), $"{action} is an action, not an observation");

        return Task.CompletedTask;
    }
}
