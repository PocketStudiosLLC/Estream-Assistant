using System.Globalization;
using EstreamAssistant.Core.Data;
using EstreamAssistant.Core.Models;
using EstreamAssistant.Core.Pricing;

namespace EstreamAssistant.Core.Changes;

/// <summary>What is known about a new item before it's made (from a receipt line, the chat, or the owner).</summary>
public sealed record NewItemHints
{
    public required string Upc { get; init; }
    public string Name { get; init; } = "";
    public string Size { get; init; } = "";
    /// <summary>Price paid for one case/pack (receipt), or null.</summary>
    public decimal? CasePrice { get; init; }
    /// <summary>Price paid for one selling unit, when that's what the receipt prints.</summary>
    public decimal? UnitPrice { get; init; }
    public decimal? PacksPerCase { get; init; }
    public decimal? UnitsPerPack { get; init; }
    /// <summary>The selling price the owner asked for; null = work it out from the cost.</summary>
    public decimal? Price { get; init; }
    public int? For { get; init; }
    public int? CategoryId { get; init; }
    public int? Deposit { get; init; }
    public int? Levy { get; init; }
    public string? ShelfCode { get; init; }
    public int? VendorId { get; init; }
    public string Reason { get; init; } = "";
}

/// <summary>A filled-in new item for the owner to check. <see cref="Notes"/> say where each guess came from.</summary>
public sealed record NewItemDraft(ChangeRequest Request, CategoryInfo? Category, IReadOnlyList<string> Notes, IReadOnlyList<string> LookAlikes)
{
    public NewItemSpec Spec => Request.NewItem!;
}

/// <summary>
/// Fills in a new item from what the app already knows (no cloning): the name, cost and pack size from the receipt,
/// the category and deposit / fee from items with a similar name, and the price from the store's pricing rule
/// (Settings > Pricing: the category's target GP%, or the flat markup) with the price endings. Nothing is saved.
/// </summary>
public sealed class NewItemDrafter(ItemLookupService lookup, Func<CategoryInfo?, DefaultRule> ruleFor, Func<IReadOnlyCollection<int>> endings)
{
    /// <summary>Look-alikes below this name match aren't used for guesses.</summary>
    public const int MinMatchPercent = 45;

    public async Task<NewItemDraft> DraftAsync(NewItemHints h, CancellationToken ct = default)
    {
        var notes = new List<string>();
        var desc = NewItemValidator.Clean(h.Name, NewItemValidator.MaxDescription);
        var size = NewItemValidator.Clean(h.Size, NewItemValidator.MaxSize);

        IReadOnlyList<CategoryInfo> categories = [];
        try { categories = await lookup.Repository.GetCategoriesAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add("The categories couldn't be read: pick one."); }

        // Items with a similar name: the category, deposit and fee usually match theirs.
        var alike = new List<(Item Item, int Pct)>();
        if (desc.Length > 0)
        {
            var found = await lookup.FindAsync(desc, 10, ct).ConfigureAwait(false);
            foreach (var m in found.Matches.Where(m => m.MatchPercent >= MinMatchPercent && !m.Item.Inactive))
                if (await lookup.Repository.GetByBarcodeAsync(m.Item.Upc, ct).ConfigureAwait(false) is { Inactive: false } it)
                    alike.Add((it, m.MatchPercent));
        }

        CategoryInfo? category = null;
        if (h.CategoryId is int asked) category = categories.FirstOrDefault(c => c.Id == asked);
        if (category is null)
        {
            var vote = alike.Where(a => a.Item.CategoryId != 0).GroupBy(a => a.Item.CategoryId)
                .Select(g => (Id: g.Key, Weight: g.Sum(a => a.Pct), Items: g.Select(a => a.Item.Description.Trim()).ToList()))
                .OrderByDescending(g => g.Weight).FirstOrDefault();
            if (vote.Id != 0 && categories.FirstOrDefault(c => c.Id == vote.Id) is { } c)
            {
                category = c;
                notes.Add($"Category {c.Id} {c.Name.Trim()}, like {Names(vote.Items)}.");
            }
            else notes.Add(alike.Count > 0 ? "The similar items have no category set: pick one." : "No similar item found: pick the category.");
        }
        var sameCategory = alike.Where(a => category is not null && a.Item.CategoryId == category.Id).Select(a => a.Item).ToList();

        int deposit = h.Deposit ?? Common(sameCategory, i => i.Deposit, "Deposit", notes);
        int levy = h.Levy ?? Common(sameCategory, i => i.Levy, "Fee/levy", notes);

        var packs = h.PacksPerCase is > 0 ? decimal.Truncate(h.PacksPerCase.Value) : 1;
        var units = h.UnitsPerPack is > 0 ? decimal.Truncate(h.UnitsPerPack.Value) : 1;
        decimal? caseCost = h.CasePrice is > 0 ? h.CasePrice
            : h.UnitPrice is > 0 ? PricingCalculator.RoundToCent(h.UnitPrice.Value * packs * units) : null;
        if (h.PacksPerCase is null && h.UnitsPerPack is null && caseCost is not null)
            notes.Add("Case size 1 × 1 (bought one at a time). Change it if it comes in a case.");

        decimal? price = h.Price;
        int forQty = h.For is > 1 ? h.For.Value : 1;
        if (price is null && caseCost is > 0)
        {
            var unit = PricingCalculator.SellCost(caseCost.Value, packs, units, 0);
            var rule = ruleFor(category);
            var r = rule.Calculate(unit * forQty, endings());
            price = r.Price;
            notes.Add($"Price {ChangeValidator.M(r.Price)} from cost {ChangeValidator.M(unit)} ({rule.Label}).");
        }
        else if (price is null) notes.Add("No cost known: type the price.");

        var request = new ChangeRequest
        {
            Upc = h.Upc,
            Price = price,
            For = forQty,
            CaseCost = caseCost ?? 0,
            Deposit = deposit,
            Levy = levy,
            // No shelf code: the UPC (owner's rule; eStream won't keep a blank one).
            ShelfCode = string.IsNullOrWhiteSpace(h.ShelfCode) ? EstreamAssistant.Core.Upc.UpcNormalizer.Normalize(h.Upc).TrimStart('0') : h.ShelfCode.Trim(),
            VendorId = h.VendorId,
            Reason = h.Reason,
            NewItem = new NewItemSpec
            {
                Description = desc,
                PosName = NewItemValidator.Clean(desc, NewItemValidator.MaxPosName),
                Size = size,
                CategoryId = category?.Id ?? 0,
                PacksPerCase = packs,
                UnitsPerPack = units,
            },
        };
        return new NewItemDraft(request, category, notes, alike.Take(5).Select(a => $"{a.Item.Description.Trim()} ({a.Item.Upc})").ToList());
    }

    /// <summary>The code most similar items share (more than half of them), else 0 with a note to check it.</summary>
    private static int Common(List<Item> items, Func<Item, int> code, string what, List<string> notes)
    {
        if (items.Count == 0) return 0;
        var top = items.GroupBy(code).OrderByDescending(g => g.Count()).First();
        if (top.Count() * 2 > items.Count)
        {
            if (top.Key != 0) notes.Add($"{what} {top.Key.ToString(CultureInfo.InvariantCulture)}, like {Names(top.Select(i => i.Description.Trim()).ToList())}.");
            return top.Key;
        }
        notes.Add($"Similar items have different {what.ToLowerInvariant()} codes: check it.");
        return 0;
    }

    private static string Names(List<string> names) =>
        names.Count <= 2 ? string.Join(" and ", names) : $"{names[0]}, {names[1]} and {names.Count - 2} more";
}
