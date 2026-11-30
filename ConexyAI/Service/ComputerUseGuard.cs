using System.Globalization;
using System.Text.Json;

namespace ConexyAI.Service;

// COMPUTER_USE: добавлено 2026-11-19 — защита от «застревания» на экране по НАБЛЮДАЕМОМУ состоянию,
// а не по тексту ответа. Четыре независимых признака:
//   1) одно и то же действие в той же точке несколько раз подряд НЕ изменило кадр — цель не принимает
//      клик (или координаты уехали после смены DPI/окна);
//   2) кадр не меняется N ДЕЙСТВИЙ подряд — приложение застыло или действует другое окно (наблюдения
//      сюда не входят: «смотрю и смотрю» ловит признак 4, а не зависший экран);
//   3) одна и та же цель повторяется, при том что эффекта не было — модель ходит по кругу;
//   4) повторные СНИМКИ без действий с тем же кадром — «смотрю и смотрю» вместо работы. Живой баг
//      2026-11-30: агент сделал десятки скриншотов, не найдя уже открытое окно. После порога снимки
//      перестают отдаваться, а модели говорится: действуй, ищи окно через window_list/window_focus
//      или заверши и расскажи пользователю.
// FOTOS: отказ НЕ сбрасывает счётчики (аудит 2026-11-30): иначе после каждого отказа модель получала
// прежний запас попыток и топтание продолжалось бесконечно. Вместо сброса — одна разрешённая попытка
// сменить подход и растущая эскалация с номером отказа; полный сброс — только реальный прогресс
// (кадр изменился или действие прошло успешно).
public sealed class ComputerUseGuard
{
    /// <summary>Сколько действий без изменения кадра в одной точке считаются «клик в пустоту».</summary>
    public const int NoEffectThreshold = 2;

    /// <summary>Сколько ДЕЙСТВИЙ подряд с одинаковым кадром считаются зависшим экраном.</summary>
    public const int FrozenThreshold = 3;

    /// <summary>Сколько повторений одной и той же цели без эффекта считаются хождением по кругу.</summary>
    public const int SameTargetThreshold = 3;

    /// <summary>SCREEN_LOOP: сколько одинаковых снимков подряд без ввода считаются петлёй наблюдения.</summary>
    public const int ScreenLoopThreshold = 3;

    /// <summary>FOTOS: после стольких отказов стража серия считается неисправимой — только стоп/пользователь.</summary>
    public const int MaxActionRefusals = 8;

    private readonly int _screenLoopThreshold;

    /// <param name="screenLoopThreshold">Порог петли снимков (по умолчанию <see cref="ScreenLoopThreshold"/>).</param>
    public ComputerUseGuard(int screenLoopThreshold = ScreenLoopThreshold) =>
        _screenLoopThreshold = Math.Max(1, screenLoopThreshold);

    private readonly Dictionary<string, TargetEntry> _targets = new(StringComparer.Ordinal);
    private ulong? _lastFrame;
    private int _frozen;
    // FOTOS: эскалация вместо сброса. Одна разрешённая попытка на «круг», счётчик отказов только растёт
    // до реального прогресса (изменившийся кадр) — тогда сбрасывается вместе с прочими счётчиками.
    private int _actionAllowance;
    private int _actionRefusals;
    // SCREEN_LOOP: состояние петли «смотрю-смотрю». Отдельно от _frozen: там считаются и действия,
    // а здесь важен именно повтор снимков без ввода.
    private ulong? _lastScreenFrame;
    private int _screenNoProgress;
    private bool _screenLoopLatched;

    /// <summary>Изменился ли экран после последнего действия (основа учёта прогресса).</summary>
    public bool LastActionChanged { get; private set; } = true;

    /// <summary>SCREEN_LOOP: последнее наблюдение повторило предыдущий кадр — новых данных нет.</summary>
    public bool LastScreenRepeated { get; private set; }

    /// <summary>Считается ли инструмент действием на экране (наблюдение и пауза — нет).</summary>
    public static bool Applies(string tool) =>
        tool.StartsWith("computer_", StringComparison.Ordinal)
        && tool is not ("computer_screen" or "computer_wait");

    /// <summary>Держит ли инструмент физический ввод (мышь/клавиатуру) — такой ввод сериализуется.</summary>
    public static bool HoldsInput(string tool) => tool is
        "computer_click" or "computer_drag" or "computer_scroll" or "computer_type" or "computer_key" or
        "computer_open" or "computer_move";

    private const string ScreenLoopRefusal =
        "[Computer Use Guard] Ты снимаешь экран несколько раз подряд, кадр не меняется, и действий на экране не было. " +
        "Ещё один такой снимок ничего не даст. Сделай действие в нужном окне (`computer_click` / `computer_type` / " +
        "`computer_key` / `computer_scroll`), либо проверь открытые окна через `window_list` и переключись на нужное " +
        "(`window_focus`), либо остановись и честно скажи пользователю, что видно на экране и что не удаётся прочитать. " +
        "Если нужное приложение/вкладка уже открыты — работай в них, а не открывай заново (и не запускай браузер по умолчанию).";

