using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ConexyAI.DbContext;
using ConexyAI.Entity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Service.Auth;

public sealed record PendingGitHubSignup(VerifiedGitHubSignup Profile, string? MobileChallenge);
public sealed record GitHubSignupForm(string Id, PendingGitHubSignup Signup);

/// <summary>
/// A browser-side random key gives access only to a short-lived sign-up ticket. The DB holds just
/// its hash and the protected provider profile, never an OAuth code/token. Consumption is atomic
/// across replicas so a stale ticket cannot sign into a registered or deleted account.
/// </summary>
public sealed class GitHubSignupTickets(DbConexy db, ISecretProtector protector, TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public async Task<string> IssueAsync(VerifiedGitHubSignup profile, string? mobileChallenge, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var expired = db.GitHubSignupTickets.Where(x => x.ExpiresAt <= now).OrderBy(x => x.ExpiresAt).Take(64);
        if (db.Database.IsRelational())
            await db.GitHubSignupTickets.Where(x => expired.Select(t => t.CodeHash).Contains(x.CodeHash)).ExecuteDeleteAsync(ct);
        else
            db.GitHubSignupTickets.RemoveRange(await expired.ToListAsync(ct));

        var code = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        db.GitHubSignupTickets.Add(new()
        {
            CodeHash = Hash(code),
            ProtectedProfile = protector.Protect(JsonSerializer.Serialize(new PendingGitHubSignup(profile, mobileChallenge)))
                ?? throw new InvalidOperationException("Could not protect the pending GitHub profile."),
            ExpiresAt = now + Lifetime
        });
        await db.SaveChangesAsync(ct);
        return code;
    }

    public async Task<GitHubSignupForm?> ReadAsync(string code, CancellationToken ct)
    {
        var hash = Hash(code);
        var now = time.GetUtcNow().UtcDateTime;
        var row = await db.GitHubSignupTickets.AsNoTracking().FirstOrDefaultAsync(
            x => x.CodeHash == hash && x.ExpiresAt > now, ct);
        if (row is null || protector.Unprotect(row.ProtectedProfile) is not { } payload)
            return null;

        var signup = JsonSerializer.Deserialize<PendingGitHubSignup>(payload);
        return signup is null ? null : new(hash, signup);
    }

    public async Task<bool> TryConsumeAsync(string id, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var matching = db.GitHubSignupTickets.Where(x => x.CodeHash == id && x.ExpiresAt > now);
        if (db.Database.IsRelational())
            return await matching.ExecuteDeleteAsync(ct) == 1;

        var row = await matching.FirstOrDefaultAsync(ct);
        if (row is null)
            return false;
        db.GitHubSignupTickets.Remove(row);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private static string Hash(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(code))).ToLowerInvariant();
}
