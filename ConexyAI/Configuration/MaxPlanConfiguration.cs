using ConexyAI.Model;

namespace ConexyAI.Configuration;

/// <summary>Merge old and new names at the individual configuration-provider level. An existing
/// environment override for a single price or quota must still beat the defaults in appsettings.
/// At the same priority, the canonical key wins. No effect on other plans.</summary>
public static class MaxPlanConfiguration
{
    public static void Apply(IConfigurationRoot root, SubscriptionLimitsOptions options) =>
        Merge(root, SubscriptionLimitsOptions.SectionName, options.Max);

    public static void Apply(IConfigurationRoot root, PaymentPlansOptions options)
    {
        var prefix = PaymentPlansOptions.SectionName + ":Plans";
        if (!root.GetSection(prefix + ":" + SubscriptionTierNames.LegacyMax).Exists()) return;
        var max = options.Find(nameof(SubscriptionTier.Max)) ?? new PaymentPlan();
        Merge(root, prefix, max);
        max.Tier = SubscriptionTierNames.Canonical(max.Tier);
        options.Plans[nameof(SubscriptionTier.Max)] = max;
        options.Plans.Remove(SubscriptionTierNames.LegacyMax);
    }

    private static void Merge<T>(IConfigurationRoot root, string prefix, T target) where T : class
    {
        var old = prefix + ":" + SubscriptionTierNames.LegacyMax;
        if (!root.GetSection(old).Exists()) return;
        var current = prefix + ":" + nameof(SubscriptionTier.Max);
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var keys = root.GetSection(current).GetChildren().Concat(root.GetSection(old).GetChildren())
            .Select(s => s.Key).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var key in keys)
        foreach (var provider in root.Providers.Reverse())
        {
            if (!provider.TryGet(current + ":" + key, out var value) &&
                !provider.TryGet(old + ":" + key, out value)) continue;
            values[key] = value;
            break;
        }
        new ConfigurationBuilder().AddInMemoryCollection(values).Build().Bind(target);
    }
}
