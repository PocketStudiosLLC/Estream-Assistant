using EstreamAssistant.Core.Changes;
using EstreamAssistant.Core.Counts;
using EstreamAssistant.Core.Data;
using EstreamAssistant.Core.Receipts;

namespace EstreamAssistant.Tests;

/// <summary>inactive-report.txt (2026-12-19): receipt items switched off in eStream are turned back on with the owner's yes.</summary>
public sealed class InactiveReceiptTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private const long OldDutch = 6563300102; // inactive in the mock data, on hand 0

    private (ReceiptSession Session, StockCounts Counts, MockItemRepository Repo, List<IReadOnlyList<string>> Notes) Make()
    {
        var repo = new MockItemRepository { Delay = TimeSpan.Zero };
        var lookup = new ItemLookupService(repo, new NameCache(Path.Combine(_dir.Path, "n.json")));
        var notes = new List<IReadOnlyList<string>>();
        var counts = new StockCounts(lookup, new MockStockSheetExecutor(repo) { Delay = TimeSpan.Zero }, () => [], _dir.Path)
        {
            ConfirmCreate = (_, _, n) => { notes.Add(n); return Task.FromResult(true); },
        };
        return (new ReceiptSession(lookup, () => []), counts, repo, notes);
    }

    private static ReceiptLineInput L(int n, string text, string code, decimal qty, decimal casePrice) =>
        new() { Line = n, Text = text, Code = code, Qty = qty, CasePrice = casePrice };

    [Fact]
    public async Task Without_the_owners_yes_an_inactive_item_is_left_off()
    {
        var (s, counts, repo, _) = Make();
        await s.SetLinesAsync("x", [L(1, "LAYS", "060410079591", 1, 55.20m), L(2, "OLD DUTCH", "6563300102", 1, 48m)]);
        var (run, rc) = await s.MakeStockSheetAsync(counts, []);
        Assert.True(run.Ok, run.Message);
        Assert.DoesNotContain(rc.Rows, r => r.Upc == OldDutch);
        Assert.Contains(rc.Problems, p => p.StartsWith("Line 2") && p.Contains("switched off"));
        Assert.False(s.LinesOnStockSheets.ContainsKey(2));
        Assert.True((await repo.GetByBarcodeAsync(OldDutch))!.Inactive);
    }

    [Fact]
    public async Task With_the_owners_yes_it_is_turned_back_on_and_goes_on_the_sheet()
    {
        var (s, counts, repo, notes) = Make();
        await s.SetLinesAsync("x", [L(1, "LAYS", "060410079591", 1, 55.20m), L(2, "OLD DUTCH", "6563300102", 1, 48m)]);
        Assert.Equal(ReceiptLineStatus.Inactive, s.Lines.Single(l => l.Number == 2).Status);
        Assert.Null(ReceiptQuestions.For(s.Lines.Single(l => l.Number == 2)));   // nothing to ask: units are known

        var (run, rc) = await s.MakeStockSheetAsync(counts, [], reactivate: true);
        Assert.True(run.Ok, run.Message);
        Assert.Equal([OldDutch], rc.Reactivate);
        Assert.Equal([OldDutch], run.Reactivated);
        Assert.Empty(run.NotReactivated);
        Assert.Contains(rc.Rows, r => r.Upc == OldDutch && r.Note!.Contains("turned back on"));
        Assert.Contains(notes.Single(), n => n.StartsWith("SWITCHED OFF") && n.Contains("OLD DUTCH"));
        Assert.Equal(run.SheetId, s.LinesOnStockSheets[2]);
        Assert.False((await repo.GetByBarcodeAsync(OldDutch))!.Inactive);
        // Matched again: the row no longer says it's switched off.
        Assert.NotEqual(ReceiptLineStatus.Inactive, s.Lines.Single(l => l.Number == 2).Status);
    }

    [Fact]
    public async Task An_item_that_isnt_turned_back_on_stays_off_the_sheet_and_its_line_stays_free()
    {
        var (s, _, repo, _) = Make();
        var lookup = new ItemLookupService(repo, new NameCache(Path.Combine(_dir.Path, "n2.json")));
        var counts = new StockCounts(lookup, new RefusingReactivate(), () => [], _dir.Path) { ConfirmCreate = (_, _, _) => Task.FromResult(true) };
        await s.SetLinesAsync("x", [L(1, "LAYS", "060410079591", 1, 55.20m), L(2, "OLD DUTCH", "6563300102", 1, 48m)]);
        var (run, _) = await s.MakeStockSheetAsync(counts, [], reactivate: true);
        Assert.True(run.Ok, run.Message);
        Assert.Equal([OldDutch], run.NotReactivated);
        Assert.True(s.LinesOnStockSheets.ContainsKey(1));
        Assert.False(s.LinesOnStockSheets.ContainsKey(2));
        Assert.Equal(1, counts.Sheets.Single().Rows);
        var h = SheetHeadline.ForMake(run, 2, u => u == OldDutch ? "OLD DUTCH" : "", fromReceipt: true)!;
        Assert.Equal(ResultLevel.Warn, h.Level);
        Assert.Contains("NOT turned back on", h.Text);
        Assert.Contains("OLD DUTCH", h.Text);
        Assert.Contains("1 item)", h.Text);
    }

    [Fact]
    public void Reactivated_items_are_read_from_the_script_output()
    {
        // Lines as New-EsStockSheet -Reactivate printed them on the store PC (inactive-report 5d), plus a failure and a skip.
        const string output = """
            12:41:40 REACTIVATE: 2999990000061 ZZ TEST ITEM G - DO NOT SELL
            12:42:02 Reactivate: RESULT Activated 2999990000061 ZZ TEST ITEM G - DO NOT SELL - register copy (Products.Inactive) 1 - eStream Server copies it in a few minutes (22.6 s)
            12:42:20 Reactivate: RESULT Failed 68700120008 DAIRYLAND SKIM MILK - row check failed
            12:42:21 Reactivate: RESULT Skipped 0771163002506 SOMETHING - already active (0.2 s)
            12:42:22 Reactivate: RESULT Skipped 9999999999  - not in Inventory (0.1 s)
            12:42:33 Created stock sheet 10796
            """;
        var back = PowerShellStockSheetExecutor.Reactivated(output, [2999990000061, 68700120008, 771163002506, 9999999999]);
        Assert.Equal([2999990000061L, 771163002506L], back);
    }

    [Fact]
    public void The_receipt_headline_says_to_post_on_the_building_tab()
    {
        var h = SheetHeadline.ForMake(new SheetRun(true, "ok", "", 10796) { Reactivated = [OldDutch] }, 2, _ => "OLD DUTCH", fromReceipt: true)!;
        Assert.Equal(ResultLevel.Good, h.Level);
        Assert.Contains("Building tab", h.Text);
        Assert.Contains("Turned back on in eStream: OLD DUTCH", h.Text);
        Assert.Contains("Stock counts tab", SheetHeadline.ForMake(new SheetRun(true, "ok", "", 10797), 1)!.Text);
    }

    /// <summary>An engine whose reactivation fails for every item: they're left off the sheet.</summary>
    private sealed class RefusingReactivate : IStockSheetExecutor
    {
        public bool IsMock => true;
        public Task<SheetRun> CheckAsync(string countsCsv, CancellationToken ct) => Task.FromResult(new SheetRun(true, "ok", ""));
        public Task<SheetRun> CreateSheetAsync(string countsCsv, string comment, CancellationToken ct) => Task.FromResult(new SheetRun(true, "Made.", "", 90100));
        public Task<SheetRun> CreateSheetAsync(string countsCsv, string comment, IReadOnlyCollection<long> reactivate, CancellationToken ct) =>
            Task.FromResult(new SheetRun(true, "Made.", "", 90100) { NotReactivated = reactivate.ToList() });
        public Task<SheetRun> PostDryRunAsync(int sheetId, CancellationToken ct) => Task.FromResult(new SheetRun(true, "ok", ""));
        public Task<SheetRun> PostAsync(int sheetId, CancellationToken ct) => Task.FromResult(new SheetRun(true, "ok", ""));
    }
}
