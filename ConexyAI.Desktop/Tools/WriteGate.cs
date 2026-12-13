namespace ConexyAI.Desktop.Tools;

// WRITE_ESCALATION: добавлено 2026-12-13 (идея DeepSeek Harness, dsh-sandbox escalation ladder). Запись
// внутри рабочей папки — как раньше. Запись ВНЕ папки требует явного `sandbox_permissions:
// "danger-full-access"` и `justification`, и выполняется только после одноразового подтверждения
// пользователя (dangerous command). Грант одноразовый — ничего не запоминается.
public static class WriteGate
{
    public const string DangerAccess = "danger-full-access";

    public const string EscalationHint =
        "Чтобы записать вне рабочей папки, повтори вызов с `sandbox_permissions: \"danger-full-access\"` " +
        "и полем `justification` (короткое объяснение, зачем файл менять вне проекта).";

    /// <summary>
    /// Разрешает путь для записи с эскалацией. Внутри проекта — обычная запись (снимок /rewind, защита
    /// .git). Вне — только с danger-full-access и подтверждением; места с ключами/учётными данными
    /// запрещены всегда.
    /// </summary>
    public static async Task<string> ResolveWriteAsync(
        PathGuard guard, ToolArgs args, string tool, ICommandApprover? approver, CancellationToken ct)
    {
        var raw = args.Required("path", tool);
        var full = guard.ResolveAbsolute(raw);
        if (guard.IsInsideRoot(full))
            return guard.ResolveForWrite(raw);

        // Путь выходит за рабочую папку — нужна явная эскалация, как в DSH.
        if (!string.Equals(args.Str("sandbox_permissions"), DangerAccess, StringComparison.OrdinalIgnoreCase))
            throw new ToolException(
                $"[sandbox: запись вне рабочей папки запрещена] Путь '{raw}' за пределами '{guard.Root}'. {EscalationHint}");

        guard.RejectSecretWrite(full);
        if (approver is null)
            throw new ToolException("Подтверждение записи вне проекта недоступно (нет интерфейса подтверждения).");

        var details = args.Str("justification") is { Length: > 0 } reason ? $"{full}\n{reason}" : full;
        if (!await approver.ApproveSensitiveAsync("Запись вне проекта", details, guard.Root, ct))
            throw new ToolException("Пользователь не разрешил запись вне проекта. Не повторяй её; предложи другой путь.");
        return full;
    }
}
