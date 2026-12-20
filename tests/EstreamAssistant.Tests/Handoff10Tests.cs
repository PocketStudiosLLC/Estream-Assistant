using EstreamAssistant.Core.Changes;
using EstreamAssistant.Core.Counts;
using EstreamAssistant.Core.Data;
using EstreamAssistant.Core.Models;
using EstreamAssistant.Core.Receipts;

namespace EstreamAssistant.Tests;

/// <summary>handoff10-report.txt (2026-12-19): the findings fixed in 2.2.8.</summary>
public sealed class Handoff10Tests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private const long OldDutch = 6563300102; // inactive in the mock data: 16 × 1, case cost $48.00

    [Fact]
    public async Task A_switched_off_row_whose_units_are_in_doubt_is_asked_about_too()
    {
        // Finding 1: TEST G (1 × 12) qty 2 @ $1.00 went on the sheet as 24 units with no question.
        var repo = new MockItemRepository { Delay = TimeSpan.Zero };
        var s = new ReceiptSession(new ItemLookupService(repo, new NameCache(Path.Combine(_dir.Path, "n.json"))), () => []);
        await s.SetLinesAsync("x", [new ReceiptLineInput { Line = 1, Text = "OLD DUTCH", Code = "6563300102", Qty = 2, CasePrice = 3.00m }]);
        var line = s.Lines.Single();
        Assert.Equal(ReceiptLineStatus.Inactive, line.Status);
        Assert.Equal(32m, line.ReceivedUnits);
        var q = ReceiptQuestions.For(line);
        Assert.NotNull(q);
        Assert.Equal(QuestionKind.Confirm, q!.Kind);
        Assert.Equal(32m, ReceiptQuestions.WithCard(q, line).Suggested);
    }

    [Fact]
    public async Task Sheets_posted_or_deleted_in_eStream_itself_lose_Post()
    {
        // Finding 3: Post showed on receipt cards whose sheets were already posted in eStream (10786-10795).
        var repo = new MockItemRepository { Delay = TimeSpan.Zero };
        var lookup = new ItemLookupService(repo, new NameCache(Path.Combine(_dir.Path, "n.json")));
        var counts = new StockCounts(lookup, new RealLikeExecutor([9001, 9002, 9555]), () => [], _dir.Path)
        {
            ConfirmCreate = (_, _, _) => Task.FromResult(true),
        };
        foreach (var n in new[] { 1m, 2m, 3m })
            Assert.True((await counts.CreateSheetAsync([new CountRow(60410079591, "LAYS", n, 0, 0)], $"t{n}")).Ok);

        await counts.CheckSheetsStillInEStreamAsync();

        var posted = counts.Sheets.Single(x => x.SheetId == 9001);   // closed in the mock data
        Assert.True(posted.Posted);
        Assert.True(posted.PostedInEStream);
        Assert.Contains("already posted", counts.PostBlockedReason(9001));
        Assert.False(counts.Sheets.Single(x => x.SheetId == 9002).Posted);   // still open
        Assert.Null(counts.PostBlockedReason(9002));
        Assert.True(counts.Sheets.Single(x => x.SheetId == 9555).Gone);      // not in eStream any more
    }

    [Fact]
    public async Task Turning_an_item_back_on_updates_the_cache_at_once()
    {
        // Finding 6: item-names-sql.json still said Inactive for hours after skim milk was turned back on.
        var repo = new MockItemRepository { Delay = TimeSpan.Zero };
        var cache = new NameCache(Path.Combine(_dir.Path, "n.json"));
        await cache.RefreshAsync(repo);
        Assert.True(cache.Get(OldDutch)!.Inactive);
        var counts = new StockCounts(new ItemLookupService(repo, cache), new MockStockSheetExecutor(repo) { Delay = TimeSpan.Zero }, () => [], _dir.Path);

        var run = await counts.ReactivateAsync(OldDutch, "OLD DUTCH");

        Assert.True(run.Ok, run.Message);
        Assert.Equal([OldDutch], run.Reactivated);
        Assert.False((await repo.GetByBarcodeAsync(OldDutch))!.Inactive);
        Assert.False(cache.Get(OldDutch)!.Inactive);
        // Saved too: a restart reads the same.
        var again = new NameCache(Path.Combine(_dir.Path, "n.json"));
        Assert.True(await again.LoadAsync(repo.SourceName));
        Assert.False(again.Get(OldDutch)!.Inactive);
    }

    [Theory]
    [InlineData("16:45:30 RESULT Activated 79055835141 ARROW T50 STAPLES - row check: look-alike digits (14.5 s)", 0, true)]
    [InlineData("RESULT Skipped 79055835141 ARROW T50 STAPLES - already active (0.6 s)", 0, true)]
    [InlineData("RESULT Failed 79055835141 ARROW T50 STAPLES - search landed on '790SS83S141 ...' (9 s)", 1, false)]
    [InlineData("PROBLEM: a window is over eStream's item list (WindowsTerminal at 400,300) - nothing pressed.", 1, false)]
    public void Set_EsItemActive_output_is_read(string output, int exit, bool on)
    {
        var run = PowerShellStockSheetExecutor.ToReactivateRun(new ScriptRun(exit, false, "Searching...\n" + output, null, [], null), 79055835141);
        Assert.Equal(on, run.Ok);
        Assert.Equal(on, run.Reactivated.Contains(79055835141));
        if (!on) Assert.StartsWith("Not turned back on", run.Message);
    }

    [Fact]
    public void One_eStream_problem_on_many_rows_is_said_once()
    {
        // issues.txt 2026-12-19 07:02-09:21: 19 rows, each "PROBLEM: the Stock Sheet screen is open in eStream...".
        const string open = "PROBLEM: the Stock Sheet screen is open in eStream. Close it, then press SAVE again.";
        ChangeRow R(long upc, string name, RowStatus st, string msg) => new() { Upc = upc, Description = name, Request = new() { Upc = "x" }, Status = st, Message = msg };
        var rows = new List<ChangeRow> { R(1, "XMAS NAPKIN", RowStatus.Skipped, "isn't a valid barcode") };
        for (int i = 0; i < 19; i++) rows.Add(R(100 + i, $"ITEM {i}", RowStatus.Failed, open));

        Assert.Equal(open, SaveHeadline.SharedProblem(rows));
        var text = SaveHeadline.CheckFailed(rows).Text;
        Assert.Equal(1, text.Split("Stock Sheet screen is open").Length - 1);
        Assert.Contains("19 rows: ITEM 0, ITEM 1, ITEM 2, ITEM 3, …", text);
        Assert.Contains("XMAS NAPKIN: not saved", text);
        Assert.Null(SaveHeadline.SharedProblem(rows.Take(3).ToList()));   // only 2 rows share it
    }

    /// <summary>A non-mock engine (so the app checks eStream's sheets) that hands out these sheet numbers.</summary>
    private sealed class RealLikeExecutor(IEnumerable<int> ids) : IStockSheetExecutor
    {
        private readonly Queue<int> _ids = new(ids);
        public bool IsMock => false;
        public Task<SheetRun> CheckAsync(string countsCsv, CancellationToken ct) => Task.FromResult(new SheetRun(true, "ok", ""));
        public Task<SheetRun> CreateSheetAsync(string countsCsv, string comment, CancellationToken ct) =>
            Task.FromResult(new SheetRun(true, "Made.", "", _ids.Dequeue()));
        public Task<SheetRun> PostDryRunAsync(int sheetId, CancellationToken ct) => Task.FromResult(new SheetRun(true, "ok", ""));
        public Task<SheetRun> PostAsync(int sheetId, CancellationToken ct) => Task.FromResult(new SheetRun(true, "ok", ""));
    }
}
