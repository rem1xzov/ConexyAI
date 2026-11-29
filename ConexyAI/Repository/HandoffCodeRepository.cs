using ConexyAI.DbContext;
using ConexyAI.Entity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ConexyAI.Repository;

// HANDOFF_PERSIST: добавлено 2026-11-29 — хранилище одноразовых кодов передачи сессии.
/// <summary>
/// Durable storage for one-time handoff codes with an atomic single-use consume.
/// The raw code is hashed by the caller; this layer only sees hashes.
/// </summary>
public interface IHandoffCodeRepository
{
    /// <summary>
    /// Inserts a code row. Returns <c>false</c> when the unique code hash already exists (the caller
    /// must then mint another code); any other database error propagates.
    /// </summary>
    Task<bool> TryAddAsync(HandoffCodeEntity entity, CancellationToken ct = default);

    /// <summary>
    /// Atomically claims a live code: exactly one caller can ever receive a non-null result for a
    /// given code, even when several replicas race on it. Expired and already-consumed codes return
    /// <c>null</c>. The returned row has <see cref="HandoffCodeEntity.ConsumedAt"/> set to
    /// <paramref name="nowUtc"/>, but its token payload is still encrypted — the service decrypts it.
    /// </summary>
    Task<HandoffCodeEntity?> TryConsumeAsync(
        string codeHash, HandoffCodeKind kind, DateTime nowUtc, CancellationToken ct = default);

    /// <summary>
    /// Deletes up to <paramref name="maxRows"/> expired rows (oldest first) and returns how many were
    /// removed. Bounded so an opportunistic sweep during issuing never turns into an unbounded delete.
    /// </summary>
    Task<int> DeleteExpiredAsync(DateTime cutoffUtc, int maxRows, CancellationToken ct = default);
}

public class HandoffCodeRepository : IHandoffCodeRepository
{
    private readonly DbConexy _context;

    // The in-memory provider used by the test suite supports neither ExecuteUpdate nor transactions.
    // The store it backs lives in this process, so a process-wide lock is what actually serialises two
    // "replicas" (two contexts over the same in-memory root) in those tests; production never takes it.
    private static readonly SemaphoreSlim InMemoryConsumeLock = new(1, 1);

    public HandoffCodeRepository(DbConexy context)
    {
        _context = context;
    }

    public async Task<bool> TryAddAsync(HandoffCodeEntity entity, CancellationToken ct = default)
    {
        try
        {
            await _context.HandoffCodes.AddAsync(entity, ct);
            await _context.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            // Lost a (theoretical) collision: detach the failed row so it cannot be saved again and let
            // the caller mint a fresh code.
            _context.Entry(entity).State = EntityState.Detached;
            return false;
        }
    }

    public async Task<HandoffCodeEntity?> TryConsumeAsync(
        string codeHash, HandoffCodeKind kind, DateTime nowUtc, CancellationToken ct = default)
    {
        if (!_context.Database.IsRelational())
            return await ConsumeInMemoryAsync(codeHash, kind, nowUtc, ct);

        // Read the payload first (detached), then claim the row with ONE conditional UPDATE.
        var row = await _context.HandoffCodes
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.CodeHash == codeHash && x.Kind == kind, ct);
        if (row is null || row.ConsumedAt is not null || row.ExpiresAt <= nowUtc)
            return null;

        // UPDATE conexy_handoff_code SET "ConsumedAt" = @now
        //  WHERE "Id" = @id AND "ConsumedAt" IS NULL AND "ExpiresAt" > @now
        //
        // This is the whole single-use gate. PostgreSQL locks the matching row for the UPDATE; a
        // concurrent consume either waits and then re-checks the WHERE on the updated version (sees
        // "ConsumedAt" set, so it affects 0 rows) or affects 0 rows straight away. There is no
        // read-then-delete window in which both callers could win.
        var affected = await _context.HandoffCodes
            .Where(x => x.Id == row.Id && x.ConsumedAt == null && x.ExpiresAt > nowUtc)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ConsumedAt, nowUtc), ct);

        if (affected != 1)
            return null;

        DetachTracked(row.Id);
        return row;
    }

    public async Task<int> DeleteExpiredAsync(DateTime cutoffUtc, int maxRows, CancellationToken ct = default)
    {
        if (maxRows <= 0)
            return 0;

        // Load-and-remove instead of ExecuteDeleteAsync: the in-memory provider used by the test suite
        // does not support ExecuteDelete. Take(maxRows) keeps the sweep bounded on both providers.
        var stale = await _context.HandoffCodes
            .Where(x => x.ExpiresAt < cutoffUtc)
            .OrderBy(x => x.ExpiresAt)
            .Take(maxRows)
            .ToListAsync(ct);

        if (stale.Count == 0)
            return 0;

        _context.HandoffCodes.RemoveRange(stale);
        await _context.SaveChangesAsync(ct);
        return stale.Count;
    }

    /// <summary>
    /// Non-relational fallback (tests only): with no atomic UPDATE available, a process-wide lock
    /// around read-check-write gives the same single-winner guarantee for contexts over one database.
    /// </summary>
    private async Task<HandoffCodeEntity?> ConsumeInMemoryAsync(
        string codeHash, HandoffCodeKind kind, DateTime nowUtc, CancellationToken ct)
    {
        await InMemoryConsumeLock.WaitAsync(ct);
        try
        {
            var row = await _context.HandoffCodes
                .FirstOrDefaultAsync(x => x.CodeHash == codeHash && x.Kind == kind, ct);

            if (row is null || row.ConsumedAt is not null || row.ExpiresAt <= nowUtc)
                return null;

            row.ConsumedAt = nowUtc;
            await _context.SaveChangesAsync(ct);
            return row;
        }
        finally
        {
            InMemoryConsumeLock.Release();
        }
    }

    /// <summary>
    /// The bulk UPDATE bypasses the change tracker; drop any stale tracked copy of the claimed row so
    /// it cannot be written back (for example by a later cleanup sweep in the same request scope).
    /// </summary>
    private void DetachTracked(Guid id)
    {
        var local = _context.HandoffCodes.Local.FirstOrDefault(x => x.Id == id);
        if (local is not null)
            _context.Entry(local).State = EntityState.Detached;
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
