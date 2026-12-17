namespace ConexyAI.Model;

// SUBSCRIPTION_TIERS: добавлено 2026-09-17
// TIER_GO: добавлено 2026-09-26 — промежуточный тариф Go между Free и Pro (открывает Cowork).
// Порядок значений — это порядок тарифов «от младшего к старшему»; в базе тариф хранится СТРОКОЙ
// (HasConversion<string>()), поэтому перенумерация безопасна.
public enum SubscriptionTier
{
    Free = 0,
    Go = 1,
    Pro = 2,
    Max = 3,
    // ULTRA: добавлено 2026-10-01 — тариф с самыми большими лимитами, продаётся помесячно.
    Ultra = 4,
    // ADMIN_UNLIMITED: добавлено 2026-09-19 — synthetic tier for admins (unlimited).
    Admin = 5
}

/// <summary>Compatibility at storage, API, and billing boundaries. New output is always Max.</summary>
public static class SubscriptionTierNames
{
    public const string LegacyMax = "ProMax";
    public static string Canonical(string? value) =>
        (string.Equals(value?.Trim(), LegacyMax, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(value?.Trim(), nameof(SubscriptionTier.Max), StringComparison.OrdinalIgnoreCase))
            ? nameof(SubscriptionTier.Max) : value?.Trim() ?? string.Empty;

    public static bool TryParse(string? value, out SubscriptionTier tier) =>
        Enum.TryParse(Canonical(value), true, out tier) && Enum.IsDefined(tier);
    public static SubscriptionTier FromStorage(string value) =>
        TryParse(value, out var tier) ? tier : throw new InvalidOperationException($"Unknown subscription tier: {value}");
}
