using Microsoft.Extensions.Caching.Memory;
using System.Text.RegularExpressions;

namespace ConexyAI.Service;

// Immutable, shared instructions. No prompt text or user identifiers are cached globally.
internal static class BuiltInSkills
{
    internal sealed record Skill(string Id, string Guide, string Reminder);
    private static readonly Skill Site = new("web-design",
        """
        Сначала определи аудиторию, основное действие и характер бренда. Для существующего сайта сохраняй его язык.
        Для нового выбери конкретную визуальную идею из предмета сайта. Продукт покажи в действии, для места передай атмосферу,
        для издания выстрой редакционную сетку. Создай один ясный фокус первого экрана, различимые уровни шрифта,
        ритм отступов и палитру с осмысленным акцентом. Используй содержательные изображения с подходящим кадрированием.
        Не заполняй страницу одинаковыми карточками, декоративными градиентами, бейджами и выдуманными отзывами.
        Пиши точный текст на языке пользователя. Реализуй основное действие от начала до результата.
        """, "Сохрани визуальную идею сайта, иерархию, реальные тексты и рабочее основное действие. Избегай шаблонных карточек и декора.");
    private static readonly Skill App = new("product-ui",
        "Начни с главного сценария и структуры данных. Сохрани компоненты проекта. Сделай частые действия доступными, таблицы читаемыми, фильтры обратимыми. Предусмотри загрузку, пустой результат, ошибку и повтор. Для рабочего интерфейса не добавляй рекламную шапку.",
        "Сохрани главный сценарий, плотность данных и состояния загрузки, ошибки и пустого результата.");
    private static readonly Skill WebGame = new("web-game",
        "Запускай игру прямо на странице. Раздели логические координаты и размер canvas, учитывай devicePixelRatio и resize. Используй requestAnimationFrame, ограничь delta после смены вкладки. Поддержи клавиатуру и касания, не перехватывай прокрутку вне игры. Проверь старт, управление, столкновения, проигрыш и повторный запуск без второго игрового цикла.",
        "Проверь масштаб canvas, игровой цикл, клавиатуру, касания, паузу и чистый рестарт.");
    private static readonly Skill Game = new("gameplay",
        "Определи цель игрока, основное действие и обратную связь. Сначала собери играбельный цикл с понятным стартом, условиями победы или поражения и рестартом. Раздели ввод, симуляцию и отрисовку, учитывай время кадра. Проверь границы, коллизии и баланс. Используй цельный художественный стиль, читаемые силуэты и ненавязчивый HUD.",
        "Сохрани игровой цикл, понятную обратную связь, коллизии, баланс и рестарт.");
    private static readonly Skill Debug = new("debug",
        "Воспроизведи симптом либо зафиксируй, чего не хватает для воспроизведения. Проследи путь данных до первого неверного состояния. Проверь одну гипотезу за раз. Используй имеющуюся регрессионную проверку или добавь недостающую. Внеси минимальное исправление и повтори исходный сценарий. Не скрывай сбой отключением проверок.",
        "Проверь первопричину и повтори исходный сценарий после исправления.");
    private static readonly Skill Code = new("implementation",
        "Перед созданием нового модуля прочитай ближайший аналог и его тест. Сохрани форму экспорта и импорта, соглашения об ошибках и формат файлов. Для сложных зависимых этапов составь короткий план. Проверь вызывающий код, совместимость и границы ошибок. Внеси минимальное связное изменение в стиле проекта. Не трогай чужие правки. Запусти релевантные тесты и сборку, укажи непроверенные случаи.",
        "Сохрани контракт и стиль проекта, проверь места вызова и тесты.");
    private static readonly Skill Tests = new("testing",
        "Сформулируй наблюдаемое поведение. Покрой нормальный путь, границы и отказы. Изолируй время, сеть и состояние. Для регрессии проверь, что тест ловит исходную ошибку, а затем проходит с исправлением. Не ослабляй ожидания ради зелёного результата.",
        "Проверь нормальный путь, границы и отказ. Подтверди результат запуском.");
    private static readonly Skill React = new("react",
        "Проверь версию React и границу серверных и клиентских компонентов. Не дублируй вычисляемые значения в состоянии. Избегай последовательных независимых запросов, очищай подписки, сохраняй стабильные ключи. Измерь узкое место до добавления мемоизации.",
        "Проверь состояние, эффекты, ключи и лишние запросы React.");
    private static readonly Skill Review = new("web-check",
        "При наличии браузерных инструментов открой результат на узком и широком экране. Проверь переполнение, фокус клавиатуры, подписи, контраст, загрузку ресурсов и консоль. Пройди основной сценарий, исправь найденное и повтори проверку. Без браузера явно отметь пределы проверки.",
        "Проверь мобильную и широкую версии, фокус, консоль и основной сценарий.");
    private static readonly Skill Refactor = new("refactor",
        "Зафиксируй текущее поведение тестами. Проследи публичные контракты, импорты и зависимости. Переноси по одной ответственности, проверяя сборку между этапами. Не совмещай перенос с изменением бизнес-правил.",
        "Сохрани поведение и публичные контракты, проверь сборку и тесты.");

