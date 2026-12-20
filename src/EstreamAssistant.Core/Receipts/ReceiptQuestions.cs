using System.Globalization;

namespace EstreamAssistant.Core.Receipts;

/// <summary>What the owner has to do for a receipt row before it can go on a stock sheet.</summary>
public enum QuestionKind
{
    /// <summary>No eStream item found: scan its barcode.</summary>
    ScanBarcode,
    /// <summary>Several items could match: pick one, or scan the barcode.</summary>
    PickItem,
    /// <summary>Claude couldn't read the row: the owner reads it off the receipt (barcode and quantity).</summary>
    ReadLine,
    /// <summary>The item is known but no quantity was read.</summary>
    Quantity,
    /// <summary>eStream has no case size, so the units received are unknown.</summary>
    Units,
    /// <summary>Something looks off (case size 1 × 1, line total doesn't add up): check it on the receipt.</summary>
    Confirm,
}

/// <summary>One thing the owner needs to do for one receipt row, in plain words.</summary>
public sealed record ReceiptQuestion(int Line, QuestionKind Kind, string Text, string Detail)
{
    /// <summary>Other rows with the same item (scanned more than once at the till): one answer covers them all.</summary>
    public IReadOnlyList<int> Also { get; init; } = [];
    /// <summary>Every row this question answers.</summary>
    public IEnumerable<int> Lines => Also.Prepend(Line);
    public bool Covers(int line) => line == Line || Also.Contains(line);
    /// <summary>The card on the Building tab: the item's name (or the printed text when there's no item yet)...</summary>
    public string Heading { get; init; } = "";
    /// <summary>...then short points: the cost change and what to do.</summary>
    public IReadOnlyList<string> Bullets { get; init; } = [];
    /// <summary>The number the answer box starts with (Confirm: the units the app worked out). OK keeps it.</summary>
    public decimal? Suggested { get; init; }
    /// <summary>The answer box takes a barcode (scan or type).</summary>
    public bool WantsBarcode => Kind is QuestionKind.ScanBarcode or QuestionKind.PickItem or QuestionKind.ReadLine;
    /// <summary>The answer box takes a number (quantity or units).</summary>
    public bool WantsNumber => Kind is QuestionKind.ReadLine or QuestionKind.Quantity or QuestionKind.Units or QuestionKind.Confirm;
}

/// <summary>
/// The questions that stop receipt rows going on a stock sheet. Only what the stock sheet needs: the item, and how
/// many units came in. Cost questions (no price read) don't hold up the stock.
/// </summary>
public static class ReceiptQuestions
{
    /// <summary>
    /// Every open question for the receipt, in row order. Rows with the same printed item that need the same answer
    /// (the item, scanned 3 times at the till) share one question.
    /// </summary>
    public static IReadOnlyList<ReceiptQuestion> For(IEnumerable<ReceiptLine> lines, IReadOnlyDictionary<int, int?> onSheet)
    {
        var open = lines.Where(l => !onSheet.ContainsKey(l.Number)).OrderBy(l => l.Number).ToList();
        var result = new List<ReceiptQuestion>();
        var covered = new HashSet<int>();
        foreach (var l in open)
        {
            if (covered.Contains(l.Number) || For(l) is not { } q) continue;
            if (q.Kind is QuestionKind.ScanBarcode or QuestionKind.PickItem && SameItemKey(l) is { } key)
            {
                var also = open.Where(o => o.Number != l.Number && !covered.Contains(o.Number) && SameItemKey(o) == key
                                           && For(o)?.Kind == q.Kind).Select(o => o.Number).ToList();
                if (also.Count > 0)
                {
                    var rows = Rows([l.Number, .. also]);
                    q = q with
                    {
                        Also = also,
                        Text = q.Text.Replace($"row {l.Number} on the receipt", $"{rows} on the receipt (the same item, {also.Count + 1} times)",
                            StringComparison.Ordinal),
                    };
                    covered.UnionWith(also);
                }
            }
            result.Add(WithCard(q, l));
        }
        return result;
    }

