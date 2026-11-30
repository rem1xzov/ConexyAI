namespace ConexyAI.Service;

// TOOL_PIPELINE: добавлено 2026-11-20 (идея DeepSeek Harness, packages/core/tools pipeline) — отказные
// гейты инструмента вынесены в упорядоченный конвейер. Свойство, которое важно для безопасности:
// конвейер МОНОТОННЫЙ — гейт умеет только отказать, первый отказ побеждает, и следующий гейт не может
// отменить предыдущий. Раньше проверки были лестницей тернарников в раннере: добавить новую значило
// править большую цепочку и надеяться, что условия не перепутаны.
public interface IToolGate
{
    /// <summary>Имя гейта для логов и тестов.</summary>
    string Name { get; }

    /// <summary>Причина отказа или <c>null</c>, если вызов можно выполнять.</summary>
    string? Refuse(string tool, string arguments);
}

/// <summary>Последовательность отказных гейтов: первый непустой отказ останавливает проверку.</summary>
public sealed class ToolGatePipeline
{
    private readonly IReadOnlyList<IToolGate> _gates;

    public ToolGatePipeline(params IToolGate[] gates) => _gates = gates;

    public IReadOnlyList<string> Names => _gates.Select(gate => gate.Name).ToList();

    /// <summary>Отказ первого сработавшего гейта; <c>null</c> — все пропустили.</summary>
    public string? Refuse(string tool, string arguments)
    {
        foreach (var gate in _gates)
        {
            var refusal = gate.Refuse(tool, arguments);
            if (!string.IsNullOrWhiteSpace(refusal))
                return refusal;
        }

        return null;
    }
}

/// <summary>Гейт стража цикла: одинаковые вызовы и выводы, повторные чтения и маршрутные отказы.</summary>
public sealed class LoopGuardGate(AgentLoopGuard guard) : IToolGate
{
    public string Name => "loop_guard";

    public string? Refuse(string tool, string arguments) => guard.Refuse(tool, arguments);
}

/// <summary>Гейт computer use: клик в пустоту, застывший кадр, повтор одной цели.</summary>
public sealed class ComputerUseGate(ComputerUseGuard guard) : IToolGate
{
    public string Name => "computer_use";

    public string? Refuse(string tool, string arguments) => guard.Refuse(tool, arguments);
}

// EXISTING_WINDOW_FIRST: добавлено 2026-11-30 — живой баг: пользователь сказал «открой duckduckgo, там
// вкладка MAX», браузер с нужной вкладкой уже был открыт, а агент запустил Chrome по умолчанию,
// сделал десятки скриншотов и бросил задачу. Правило «сначала посмотри открытые окна» в промпте легко
// проигнорировать, поэтому первый `computer_open` за прогон отклоняется, пока агент не вызвал
// `window_list`/`window_focus`: открывать что-то можно только ПОСЛЕ проверки уже открытого.
/// <summary>
/// Гейт «сначала существующее окно»: не даёт открыть программу/сайт, пока агент хотя бы раз не
/// посмотрел список окон; если в задании сказано, что нужное окно/вкладка уже открыты — требует
/// именно <c>window_focus</c>. Ничего не блокирует навсегда: стоит вызвать нужный инструмент.
/// </summary>
public sealed class ExistingWindowGate(bool windowToolsAdvertised, bool promptSaysAlreadyOpen = false) : IToolGate
{
    public const string Refusal =
        "[Existing Window First] Сначала посмотри, что уже открыто: вызови `window_list`, и если нужное приложение, " +
        "сайт или вкладка уже есть — переключись на это окно через `window_focus` и работай в нём. " +
        "Не открывай браузер по умолчанию и не запускай вторую копию программы, если пользователь говорит, что она " +
        "уже открыта, и не запускай ничего, о чём он не просил. Вызов `computer_open` сейчас НЕ выполнен; " +
        "повтори его после проверки окон, только если нужного окна действительно нет.";

    public const string AlreadyOpenRefusal =
        "[Existing Window First] Пользователь говорит, что нужная программа, страница или вкладка УЖЕ открыта. " +
        "Не открывай браузер по умолчанию и не запускай вторую копию: найди это окно через `window_focus` " +
        "(в заголовке окна браузера обычно заголовок активной вкладки) и работай в нём. " +
        "Если окно не находится — остановись и скажи пользователю, какие окна открыты и что не удалось прочитать, " +
        "и спроси, что делать. Вызов `computer_open` сейчас НЕ выполнен.";

    private bool _checked;
    private bool _focused;

    public string Name => "existing_window";

    public string? Refuse(string tool, string arguments)
    {
        // В прогоне без инструментов окон (например, профиль без десктопных window_*) правило действует
        // только через промпт — иначе computer_open был бы заблокирован без возможности проверить окна.
        if (!windowToolsAdvertised)
            return null;

        if (tool == "window_list")
        {
            _checked = true;
            return null;
        }

        if (tool == "window_focus")
        {
            // Попытка фокуса засчитывается даже если окно не нашлось: иначе задача без открытия заходит в тупик.
            _checked = true;
            _focused = true;
            return null;
        }

        if (tool != "computer_open")
            return null;

        if (!_checked)
            return Refusal;

        if (promptSaysAlreadyOpen && !_focused)
            return AlreadyOpenRefusal;

        return null;
    }
}
