using System.Globalization;
using EstreamAssistant.Core.Logging;
using EstreamAssistant.Core.Receipts;

namespace EstreamAssistant.App.ViewModels;

/// <summary>
/// Before a receipt's stock sheet (inactive-report, 2026-12-19): items switched off (inactive) in eStream can't ring
/// up at the register, and the sheet script leaves them out. The owner says whether to turn them back on first.
/// </summary>
internal static class ReceiptReactivation
{
    /// <summary>
    /// Asks about the inactive items among <paramref name="ready"/> rows. Yes = turn them back on and put them on the
    /// sheet; No = leave those <see cref="Lines"/> off. No inactive items: (false, []) and nothing is asked.
    /// </summary>
    public static (bool Yes, IReadOnlyList<int> Lines) Ask(IReadOnlyList<ReceiptLine> lines, IReadOnlyCollection<int> ready,
        Func<string, string, bool> confirm, AppLog log)
    {
        var inactive = lines.Where(l => ready.Contains(l.Number) && l.Item is { Inactive: true }).ToList();
        if (inactive.Count == 0) return (false, []);
        var items = inactive.Select(l => l.Item!).DistinctBy(i => i.Upc).ToList();
        var n = items.Count;
        var text = $"{(n == 1 ? "This item is" : $"These {n} items are")} switched off (inactive) in eStream, so {(n == 1 ? "it" : "they")} can't ring up at the register:\n\n"
            + string.Join("\n", items.Take(12).Select(i => $"• {i.Description.Trim()}  (UPC {i.Upc.ToString(CultureInfo.InvariantCulture)})"))
            + (n > 12 ? $"\n• and {n - 12} more" : "")
            + $"\n\nTurn {(n == 1 ? "it" : "them")} back on and add the stock?\n\n"
            + $"Yes: the app turns {(n == 1 ? "it" : "them")} back on in eStream first (about 20 seconds each), then makes the sheet. The register has {(n == 1 ? "it" : "them")} about 3 minutes later.\n"
            + $"No: {(n == 1 ? "it is" : "they are")} left off the sheet.";
        var yes = confirm(n == 1 ? "Item switched off in eStream" : $"{n} items switched off in eStream", text);
        log.Info($"Owner answered {(yes ? "YES" : "NO")} to turning inactive receipt items back on: {string.Join(", ", items.Select(i => i.Upc))}.");
        return (yes, inactive.Select(l => l.Number).ToList());
    }
}