    /// <summary>
    /// The owner's layout (hand-off 8): the item name, then • cost change • what to do, e.g.
    /// "This item adds 12 units?" with 12 already in the box.
    /// </summary>
    public static ReceiptQuestion WithCard(ReceiptQuestion q, ReceiptLine l)
    {
        var printed = l.Input.Text.Trim();
        var heading = l.Item?.Description.Trim() is { Length: > 0 } d ? d : printed.Length > 0 ? printed : $"Row {l.Number}";
        // No receipt row bullet: the row is already highlighted on the receipt and in the stock sheet rows below.
        var bullets = new List<string>();

        if (l.Item is { } item && l.NewCaseCost is decimal now && l.CostChangePct is decimal pct)
            bullets.Add(pct == 0
                ? $"Cost the same as eStream ({M(now)} a case)"
                : $"Cost changes by {(pct > 0 ? "+" : "")}{pct:0.#}% ({M(item.CaseCost)} → {M(now)} a case)");

        bullets.Add(q.Kind switch
        {
            QuestionKind.Confirm when l.ReceivedUnits is decimal u => $"This item adds {N(u)} unit{(u == 1 ? "" : "s")}?",
            QuestionKind.Units => "How many units came in?",
            QuestionKind.Quantity when l.Input.SharedQty is { } shared => $"How many came in? The receipt has {N(shared)} for this row and the rows next to it.",
            QuestionKind.Quantity => "How many came in? Type the quantity on the receipt.",
            QuestionKind.ScanBarcode => "Scan its barcode. Not in eStream yet? Scan it, then press New item…",
            QuestionKind.PickItem => "Pick it below, or scan its barcode.",
            QuestionKind.ReadLine => "Read it on the receipt: scan its barcode and type how many came in.",
            _ => q.Text,
        });
        return q with
        {
            Heading = heading,
            Bullets = bullets,
            Suggested = q.Kind == QuestionKind.Confirm ? l.ReceivedUnits : null,
        };
    }

    private static string M(decimal v) => v.ToString("C2", CultureInfo.GetCultureInfo("en-CA"));

    /// <summary>What makes two rows the same item: the printed code, else the printed name.</summary>
    private static string? SameItemKey(ReceiptLine l) => SameItemKey(l.Input);

