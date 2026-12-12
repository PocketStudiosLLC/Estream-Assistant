using System.Text.Json.Nodes;
using EstreamAssistant.Core.Changes;
using EstreamAssistant.Core.Counts;
using EstreamAssistant.Core.Models;
using EstreamAssistant.Core.Receipts;
using EstreamAssistant.Core.Sharing;
using Xunit;

namespace EstreamAssistant.Tests;

/// <summary>The read-only MCP server Meta Muse uses to check which receipts are in eStream (musemcp.txt).</summary>
public class MuseMcpTests
{
    private static SavedLine Line(int n, string text, long? upc, bool needsOwner = false, bool skipped = false,
        ReceiptLineStatus status = ReceiptLineStatus.Ready, decimal? total = null) =>
        new(new ReceiptLineInput { Line = n, Text = text, Skipped = skipped, LineTotal = total }, upc, upc is null ? null : "ITEM " + upc, status, needsOwner);

    private static readonly DateTime T0 = new(2026, 12, 9, 10, 0, 0);

    // RUN-02: posted as 10772, but eStream dropped the 12-digit barcode item (musemcp.txt).
    private static readonly SavedReceipt Posted = new()
    {
        Id = "r-posted", Store = "Costco", Date = new DateOnly(2026, 10, 27), Saved = T0, Updated = T0,
        Files = [new SavedFile("RUN-02_2026-10-27_Costco-1258_792.03.csv", "text/csv", "x")],
        Lines = [Line(1, "ROMA TOMATOES", 123456789012, total: 500m), Line(2, "LAYS", 60410079591, total: 292.03m)],
        OnSheet = new() { [1] = 10772, [2] = 10772 },
    };

    private static readonly SavedReceipt Waiting = new()
    {
        Id = "r-waiting", Store = "Costco", Date = new DateOnly(2026, 12, 8), Saved = T0, Updated = T0,
        Files = [new SavedFile("RUN-08_2026-12-08_Costco-006537_3319.29.csv", "text/csv", "x")],
        Lines = [Line(1, "A", 111111, total: 1m), Line(2, "B", null, needsOwner: true, status: ReceiptLineStatus.NoMatch)],
    };

    private static readonly SavedReceipt OpenSheet = new()
    {
        Id = "r-open", Store = "Core-Mark", Date = new DateOnly(2026, 11, 23), Saved = T0, Updated = T0,
        Lines = [Line(1, "A", 222222)], OnSheet = new() { [1] = 10774 },
    };

    private static readonly SavedReceipt DoneNoSheet = new()
    {
        Id = "r-done", Store = "Superstore", Date = new DateOnly(2026, 11, 7), Saved = T0, Updated = T0, Finished = T0.AddHours(1),
        Lines = [Line(1, "A", 333333, skipped: true)],
    };

    private static MuseMcpServer Server(string? openId = null, List<string>? lineReads = null) => new(new MuseMcpSources
    {
        Receipts = () => [Posted, Waiting, OpenSheet, DoneNoSheet],
        DeletedReceipts = () => [new DeletedReceipt("r-gone", "Superstore · Oct 27", "Superstore", new DateOnly(2026, 10, 27),
            ["RUN-06_2026-10-27_Superstore-Oct27_182.44.csv"], T0, T0.AddDays(1), 5, [])],
        AppSheets = () =>
        [
            new StockSheetRecord { SheetId = 10772, Created = T0, Rows = 2, Posted = true, PostedTime = T0.AddHours(2),
                CountsCsv = "UPC,Count\r\n60410079591,5\r\n123456789012,3\r\n" },
            new StockSheetRecord { SheetId = 10774, Created = T0, Rows = 1, CountsCsv = "UPC,Count\r\n222222,1\r\n" },
        ],
        RemovedSheets = () => [],
        EStreamSheets = _ => Task.FromResult<IReadOnlyList<StockSheetInfo>>(
            [new() { Id = 10772, Closed = true, Lines = 1 }, new() { Id = 10774, Closed = false, Lines = 1 }, new() { Id = 10749, Lines = 0 }]),
        EStreamSheetsById = (ids, _) => Task.FromResult<IReadOnlyList<StockSheetInfo>>(
            new StockSheetInfo[] { new() { Id = 10772, Closed = true, Lines = 1 }, new() { Id = 10774, Closed = false, Lines = 1 } }
                .Where(s => ids.Contains(s.Id)).ToList()),
        EStreamSheetLines = (id, _) =>
        {
            lineReads?.Add(id.ToString());
            return Task.FromResult<IReadOnlyList<StockSheetLine>>(id switch
            {
                10772 => [new() { Upc = 60410079591, Counted = 5, SheetClosed = true }], // the 12-digit item was dropped
                10774 => [new() { Upc = 222222, Counted = 1 }],
                _ => [],
            });
        },
        NameOf = u => u == 123456789012 ? "ROMA TOMATOES" : null,
        History = () =>
        [
            new HistoryRun("save1", null, T0.AddHours(3), false, [new EngineResult("60410079591", "LAYS", "Case cost 10 -> 9", "Saved", "")]),
            new HistoryRun("dry1", null, T0.AddHours(4), true, [new EngineResult("60410079591", "LAYS", "Case cost 9 -> 8", "DryRun", "")]),
        ],
        PendingChanges = () => [],
        Status = () => new MuseAppStatus("2.2.5", "connected", "connected", "off", false, null,
            openId is null ? null : new MuseOpenReceipt(openId, "x", 1, 1), 0),
    });

