namespace ConexyAI.Entity;

// HANDOFF_PERSIST: добавлено 2026-11-29. Одноразовые коды передачи сессии (вход из мобильного
// приложения / визуального десктопа и DOMAIN_SSO) раньше лежали в статических
// ConcurrentDictionary внутри AuthController. Это работало только в пределах одного процесса:
// перезапуск API или ответ второй реплики терял код, и вход обрывался; просроченные записи
// вычищались лишь случайно, при следующей выдаче. Теперь код — строка в БД: выдаётся вставкой
// с уникальным индексом, гасится одним условным UPDATE, переживает рестарт и общий для всех
// реплик.
/// <summary>Which login flow a one-time handoff code belongs to.</summary>
public enum HandoffCodeKind
{
    /// <summary>
    /// Mobile app (and the visual desktop window): the row carries the already-issued
    /// <see cref="HandoffCodeEntity.TokenPayload"/> that is returned to the client on exchange.
    /// </summary>
    Mobile = 0,

    /// <summary>
    /// Domain SSO handoff: the row carries only the user id; the receiving domain builds a fresh
    /// session from the current database state (same as a normal login).
    /// </summary>
    Domain = 1
}

/// <summary>
/// A single-use login handoff code, durable across API restarts and replicas.
/// <para>
/// The raw code is never stored: only its SHA-256 hash (<see cref="CodeHash"/>, the unique key used
/// by the atomic consume). For mobile/desktop codes the issued <c>TokenResponse</c> is serialized
/// and encrypted (see <c>HandoffCodeService</c>) into <see cref="TokenPayload"/>; domain codes carry
/// no token at all. <see cref="ConsumedAt"/> is the single-use latch: the row can be claimed only by
/// an UPDATE whose WHERE clause still sees it as unconsumed and unexpired.
/// </para>
/// <para>
/// Rows are short-lived (<c>HandoffCodeService.Ttl</c> — two minutes) and expired ones are removed
/// in bounded batches when a new code is issued, so the table cannot grow without limit.
/// </para>
/// </summary>
public class HandoffCodeEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Lower-case hex SHA-256 of the code handed to the client. Unique — the primary lookup key.</summary>
    public string CodeHash { get; set; } = null!;

    /// <summary>Mobile/deep-link handoff or domain SSO handoff.</summary>
    public HandoffCodeKind Kind { get; set; }

    /// <summary>Owner of the session this code transfers. Real FK to <c>users</c>: deleting a user kills their codes.</summary>
    public Guid UserId { get; set; }

    /// <summary>
    /// Encrypted JSON of the issued <c>TokenResponse</c> (token, expiry, lifetime) for
    /// <see cref="HandoffCodeKind.Mobile"/>. <c>null</c> for domain codes, which need no token.
    /// </summary>
    public string? TokenPayload { get; set; }

    /// <summary>
    /// PKCE S256 code challenge the mobile flow bound the code to (RFC 7636). Empty for the visual
    /// desktop handoff: that code is delivered into the client's own window, so PKCE does not apply.
    /// </summary>
    public string Challenge { get; set; } = string.Empty;

    /// <summary>Optional audit context (for domain SSO: the target product host the code was minted for).</summary>
    public string? Metadata { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime ExpiresAt { get; set; }

    /// <summary>Set atomically by the single winning consume. <c>null</c> = still redeemable.</summary>
    public DateTime? ConsumedAt { get; set; }
}
