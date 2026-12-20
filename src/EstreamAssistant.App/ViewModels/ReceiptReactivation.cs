using EstreamAssistant.Core.Logging;
using EstreamAssistant.Core.Receipts;

namespace EstreamAssistant.App.ViewModels;

/// <summary>
/// Before a receipt's stock sheet (inactive-report, 2026-12-19): items switched off (inactive) in eStream can't ring
/// up at the register, and the sheet script leaves them out. Owner's answer in hand-off 10: "always turn it back on",
/// so there's no Yes/No any more. The sheet's own confirmation still lists them ("SWITCHED OFF in eStream, turned back
/// on first"), and Cancel there stops everything.
/// </summary>
internal static class ReceiptReactivation
{
    /// <summary>
    /// The inactive items among <paramref name="ready"/> rows: Yes = turn them back on and put them on the sheet.
    /// No inactive items: (false, []).
    /// </summary>
    public static (bool Yes, IReadOnlyList<int> Lines) Plan(IReadOnlyList<ReceiptLine> lines, IReadOnlyCollection<int> ready, AppLog log)
    {
        var inactive = lines.Where(l => ready.Contains(l.Number) && l.Item is { Inactive: true }).ToList();
        if (inactive.Count == 0) return (false, []);
        log.Info($"Receipt items switched off in eStream will be turned back on first (owner's rule: always): {string.Join(", ", inactive.Select(l => l.Item!.Upc).Distinct())}.");
        return (true, inactive.Select(l => l.Number).ToList());
    }
}