    internal static string? SameItemKey(ReceiptLineInput input)
    {
        var code = input.Code?.Trim().TrimStart('0') ?? "";
        if (code.Length > 0) return "code:" + code;
        var text = string.Join(' ', input.Text.ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return text.Length > 0 ? "text:" + text : null;
    }

    private static string Rows(IReadOnlyList<int> n) =>
        "rows " + (n.Count == 2 ? $"{n[0]} and {n[1]}" : string.Join(", ", n.Take(n.Count - 1)) + " and " + n[^1]);

    /// <summary>
    /// The question for one row, or null when the row is ready or left out. An inactive item's row is asked about too:
    /// it can go on a sheet once the owner says to turn the item back on (inactive-report, 2026-12-19).
    /// </summary>
    public static ReceiptQuestion? For(ReceiptLine l)
    {
        // A price list row never goes on a stock sheet, so there's nothing to ask.
        if (l.Input.Skipped || l.Input.PriceOnly || l.WaitingForNewItem) return null;
        var row = $"row {l.Number} on the receipt";
        var printed = Quote(l.Input.Text);
        switch (l.Status)
        {
            case ReceiptLineStatus.Unreadable:
                return new(l.Number, QuestionKind.ReadLine,
                    $"Read {row} yourself{(printed.Length > 0 ? $" ({printed})" : "")}: scan the item's barcode and type how many came in.",
                    "Claude couldn't read this row for sure, so it didn't guess.");
            case ReceiptLineStatus.NoMatch:
                return new(l.Number, QuestionKind.ScanBarcode, $"Scan the barcode for {row}: {printed}",
                    "No eStream item matches this row. If it isn't in eStream yet, scan it, then press New item.");
            case ReceiptLineStatus.NeedsChoice:
                return new(l.Number, QuestionKind.PickItem, $"For {row}, is {printed} one of these?",
                    "If it's new or not listed, scan its barcode.");
        }
        if (l.Item is not { } item)
            return new(l.Number, QuestionKind.ScanBarcode, $"Scan the barcode for {row}: {printed}", "This row has no eStream item yet.");
        var name = Quote(item.Description);
        if (l.ReceivedUnits is not > 0)
        {
            return l.Qty is > 0
                ? new(l.Number, QuestionKind.Units, $"How many units came in for {row}: {name}?",
                    $"eStream doesn't say how many are in a case of {item.Description}, so the app can't work out the units.")
                : l.Input.SharedQty is { } shared
                ? new(l.Number, QuestionKind.Quantity, $"How many came in for {row}: {name}?",
                    $"The receipt has {N(shared)} for this row and the rows next to it together. Type how many of this one.")
                : new(l.Number, QuestionKind.Quantity, $"How many came in for {row}: {name}? Type the quantity on the receipt.",
                    "No quantity was read for this row.");
        }
        var units = item.PacksPerCase * item.UnitsPerPack;
        var checks = l.Warnings.Where(w => IsStockWarning(w, units)).ToList();
        // Hand-off 10: a switched-off row skipped this, so TEST G (1 × 12) qty 2 went on the sheet as 24 units.
        if (l.Status is ReceiptLineStatus.Check or ReceiptLineStatus.Inactive && !l.Input.Confirmed && l.Input.Units is null && checks.Count > 0)
            return new(l.Number, QuestionKind.Confirm,
                $"Check {row}: {name} adds {N(l.ReceivedUnits.Value)} unit{(l.ReceivedUnits == 1 ? "" : "s")}. Is that right?",
                string.Join(" ", checks) + " If it's wrong, type the units that came in.");
        return null;
    }

    /// <summary>
    /// Warnings that put the number of units in doubt. Not "1 pack × 1 unit" by itself: on a store receipt
    /// (Superstore, Costco) most items are bought one at a time, and the chat doesn't ask about those either.
    /// A big cost change only matters for stock when the case size multiplies the quantity.
    /// </summary>
    private static bool IsStockWarning(string w, decimal caseUnits) =>
        w.Contains("line total", StringComparison.Ordinal)
        || (caseUnits > 1 && w.Contains("Check the case size", StringComparison.Ordinal));

    private static string Quote(string s) => s.Trim().Length == 0 ? "" : $"'{s.Trim()}'";
    private static string N(decimal v) => v.ToString("0.##", CultureInfo.InvariantCulture);
}

/// <summary>What's wrong with a receipt row, for its colour on the Building tab (the picture and the rows).</summary>
public enum ReceiptIssue
{
    /// <summary>Red: no eStream item for sure (scan its barcode, or pick it).</summary>
    NotFound,
    /// <summary>Green: Claude couldn't read the price or a number (blurry): check it on the receipt.</summary>
    Unreadable,
    /// <summary>Blue: anything else (units, a check).</summary>
    Other,
}

public static class ReceiptIssues
{
    /// <summary>The issue for a row: its question first, else a price that wasn't read. Null = nothing to show.</summary>
    public static ReceiptIssue? Of(ReceiptLine l, ReceiptQuestion? q) => q?.Kind switch
    {
        QuestionKind.ScanBarcode or QuestionKind.PickItem => ReceiptIssue.NotFound,
        QuestionKind.ReadLine or QuestionKind.Quantity => ReceiptIssue.Unreadable,
        not null => ReceiptIssue.Other,
        null when NoPriceRead(l) => ReceiptIssue.Unreadable,
        _ => null,
    };

    /// <summary>A row with an item but no price read off the receipt (blurry): its cost can't be updated.</summary>
    public static bool NoPriceRead(ReceiptLine l) => !l.Input.Skipped && !l.Input.PriceOnly && l.Status != ReceiptLineStatus.Unreadable
        && l.Item is not null && l.Input.CasePrice is null && l.Input.UnitPrice is null && l.Input.LineTotal is null;
}
