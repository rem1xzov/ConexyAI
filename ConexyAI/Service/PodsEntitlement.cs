using ConexyAI.DbContext;
using ConexyAI.Entity;
using ConexyAI.Model;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ConexyAI.Service;

/// <summary>
/// The single source of truth for whether a user may use Pods. Only ProMax, Ultra and Admin
/// have access; expired paid tiers resolve to Free through <see cref="SubscriptionService.EffectiveTier"/>.
/// Controllers use <see cref="GateAsync"/> for the HTTP 403 contract, and the Pod worker uses
/// <see cref="IsAllowedAsync"/> before claiming work for the model.
/// </summary>
public static class PodsEntitlement
{
    public const string Code = "pods_plan";
    public const string Message = "Pods доступны на тарифах ProMax и Ultra.";

    public static bool IsAllowed(SubscriptionTier tier) =>
        tier is SubscriptionTier.ProMax or SubscriptionTier.Ultra or SubscriptionTier.Admin;

    public static bool IsAllowed(User? user, DateTime now) =>
        IsAllowed(SubscriptionService.EffectiveTier(user, now));

    public static async Task<bool> IsAllowedAsync(DbConexy db, Guid userId, CancellationToken ct = default)
    {
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        return IsAllowed(user, DateTime.UtcNow);
    }

    public static IActionResult Denied() => new ObjectResult(new { code = Code, message = Message })
    {
        StatusCode = StatusCodes.Status403Forbidden
    };

    /// <summary>Returns null when Pods are allowed, otherwise the HTTP 403 response.</summary>
    public static async Task<IActionResult?> GateAsync(DbConexy db, Guid userId, CancellationToken ct = default) =>
        await IsAllowedAsync(db, userId, ct) ? null : Denied();
}