    internal static Skill[] Select(string prompt)
    {
        var q = prompt[..Math.Min(prompt.Length, 8000)].ToLowerInvariant();
        bool Has(string pattern) => Regex.IsMatch(q, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (Has(@"без (?:встроенных )?скиллов|no skills|^\s*(?:объясни|расскажи|что такое|explain|what is)\b")) return [];
        var web = Has(@"сайт|лендинг|лэндинг|веб|браузер|страниц|интернет[ -]?магазин|\b(?:web|website|landing|browser|html|canvas|webgl|phaser|homepage)");
        var game = Has(@"\bигр(?:а|у|ы|ой|е|ушк\w*|ов\w*)?\b|(?:веб|мини)игр|game(?:s|play)?\b|godot|unity|змейк|платформер|тетрис");
        var react = Has(@"\breact\b|next\.?js|\.tsx\b");
        var app = Has(@"дашборд|личный кабинет|админк|интерфейс|панел\w* управлен|dashboard|\bui\b|\bcrm\b");
        if (Has(@"исправ|почини|ошибк|сломал|не работа|падает|\b(?:fix|bug|debug|crash)")) return react ? [Debug, React] : [Debug];
        if (Has(@"рефактор|refactor|переименуй|разбей класс")) return [Refactor, Tests];
        if (Has(@"напиши тест|добавь тест|покрой тест|write tests|unit tests|протестируй|проверь сайт|аудит сайта")) return web ? [Review] : [Tests];
        if (game && !Has(@"сайт (?:про|для|об)|лендинг (?:для )?игр|game website")) return web ? [Game, WebGame] : [Game];
        if (app || web || Has(@"фронтенд|frontend|дизайн|вёрстк|верстк")) return [app ? App : Site, react ? React : Review];
        if (react) return [React, Tests];
        if (Has(@"\bapi\b|бэкенд|backend|функци|метод|класс|миграци|код\b|скрипт|python|\bsql\b|c#|алгоритм|implement|\.js\b|\.cs\b|\bcli\b")) return [Code];
        return [];
    }

    private static readonly MemoryCache Cache = new(new MemoryCacheOptions { SizeLimit = 4096 });

    internal static void Forget(Guid user, Guid chat) => Cache.Remove((user, chat));

    internal static (string Ids, string Text)? ForChat(Guid user, Guid chat, string prompt, bool privateTurn, IEnumerable<string> history)
    {
        if (privateTurn || user == Guid.Empty || chat == Guid.Empty) return Resolve(prompt, []);
        var key = (user, chat);
        var previous = history.Take(8).ToArray();
        if (previous.Length == 0) Cache.Remove(key);
        var last = Cache.Get<Skill[]>(key);
        var chosen = Select(prompt);
        var result = Resolve(prompt, previous, last);
        if (result != null)
        {
            if (chosen.Length == 0) chosen = last ?? previous.Select(Select).FirstOrDefault(s => s.Length > 0) ?? [];
            Cache.Set(key, chosen, new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = TimeSpan.FromMinutes(40) });
        }
        else Cache.Remove(key);
        return result;
    }

    internal static (string Ids, string Text)? Resolve(string prompt, IEnumerable<string> previous, Skill[]? cached = null)
    {
        var selected = Select(prompt);
        if (Regex.IsMatch(prompt, @"без (?:встроенных )?скиллов|no skills", RegexOptions.IgnoreCase)) return null;
        var prior = cached ?? previous.Take(8).Select(Select).FirstOrDefault(s => s.Length > 0) ?? [];
        if (selected.Length == 0 && Regex.IsMatch(prompt, @"^\s*(?:ещ[её]|поменяй|переделай|добавь|продолж|измени|сделай (?:его|её|ярче|темнее)|теперь|убери|change|continue|add|make it)", RegexOptions.IgnoreCase)
            && !prompt.Contains("без скиллов", StringComparison.OrdinalIgnoreCase))
            selected = prior;
        if (selected.Length == 0) return null;
        return (string.Join(", ", selected.Select(s => s.Id)),
            "Встроенные рекомендации для текущей задачи. Явные пожелания пользователя и правила проекта имеют приоритет. Не запрашивай эти рекомендации через read_skill.\n" +
            string.Join("\n", selected.Select(s => $"[{s.Id}] " + (cached?.Contains(s) == true ? s.Reminder : s.Guide))));
    }
}