    private static async Task<JsonObject> Call(MuseMcpServer s, string tool, JsonObject? args = null)
    {
        var res = await s.HandleAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 7, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = args ?? new JsonObject() },
        });
        var result = res!["result"]!.AsObject();
        Assert.False(result["isError"]!.GetValue<bool>(), result["content"]?[0]?["text"]?.GetValue<string>());
        return result["structuredContent"]!.AsObject();
    }

    [Fact]
    public async Task Speaks_mcp_and_every_tool_is_read_only()
    {
        var s = Server();
        var init = await s.HandleAsync(JsonNode.Parse("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"muse","version":"1"}}}"""));
        Assert.Equal("2025-06-18", init!["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.NotNull(init["result"]!["capabilities"]!["tools"]);
        Assert.Null(await s.HandleAsync(JsonNode.Parse("""{"jsonrpc":"2.0","method":"notifications/initialized"}""")));

        var tools = (await s.HandleAsync(JsonNode.Parse("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""")))!["result"]!["tools"]!.AsArray();
        Assert.Equal(["status", "list_receipts", "find_receipt", "get_receipt_status", "list_stock_sheets", "get_sheet", "list_pending_receipts", "get_history"],
            tools.Select(t => t!["name"]!.GetValue<string>()));
        Assert.All(tools, t => Assert.True(t!["annotations"]!["readOnlyHint"]!.GetValue<bool>()));

        var unknown = await s.HandleAsync(JsonNode.Parse("""{"jsonrpc":"2.0","id":3,"method":"tools/delete_everything"}"""));
        Assert.Equal(-32601, unknown!["error"]!["code"]!.GetValue<int>());
        var badTool = await s.HandleAsync(JsonNode.Parse("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"post_sheet"}}"""));
        Assert.Equal(-32602, badTool!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Lists_every_receipt_with_its_state()
    {
        var r = await Call(Server(openId: "r-waiting"), "list_receipts");
        var states = r["receipts"]!.AsArray().ToDictionary(x => x!["receipt_id"]!.GetValue<string>(), x => x!["state"]!.GetValue<string>());
        Assert.Equal("POSTED", states["r-posted"]); // the list doesn't read each sheet's rows
        Assert.Equal("IN_PROGRESS", states["r-waiting"]);
        Assert.Equal("SHEET_MADE_NOT_POSTED", states["r-open"]);
        Assert.Equal("DONE", states["r-done"]);
        Assert.Equal("DELETED", states["r-gone"]);

        var waiting = r["receipts"]!.AsArray().Single(x => x!["receipt_id"]!.GetValue<string>() == "r-waiting")!;
        Assert.Equal(1, waiting["rows_ready"]!.GetValue<int>());
        Assert.Equal(1, waiting["rows_to_do"]!.GetValue<int>());
        Assert.Equal("006537", waiting["run"]!["doc_number"]!.GetValue<string>());
        Assert.Equal("RUN-08", waiting["run"]!["run"]!.GetValue<string>());

        var saved = await Call(Server(), "list_receipts");
        Assert.Equal("SAVED_FOR_LATER", saved["receipts"]!.AsArray().Single(x => x!["receipt_id"]!.GetValue<string>() == "r-waiting")!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_posted_sheet_missing_an_item_reads_as_part_posted_and_names_it()
    {
        var reads = new List<string>();
        var s = Server(lineReads: reads);
        var r = await Call(s, "get_receipt_status", new JsonObject { ["receipt_id"] = "r-posted" });
        Assert.Equal("PART_POSTED", r["state"]!.GetValue<string>());
        var sheet = r["stock_sheets"]![0]!;
        Assert.Equal(10772, sheet["sheet_number"]!.GetValue<int>());
        Assert.True(sheet["posted"]!.GetValue<bool>());
        var missing = Assert.Single(sheet["items_missing_from_sheet"]!.AsArray())!;
        Assert.Equal("123456789012", missing["upc"]!.GetValue<string>());
        Assert.Equal(12, missing["upc_digits"]!.GetValue<int>());
        Assert.Equal("ROMA TOMATOES", missing["item"]!.GetValue<string>());
        Assert.Equal(3m, missing["count_sent"]!.GetValue<decimal>());
        // The SAVE (not the dry run) that changed one of its items.
        var save = Assert.Single(r["saves_since_for_its_items"]!.AsArray())!;
        Assert.True(save["saved_in_estream"]!.GetValue<bool>());

        // A posted sheet's rows never change: read once.
        await Call(s, "get_sheet", new JsonObject { ["sheet_number"] = 10772 });
        Assert.Single(reads);

        var sheetView = await Call(s, "get_sheet", new JsonObject { ["sheet_number"] = 10772 });
        Assert.Single(sheetView["rows"]!.AsArray());
        Assert.Equal("r-posted", sheetView["receipts"]![0]!["receipt_id"]!.GetValue<string>());
        Assert.Single(sheetView["items_missing_from_sheet"]!.AsArray());
    }

    [Fact]
    public async Task Finds_a_receipt_by_its_feed_name_or_says_not_started()
    {
        var s = Server();
        var hit = await Call(s, "find_receipt", new JsonObject { ["file_name"] = "RUN-08_2026-12-08_Costco-006537_3319.29.csv" });
        Assert.True(hit["found"]!.GetValue<bool>());
        Assert.Equal("r-waiting", hit["matches"]![0]!["receipt_id"]!.GetValue<string>());

        var byDoc = await Call(s, "find_receipt", new JsonObject { ["vendor"] = "Costco", ["doc_number"] = "1258", ["total"] = 792.03 });
        Assert.Equal("r-posted", byDoc["matches"]![0]!["receipt_id"]!.GetValue<string>());

        var deleted = await Call(s, "find_receipt", new JsonObject { ["file_name"] = "RUN-06_2026-10-27_Superstore-Oct27_182.44.csv" });
        Assert.Equal("DELETED", deleted["matches"]![0]!["state"]!.GetValue<string>());

        var costco = await Call(s, "find_receipt", new JsonObject { ["vendor"] = "costco" });
        Assert.Equal(2, costco["matches"]!.AsArray().Count);

        var none = await Call(s, "find_receipt", new JsonObject { ["vendor"] = "Sleeman", ["doc_number"] = "3234004", ["date"] = "2026-12-09" });
        Assert.False(none["found"]!.GetValue<bool>());
        Assert.Equal("NOT_STARTED", none["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task History_marks_dry_runs_as_practice()
    {
        var h = await Call(Server(), "get_history");
        var runs = h["runs"]!.AsArray();
        Assert.Equal(2, runs.Count);
        var dry = runs.Single(x => x!["is_dry_run"]!.GetValue<bool>())!;
        Assert.False(dry["rows"]![0]!["saved_in_estream"]!.GetValue<bool>());
        Assert.Contains("practice", dry["kind"]!.GetValue<string>());
        Assert.Single((await Call(Server(), "get_history", new JsonObject { ["include_dry_runs"] = false }))["runs"]!.AsArray());
    }

    [Fact]
    public async Task A_deleted_receipt_is_recorded_so_it_reads_as_deleted_not_never_seen()
    {
        using var dir = new TempDir();
        var lookup = new Core.Data.ItemLookupService(new Core.Data.MockItemRepository(Core.Data.MockItemRepository.SampleItems()) { Delay = TimeSpan.Zero },
            new Core.Data.NameCache(Path.Combine(dir.Path, "n.json")));
        var session = new ReceiptSession(lookup, () => []);
        await session.SetLinesAsync("Superstore", [new ReceiptLineInput { Line = 1, Text = "LAYS", Code = "060410079591", Qty = 1 }]);
        var store = new SavedReceipts(Path.Combine(dir.Path, "saved"));
        var saved = store.SaveForLater(session.Source, session.Lines, session.LinesOnStockSheets, [], _ => null, T0, "Superstore", new DateOnly(2026, 10, 27));
        store.Discard(saved.Id, now: T0.AddDays(1));

        var again = new SavedReceipts(Path.Combine(dir.Path, "saved")); // after a restart
        Assert.Empty(again.All);
        var d = Assert.Single(again.Deleted);
        Assert.Equal(saved.Id, d.Id);
        Assert.Equal(T0.AddDays(1), d.Deleted);
        Assert.Equal(1, d.Rows);
    }

    [Fact]
    public void Times_carry_the_pc_offset() =>
        Assert.Matches(@"^2026-12-09T10:00:00[+-]\d\d:\d\d$", MuseMcpServer.Ts(T0));
}
