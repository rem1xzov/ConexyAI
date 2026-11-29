namespace ConexyAI.Service;

// ORCHESTRA_STATE: раньше состояние команды помощников жило в статических словарях
// ConexyAgentRunner (WorkerActivity, WorkerLabels, TeamBoards, TeamTokensSpent, TeamRuns).
// На долгоживущем сервере и в параллельных прогонах/тестах это давало утечки и смешивание
// прогонов: запись, не удалённая на каком-то пути выхода, оставалась в процессе навсегда.
//
// Теперь состояние принадлежит прогону: TeamExecution создаётся при запуске команды и
// снимается/освобождается при её завершении (успех, ошибка или отмена). Реестр — синглтон,
// поэтому раннеры в дочерних DI-scope (помощники) видят один и тот же TeamExecution.

/// <summary>
/// Живые команды помощников текущего процесса. Ключ — id прогона (taskId); значение —
/// <see cref="TeamExecution"/> с активностью, метками, доской и расходом токенов этой команды.
/// </summary>
public interface ITeamExecutionRegistry
{
    /// <summary>
    /// Возвращает живую команду прогона или создаёт новую через <paramref name="ctsFactory"/>.
    /// Повторный spawn в рамках живого прогона возвращает тот же объект (отчёты не теряются);
    /// отменённая/освобождённая команда заменяется новой, старая при этом освобождается.
    /// </summary>
    TeamExecution GetOrCreate(Guid taskId, Func<CancellationTokenSource> ctsFactory);

    /// <summary>Живая команда прогона или <c>null</c>.</summary>
    TeamExecution? Find(Guid taskId);

    /// <summary>
    /// Снимает команду с учёта, НЕ освобождая её: на дренаже вызывающий сначала дождётся
    /// помощников (их отчёты), и только потом освободит состояние.
    /// </summary>
    bool TryRemove(Guid taskId, out TeamExecution execution);

    /// <summary>
    /// Снимает и освобождает команду (отменяет и освобождает токены, помечает состояние
    /// освобождённым). Идемпотентно; используется на всех путях выхода.
    /// </summary>
    bool Remove(Guid taskId);

    /// <summary>Сколько команд сейчас живёт. Для диагностики и тестов.</summary>
    int ActiveCount { get; }
}
