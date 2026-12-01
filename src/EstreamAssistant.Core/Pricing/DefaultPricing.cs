using System.Globalization;
using EstreamAssistant.Core.Models;

namespace EstreamAssistant.Core.Pricing;

/// <summary>Where "Price from cost" gets its percent.</summary>
public enum MarginSource
{
    /// <summary>The same markup/margin for every item (Settings > Pricing).</summary>
    Flat,
    /// <summary>The item's category target GP% in eStream (its department's when the category has none).</summary>
    Category,
}

/// <summary>The markup or margin "Price from cost" uses for one item, and the words for it.</summary>
public sealed record DefaultRule(PricingMode Mode, decimal Pct, string Label)
{
    public PriceResult Calculate(decimal cost, IReadOnlyCollection<int>? endings) => PricingCalculator.Calculate(cost, Mode, Pct, endings);
}

public static class DefaultPricing
{
    /// <summary>
    /// The rule for an item in <paramref name="category"/> (null = not known). With <see cref="MarginSource.Category"/>,
    /// eStream's TargetGP is a gross margin, so it is used as a margin. A category (and department) with no target,
    /// or a target that can't be priced (0 or 100+), falls back to the flat default.
    /// </summary>
    public static DefaultRule For(MarginSource source, PricingMode flatMode, decimal flatPct, CategoryInfo? category)
    {
        var flat = $"{(flatMode == PricingMode.Markup ? "Markup" : "Margin")} {Pct(flatPct)}%";
        if (source != MarginSource.Category) return new(flatMode, flatPct, flat);
        if (category is { TargetGp: > 0 and < 100 } c)
            return new(PricingMode.Margin, c.TargetGp, $"Margin {Pct(c.TargetGp)}% · {c.Name.Trim()}");
        var why = category is null ? "no category" : $"{category.Name.Trim()} has no target";
        return new(flatMode, flatPct, $"{flat} · {why}");
    }

    private static string Pct(decimal p) => p.ToString("0.##", CultureInfo.InvariantCulture);
}