    private const string ScreenLoopRefusalRepeated =
        "[Computer Use Guard] Снимки экрана уже отклонялись: кадр не меняется без действий, это петля. " +
        "Не снимай экран снова — сделай действие (`computer_click`/`computer_type`/`computer_key`/`computer_scroll`), " +
        "найди окно через `window_list`/`window_focus` или заверши работу и опиши пользователю, что видно. " +
        "Дальнейшие одинаковые снимки без действий будут отклоняться.";

    /// <summary>
    /// Проверка ПЕРЕД действием: <c>null</c> — можно, иначе готовый текст отказа с требованием
    /// сменить подход (а не повторять то же самое).
    /// </summary>
    public string? Refuse(string tool, string arguments)
    {
        // SCREEN_LOOP: наблюдение не действие, но повторяющиеся снимки без ввода — та же петля.
        // screen_capture тоже снимок: у него нет screen_state, отпечаток считается по самому изображению.
        if (tool is "computer_screen" or "screen_capture")
            return RefuseScreenObservation();

        if (!Applies(tool))
            return null;

        var target = _targets.GetValueOrDefault(Key(tool, arguments));
        if (target is { NoEffect: >= NoEffectThreshold })
        {
            return Escalate("[Computer Use Guard] Экран не изменился после твоего действия в этой точке несколько раз — " +
                "цель не принимает клик. Не повторяй: пересмотри активное окно (`computer_screen`), используй " +
                "клавиатуру (`computer_key` / `computer_type`), прокрутку или подожди, пока интерфейс отрисуется. " +
                "Если элемент всё равно не реагирует — опиши это и спроси пользователя.");
        }

        if (_frozen >= FrozenThreshold)
        {
            return Escalate("[Computer Use Guard] Кадр экрана не меняется уже несколько ДЕЙСТВИЙ — приложение зависло " +
                "или работает другое окно. Не кликай по кругу: проверь активное окно (`computer_screen`), " +
                "при необходимости найди нужное окно через `window_list`/`window_focus`; если кадр так и не " +
                "меняется — опиши ситуацию и спроси пользователя.");
        }

        if (target is { Count: >= SameTargetThreshold, NoEffect: > 0 })
        {
            return Escalate("[Computer Use Guard] Ты несколько раз действуешь в одну и ту же точку без видимого " +
                "результата. Смени подход: другая цель на экране, клавиатура вместо мыши, либо уточни задачу " +
                "у пользователя.");
        }

        return null;
    }

    /// <summary>
    /// FOTOS: отказ с эскалацией. Счётчики НЕ сбрасываются: одна попытка сменить подход разрешается, а
    /// номер отказа растёт — на <see cref="MaxActionRefusals"/> страж требует остановиться и объяснить
    /// ситуацию человеку (дальше вызовы не выполняются вовсе).
    /// </summary>
    private string? Escalate(string message)
    {
        // Одна попытка сменить подход разрешается ДО нумерации: номер отказа считается только для
        // реально показанных модели отказов, иначе счётчик и текст «№N» расходятся.
        if (_actionAllowance > 0)
        {
            _actionAllowance--;
            return null;
        }

        _actionRefusals++;

        if (_actionRefusals >= MaxActionRefusals)
        {
            _actionAllowance = 0;
            return message + $" Это {_actionRefusals}-й отказ стража: серия не заканчивается — останови работу, " +
                "опиши пользователю, что видно на экране, и спроси, что делать дальше.";
        }

        _actionAllowance = 1;
        return message + $" (Отказ №{_actionRefusals}: счётчики не сбрасываются — экран должен реально измениться " +
            "от следующего действия, иначе страж остановит серию.)";
    }

    /// <summary>Учитывает результат действия по состоянию кадра из вывода инструмента.</summary>
    public void Record(string tool, string arguments, string? output, bool isError)
    {
        var state = ScreenStateParser.Parse(output);
        var changed = state?.Changed;

        if (!Applies(tool))
        {
            // FROZEN: наблюдения НЕ двигают счётчик «застывшего экрана» — он про ДЕЙСТВИЯ, которые не
            // меняют кадр. Наблюдательная петля ловится отдельно (TrackObservation), иначе серия снимков
            // сама себе «подтверждала» зависание.
            TrackObservation(tool, state?.Frame, output);
            return;
        }

        LastActionChanged = changed ?? true;
        // SCREEN_LOOP: любое действие — прогресс: последующие снимки снова разрешены.
        ResetScreenObservation();
        // FOTOS: реально изменившийся кадр — единственный полный сброс счётчиков отказа. «Действие было»
        // без изменения кадра прогрессом не считается.
        if (changed == true)
        {
            _targets.Clear();
            _frozen = 0;
            _lastFrame = null;
            _actionAllowance = 0;
            _actionRefusals = 0;
        }

        var key = Key(tool, arguments);
        var entry = _targets.TryGetValue(key, out var existing) ? existing : new TargetEntry();
        entry.Count++;
        if (changed == false)
            entry.NoEffect++;
        else if (changed == true)
            entry.NoEffect = 0;
        _targets[key] = entry;

        TrackFrame(state?.Frame);
    }

    /// <summary>
    /// SCREEN_LOOP: отказ на повторные снимки. После порога одинаковых кадров без ввода снимки отклоняются,
    /// пока действие реально не изменит кадр (FOTOS: счётчик не сбрасывается, поэтому «смотрю и смотрю»
    /// не может продолжаться). Первый отказ объясняет, как выйти из петли, повторные — эскалируются.
    /// </summary>
    private string? RefuseScreenObservation()
    {
        if (_screenNoProgress < _screenLoopThreshold)
            return null;

        var repeated = _screenLoopLatched;
        _screenLoopLatched = true;
        return repeated ? ScreenLoopRefusalRepeated : ScreenLoopRefusal;
    }

    /// <summary>
    /// SCREEN_LOOP: считает повторы на наблюдении (<c>computer_screen</c>, <c>computer_wait</c>,
    /// <c>screen_capture</c>). Кадр/изображение изменились — это прогресс: счётчик начинается заново,
    /// «защёлка» снимается.
    /// </summary>
    private void TrackObservation(string tool, string? frame, string? output)
    {
        if (tool is not ("computer_screen" or "computer_wait" or "screen_capture")
            || !TryObservationBits(tool, frame, output, out var bits))
        {
            return;
        }

        if (_lastScreenFrame == bits)
        {
            _screenNoProgress++;
            LastScreenRepeated = true;
            return;
        }

        _lastScreenFrame = bits;
        _screenNoProgress = 1;
        _screenLoopLatched = false;
        LastScreenRepeated = false;
    }

    /// <summary>
    /// Отпечаток снимка. У computer_* это кадр из <c>screen_state</c>; у <c>screen_capture</c> состояния нет,
    /// поэтому берём длину и три выборки base64 — одинаковые снимки одного окна дают побайтово одинаковый PNG.
    /// </summary>
    private static bool TryObservationBits(string tool, string? frame, string? output, out ulong bits)
    {
        bits = 0;
        if (frame is not null
            && ulong.TryParse(frame, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
        {
            bits = parsed;
            return true;
        }

        if (tool != "screen_capture"
            || string.IsNullOrEmpty(output)
            || !output.StartsWith("IMAGE_BASE64:", StringComparison.Ordinal))
        {
            return false;
        }

        var payload = output.AsSpan("IMAGE_BASE64:".Length);
        if (payload.Length == 0)
            return false;
        var hash = 1469598103934665603UL;
        foreach (var start in new[] { 0, payload.Length / 2, payload.Length - 1 })
        {
            for (var i = start; i < Math.Min(payload.Length, start + 128); i++)
                hash = (hash ^ payload[i]) * 1099511628211UL;
        }

        bits = ((ulong)(uint)output.Length << 32) ^ hash;
        return true;
    }

    private void ResetScreenObservation()
    {
        _screenNoProgress = 0;
        _lastScreenFrame = null;
        _screenLoopLatched = false;
        LastScreenRepeated = false;
    }

    /// <summary>
    /// SCREEN_LOOP: ввод с клавиатуры в окно (<c>window_keys</c>) — тоже действие, а не наблюдение:
    /// после него снимки снова разрешены (как после клика/набора через computer_*).
    /// </summary>
    public void NoteInputAction() => ResetScreenObservation();

    /// <summary>Сбрасывает счётчики — после ремонта/смены режима работа продолжается как обычно.</summary>
    public void Reset()
    {
        _targets.Clear();
        _frozen = 0;
        _lastFrame = null;
        _actionAllowance = 0;
        _actionRefusals = 0;
        ResetScreenObservation();
    }

    private void TrackFrame(string? frame)
    {
        if (string.IsNullOrWhiteSpace(frame)
            || !ulong.TryParse(frame, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bits))
            return;

        if (_lastFrame == bits)
        {
            _frozen++;
        }
        else
        {
            _frozen = 1;
            _lastFrame = bits;
        }
    }

    /// <summary>Ключ цели: действие + ячейка координат (8 px), иначе — нормализованные аргументы.</summary>
    private static string Key(string tool, string arguments)
    {
        int? x = null;
        int? y = null;
        try
        {
            using var document = JsonDocument.Parse(arguments);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("x", out var xElement) && xElement.TryGetInt32(out var xValue)) x = xValue;
                if (root.TryGetProperty("y", out var yElement) && yElement.TryGetInt32(out var yValue)) y = yValue;
            }
        }
        catch (JsonException)
        {
            // Невалидные аргументы — ниже отработает текстовый ключ.
        }

        if (x is null || y is null)
            return tool + "|txt:" + (arguments.Length <= 80 ? arguments : arguments[..80]);

        // Ячейка 8 px: «клик рядом» тем же действием — та же цель, а не новая.
        return $"{tool}|{x.Value / 8 * 8}:{y.Value / 8 * 8}";
    }

    private sealed class TargetEntry
    {
        public int Count { get; set; }
        public int NoEffect { get; set; }
    }
}
