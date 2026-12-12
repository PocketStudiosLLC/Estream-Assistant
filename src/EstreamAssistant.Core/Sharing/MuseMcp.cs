using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using EstreamAssistant.Core.Changes;
using EstreamAssistant.Core.Counts;
using EstreamAssistant.Core.Logging;
using EstreamAssistant.Core.Models;
using EstreamAssistant.Core.Receipts;

namespace EstreamAssistant.Core.Sharing;

/// <summary>The app's own state for Muse's "status" tool (set by the app, read on the UI thread's behalf).</summary>
public sealed record MuseAppStatus(
    string Version, string EStream, string EStreamSql, string Claude, bool Busy, string? BusyWith,
    MuseOpenReceipt? OpenReceipt, int PendingChanges);

/// <summary>The receipt open on the Building tab right now, with the app's own counts.</summary>
public sealed record MuseOpenReceipt(string Id, string Title, int Ready, int ToDo);

/// <summary>
/// Everything the Muse MCP may read, as read-only snapshots. Deliberately no executors, no PendingChanges, no
/// StockCounts: the server can't post, save, make or delete anything because it is never handed anything that can
/// (musemcp.txt: "HARD REQUIREMENT: READ-ONLY").
/// </summary>
public sealed class MuseMcpSources
{
    public required Func<IReadOnlyList<SavedReceipt>> Receipts { get; init; }
    public required Func<IReadOnlyList<DeletedReceipt>> DeletedReceipts { get; init; }
    /// <summary>Sheets the app made (its registry), and the ones taken off its list with Delete….</summary>
    public required Func<IReadOnlyList<StockSheetRecord>> AppSheets { get; init; }
    public required Func<IReadOnlyList<StockSheetRecord>> RemovedSheets { get; init; }
    /// <summary>eStream's newest stock sheet headers (open and closed), with line counts. Slow: tens of seconds.</summary>
    public required Func<CancellationToken, Task<IReadOnlyList<StockSheetInfo>>> EStreamSheets { get; init; }
    /// <summary>Just these sheets' headers from eStream (quick).</summary>
    public required Func<IReadOnlyCollection<int>, CancellationToken, Task<IReadOnlyList<StockSheetInfo>>> EStreamSheetsById { get; init; }
    public required Func<int, CancellationToken, Task<IReadOnlyList<StockSheetLine>>> EStreamSheetLines { get; init; }
    /// <summary>Item name from the app's name cache (null when not known).</summary>
    public required Func<long, string?> NameOf { get; init; }
    public required Func<IReadOnlyList<HistoryRun>> History { get; init; }
    /// <summary>The Pending changes list as it is now (waiting for SAVE).</summary>
    public required Func<IReadOnlyList<ChangeRow>> PendingChanges { get; init; }
    public required Func<MuseAppStatus> Status { get; init; }
    /// <summary>Optional: the exact ready / to-do counts of a saved receipt (matched again against eStream).</summary>
    public Func<SavedReceipt, CancellationToken, Task<(int Ready, int ToDo)>>? ExactCounts { get; init; }
    public Func<DateTime> Now { get; init; } = () => DateTime.Now;
}

/// <summary>
/// A small MCP server (JSON-RPC 2.0, tools only) that lets Meta Muse check which receipts are in eStream: saved for
/// later, on a stock sheet, posted, part-posted, done or deleted, with each sheet's rows (musemcp.txt). Every tool only
/// reads. The HTTP side (token, address) is the app's; this class just answers one message at a time.
/// </summary>
public sealed class MuseMcpServer(MuseMcpSources src, AppLog? log = null)
{
    public const string ServerName = "estream-assistant";
    /// <summary>Protocol versions this server speaks, newest first.</summary>
    public static readonly string[] Versions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    /// <summary>Plain text for Muse to read (no \u0027 for apostrophes). Answers are JSON, never put in a web page.</summary>
    public static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions Pretty = new(Plain) { WriteIndented = true };

    // eStream's closed (posted) sheets never change: their rows are kept once read.
    private readonly Dictionary<int, IReadOnlyList<StockSheetLine>> _closedLines = [];
    private readonly object _gate = new();
    private (IReadOnlyList<StockSheetInfo> List, DateTime At)? _sheetList;

    /// <summary>
    /// Handles one JSON-RPC message. Returns the response, or null for a notification (nothing to send back).
    /// </summary>
    public async Task<JsonObject?> HandleAsync(JsonNode? message, CancellationToken ct = default)
    {
        if (message is not JsonObject msg || msg["jsonrpc"]?.GetValue<string>() != "2.0" || msg["method"] is not JsonValue mv
            || !mv.TryGetValue<string>(out var method))
            return Error(null, -32600, "Invalid request: expected a JSON-RPC 2.0 message with a method.");
        var id = msg["id"]?.DeepClone();
        bool isNotification = !msg.ContainsKey("id");
        var p = msg["params"] as JsonObject;
        try
        {
            JsonNode? result = method switch
            {
                "initialize" => Initialize(p),
                "ping" => new JsonObject(),
                "tools/list" => new JsonObject { ["tools"] = ToolList() },
                "tools/call" => await CallAsync(p, ct).ConfigureAwait(false),
                "resources/list" => new JsonObject { ["resources"] = new JsonArray() },
                "prompts/list" => new JsonObject { ["prompts"] = new JsonArray() },
                _ when method.StartsWith("notifications/", StringComparison.Ordinal) => null,
                _ => throw new McpError(-32601, $"Method not found: {method}"),
            };
            if (isNotification) return null;
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result ?? new JsonObject() };
        }
        catch (McpError e)
        {
            return isNotification ? null : Error(id, e.Code, e.Message);
        }
    }

    private sealed class McpError(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    private static JsonObject Initialize(JsonObject? p)
    {
        var asked = p?["protocolVersion"]?.GetValue<string>();
        var version = asked is not null && Versions.Contains(asked) ? asked : Versions[0];
        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["title"] = "eStream Assistant (read-only)", ["version"] = "1.0" },
            ["instructions"] =
                "Read-only view of the eStream Assistant on the store's back-office PC: receipts (saved for later, open, done, " +
                "deleted), the stock sheets made from them (open or posted in eStream, with their rows), SAVE history and the " +
                "Pending changes list. Nothing here can change eStream or the app. Times are the PC's local time (Pacific) with " +
                "their offset; amounts are CAD. When something can't be determined the answer says so: never assume.",
        };
    }

    // ---------- tools ----------

    private static JsonArray ToolList()
    {
        static JsonObject Tool(string name, string title, string description, JsonObject? properties = null, params string[] required)
        {
            var schema = new JsonObject { ["type"] = "object", ["properties"] = properties ?? new JsonObject() };
            if (required.Length > 0) schema["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray());
            return new JsonObject
            {
                ["name"] = name,
                ["title"] = title,
                ["description"] = description,
                ["inputSchema"] = schema,
                ["annotations"] = new JsonObject { ["readOnlyHint"] = true, ["destructiveHint"] = false, ["idempotentHint"] = true, ["openWorldHint"] = false },
            };
        }
        static JsonObject Str(string d) => new() { ["type"] = "string", ["description"] = d };
        static JsonObject Num(string d) => new() { ["type"] = "number", ["description"] = d };
        static JsonObject Bool(string d) => new() { ["type"] = "boolean", ["description"] = d };

        return
        [
            Tool("status", "App status",
                "The Assistant's version, the PC's time, whether eStream / eStream SQL / Claude are connected, whether a run is " +
                "in progress right now (the app is typing into eStream: don't start anything), and the receipt open on the " +
                "Building tab."),
            Tool("list_receipts", "All receipts",
                "Every receipt the Assistant knows: on the Building tab (IN_PROGRESS = open now, SAVED_FOR_LATER), done, and " +
                "deleted. Each has its identifiers (store, date, file names, the RUN feed name parsed into run/doc number/total), " +
                "state, rows ready / to do, linked stock sheet numbers and last activity. States: IN_PROGRESS, SAVED_FOR_LATER, " +
                "SHEET_MADE_NOT_POSTED, POSTED, PART_POSTED, DONE, DELETED. A receipt that isn't listed was never opened in the " +
                "Assistant (NOT_STARTED); use find_receipt to check one. PART_POSTED here only looks at rows not on a posted " +
                "sheet; get_receipt_status also checks each posted sheet's rows in eStream for dropped items.",
                new JsonObject { ["include_done"] = Bool("Include receipts closed with Done (default true)."),
                                 ["include_deleted"] = Bool("Include deleted receipts (default true).") }),
            Tool("find_receipt", "Find one receipt",
                "Looks a receipt up by any of: vendor, date (YYYY-MM-DD), document/invoice number, total, or Muse's feed file " +
                "name (RUN-NN_YYYY-MM-DD_Vendor-DocNum_Total.csv). Returns the matches with why they matched, or NOT_STARTED " +
                "when the Assistant has no such receipt.",
                new JsonObject { ["file_name"] = Str("Muse's feed file name, e.g. RUN-08_2026-12-08_Costco-006537_3319.29.csv"),
                                 ["vendor"] = Str("e.g. Costco"), ["date"] = Str("Receipt date, YYYY-MM-DD"),
                                 ["doc_number"] = Str("Invoice / document number"), ["total"] = Num("Receipt total in CAD") }),
            Tool("get_receipt_status", "One receipt in full",
                "One receipt: state, each linked stock sheet (open / posted in eStream, posting time, rows on it, and the items " +
                "the app sent that are NOT on the sheet in eStream), its rows (what was read, the item, on which sheet, left " +
                "out), Pending changes from it still waiting for SAVE, and SAVEs since it was saved that changed its items.",
                new JsonObject { ["receipt_id"] = Str("The id from list_receipts or find_receipt."),
                                 ["include_rows"] = Bool("Include the receipt's rows (default true).") }, "receipt_id"),
            Tool("list_stock_sheets", "Stock sheets",
                "eStream's newest stock sheets (open and posted/closed), each with its number, date, comment (the app writes " +
                "\"Receipt <name>\"), row count, whether the app made it, and the receipt it came from. Slow (up to ~30 s).",
                new JsonObject { ["only_app_sheets"] = Bool("Only sheets the Assistant made (quick; default false)."),
                                 ["limit"] = Num("Most sheets to return (default 100, max 300).") }),
            Tool("get_sheet", "One stock sheet",
                "One stock sheet: posted or open in eStream, its full row list (UPC, item, system count, counted, adjustment), " +
                "what the app sent for it, and the difference (items the app sent that eStream doesn't have on the sheet).",
                new JsonObject { ["sheet_number"] = Num("The eStream stock sheet number, e.g. 10772.") }, "sheet_number"),
            Tool("list_pending_receipts", "Building tab receipts",
                "Receipts on the Building tab (saved for later), with rows ready, rows to do and what they're waiting on."),
            Tool("get_history", "SAVE history",
                "The History tab: SAVEs into eStream and dry runs (practice: is_dry_run = true, nothing was saved), newest first.",
                new JsonObject { ["from"] = Str("From date, YYYY-MM-DD (optional)."), ["to"] = Str("To date, YYYY-MM-DD (optional)."),
                                 ["text"] = Str("Only runs mentioning this UPC, item or word (optional)."),
                                 ["include_dry_runs"] = Bool("Include dry runs (default true)."),
                                 ["limit"] = Num("Most runs to return (default 30, max 300).") }),
        ];
    }

    private async Task<JsonObject> CallAsync(JsonObject? p, CancellationToken ct)
    {
        var name = p?["name"]?.GetValue<string>() ?? throw new McpError(-32602, "tools/call needs a tool name.");
        var args = p?["arguments"] as JsonObject ?? new JsonObject();
        log?.Info($"Muse MCP: {name} {args.ToJsonString()}");
        try
        {
            JsonObject result = name switch
            {
                "status" => Status(),
                "list_receipts" => await ListReceiptsAsync(Bool(args, "include_done") ?? true, Bool(args, "include_deleted") ?? true, ct).ConfigureAwait(false),
                "find_receipt" => await FindReceiptAsync(args, ct).ConfigureAwait(false),
                "get_receipt_status" => await ReceiptStatusAsync(Text(args, "receipt_id") ?? throw new ArgumentException("receipt_id is needed."),
                    Bool(args, "include_rows") ?? true, ct).ConfigureAwait(false),
                "list_stock_sheets" => await ListSheetsAsync(Bool(args, "only_app_sheets") ?? false, Math.Clamp(Int(args, "limit") ?? 100, 1, 300), ct).ConfigureAwait(false),
                "get_sheet" => await SheetAsync(Int(args, "sheet_number") ?? throw new ArgumentException("sheet_number is needed."), ct).ConfigureAwait(false),
                "list_pending_receipts" => PendingReceipts(),
                "get_history" => History(args),
                _ => throw new McpError(-32602, $"Unknown tool: {name}"),
            };
            return new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = result.ToJsonString(Pretty) }),
                ["structuredContent"] = result,
                ["isError"] = false,
            };
        }
        catch (McpError) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Warn($"Muse MCP: {name} failed: {ex.Message}");
            return new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"{name} failed: {ex.Message}" }),
                ["isError"] = true,
            };
        }
    }

    private JsonObject Status()
    {
        var s = src.Status();
        var now = src.Now();
        return new JsonObject
        {
            ["app"] = "eStream Assistant",
            ["version"] = s.Version,
            ["pc_time"] = Ts(now),
            ["time_zone"] = TimeZoneInfo.Local.Id,
            ["estream"] = s.EStream,
            ["estream_sql"] = s.EStreamSql,
            ["claude"] = s.Claude,
            ["run_in_progress"] = s.Busy,
            ["run_in_progress_note"] = s.Busy
                ? $"The Assistant is working right now ({s.BusyWith ?? "a run"}). Don't start anything on the PC until it finishes."
                : "No run in progress.",
            ["open_receipt"] = s.OpenReceipt is { } o
                ? new JsonObject { ["receipt_id"] = o.Id, ["title"] = o.Title, ["rows_ready"] = o.Ready, ["rows_to_do"] = o.ToDo }
                : null,
            ["pending_changes_waiting_for_save"] = s.PendingChanges,
            ["read_only"] = true,
        };
    }

    // ---------- receipts ----------

    /// <summary>Facts about one sheet, from the app's list and eStream.</summary>
    private sealed record SheetFacts(int Id, StockSheetRecord? App, StockSheetRecord? Removed, StockSheetInfo? EStream, bool EStreamChecked)
    {
        public bool InEStream => EStream is not null;
        public bool Posted => EStream?.Closed == true || App?.Posted == true;
        public bool Open => EStream is { Closed: false } && App?.Posted != true;
        public bool DeletedInEStream => EStreamChecked && EStream is null && App?.Posted != true || App?.Gone == true || Removed is not null;

        public string State => Posted ? "POSTED" : Open ? "OPEN_NOT_POSTED" : DeletedInEStream ? "DELETED_IN_ESTREAM"
            : EStreamChecked ? "NOT_IN_ESTREAM" : "UNKNOWN (eStream couldn't be read)";

        public JsonObject ToJson() => new()
        {
            ["sheet_number"] = Id,
            ["state"] = State,
            ["posted"] = Posted,
            ["posted_time"] = App?.PostedTime is { } pt ? Ts(pt) : EStream is { Closed: true, CloseDate: { } cd } ? Ts(cd) : null,
            ["posted_time_source"] = App?.PostedTime is not null ? "posted from the Assistant" : EStream is { Closed: true, CloseDate: not null } ? "eStream sheet date" : null,
            ["rows_in_estream"] = EStream?.Lines,
            ["rows_sent_by_app"] = App?.Rows ?? Removed?.Rows,
            ["made_by_app"] = App is not null || Removed is not null,
            ["made_time"] = (App ?? Removed)?.Created is { } c ? Ts(c) : null,
            ["comment"] = EStream?.Comment ?? App?.Comment ?? Removed?.Comment,
            ["app_problem"] = App is { Failed: true } f ? f.Problem : null,
            ["taken_off_app_list"] = Removed?.Removed is { } r ? Ts(r) : null,
        };
    }

    private async Task<Dictionary<int, SheetFacts>> SheetFactsAsync(IEnumerable<int> ids, CancellationToken ct)
    {
        var wanted = ids.Distinct().ToList();
        var app = src.AppSheets().Where(s => s.SheetId is not null).GroupBy(s => s.SheetId!.Value).ToDictionary(g => g.Key, g => g.First());
        var removed = src.RemovedSheets().Where(s => s.SheetId is not null).GroupBy(s => s.SheetId!.Value).ToDictionary(g => g.Key, g => g.First());
        Dictionary<int, StockSheetInfo>? es = null;
        if (wanted.Count > 0)
        {
            try { es = (await src.EStreamSheetsById(wanted, ct).ConfigureAwait(false)).ToDictionary(s => s.Id); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log?.Warn("Muse MCP: reading the sheets in eStream failed: " + ex.Message); }
        }
        return wanted.ToDictionary(id => id, id => new SheetFacts(id, app.GetValueOrDefault(id), removed.GetValueOrDefault(id),
            es?.GetValueOrDefault(id), es is not null));
    }

    /// <summary>The run feed name Muse uses: RUN-08_2026-12-08_Costco-006537_3319.29.csv.</summary>
    private static readonly Regex RunName = new(@"^RUN-(?<run>\d+)_(?<date>\d{4}-\d{2}-\d{2})_(?<vendor>.+)-(?<doc>[^-_]+)_(?<total>\d+(?:\.\d+)?)(?:\.[A-Za-z]+)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private sealed record RunInfo(string Run, string Date, string Vendor, string Doc, decimal? Total, string FileName);

    private static RunInfo? ParseRun(string fileName)
    {
        var m = RunName.Match(Path.GetFileName(fileName.Trim()));
        if (!m.Success) return null;
        return new RunInfo("RUN-" + m.Groups["run"].Value, m.Groups["date"].Value, m.Groups["vendor"].Value.Replace('-', ' ').Trim(),
            m.Groups["doc"].Value, decimal.TryParse(m.Groups["total"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var t) ? t : null,
            Path.GetFileName(fileName.Trim()));
    }

    /// <summary>Row counts as last saved (the Building tab's own counts may differ a little until it's opened).</summary>
    private sealed record RowCounts(int Rows, int OnSheet, int LeftOut, int ToDo, int Ready, int NotOnSheet, int PriceOnly, int Inactive);

    private static RowCounts Count(SavedReceipt r)
    {
        bool On(SavedLine l) => r.OnSheet.ContainsKey(l.Input.Line);
        int leftOut = r.Lines.Count(l => !On(l) && l.Input.Skipped);
        int priceOnly = r.Lines.Count(l => l.Input.PriceOnly);
        int inactive = r.Lines.Count(l => !On(l) && !l.Input.Skipped && l.Status == ReceiptLineStatus.Inactive);
        int ready = r.Lines.Count(l => !On(l) && !l.Input.Skipped && !l.NeedsOwner && l.Upc is not null
                                        && l.Status != ReceiptLineStatus.Inactive && !l.Input.PriceOnly);
        int notOnSheet = r.Lines.Count(l => !On(l) && !l.Input.Skipped && l.Status != ReceiptLineStatus.Inactive && !l.Input.PriceOnly);
        return new RowCounts(r.Lines.Count, r.OnSheet.Count, leftOut, r.NeedsOwner, ready, notOnSheet, priceOnly, inactive);
    }

    private static string StateOf(SavedReceipt r, RowCounts c, IReadOnlyCollection<SheetFacts> sheets, bool openNow, int droppedItems = 0)
    {
        bool numberUnknown = r.OnSheet.Values.Any(v => v is null);
        if (sheets.Any(s => s.Posted))
            return c.NotOnSheet > 0 || sheets.Any(s => !s.Posted) || numberUnknown || droppedItems > 0 ? "PART_POSTED" : "POSTED";
        if (sheets.Any(s => s.Open) || numberUnknown) return "SHEET_MADE_NOT_POSTED";
        if (r.Finished is not null) return "DONE";
        return openNow ? "IN_PROGRESS" : "SAVED_FOR_LATER";
    }

    private static JsonObject Identity(SavedReceipt r)
    {
        var files = r.Files.Select(f => f.FileName).ToList();
        var run = files.Select(ParseRun).FirstOrDefault(x => x is not null) ?? ParseRun(r.Source) ?? ParseRun(r.Name);
        decimal? lineSum = r.Lines.Any(l => l.Input.LineTotal is not null) ? r.Lines.Sum(l => l.Input.LineTotal ?? 0) : null;
        return new JsonObject
        {
            ["receipt_id"] = r.Id,
            ["title"] = r.Title,
            ["own_name"] = r.Name.Length > 0 ? r.Name : null,
            ["store"] = r.Store.Length > 0 ? r.Store : null,
            ["date"] = r.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["file_names"] = new JsonArray(files.Select(f => (JsonNode)f).ToArray()),
            ["run"] = run is null ? null : new JsonObject
            {
                ["run"] = run.Run, ["date"] = run.Date, ["vendor"] = run.Vendor, ["doc_number"] = run.Doc, ["total"] = run.Total, ["file_name"] = run.FileName,
            },
            ["sum_of_line_totals"] = lineSum,
            ["stock_sheet_comment"] = ReceiptNames.SheetComment(r.Store, r.Date, r.Source, r.Name),
        };
    }

    private async Task<JsonObject> SummaryAsync(SavedReceipt r, Dictionary<int, SheetFacts> facts, string? openId, CancellationToken ct)
    {
        _ = ct;
        var c = Count(r);
        var sheets = r.OnSheet.Values.OfType<int>().Distinct().Select(id => facts[id]).ToList();
        var o = Identity(r);
        o["state"] = StateOf(r, c, sheets, r.Id == openId);
        o["done"] = r.Finished is not null;
        o["rows"] = c.Rows;
        o["rows_ready"] = c.Ready;
        o["rows_to_do"] = c.ToDo;
        o["rows_on_a_sheet"] = c.OnSheet;
        o["rows_left_out"] = c.LeftOut;
        o["rows_not_on_a_sheet_yet"] = c.NotOnSheet;
        o["stock_sheets"] = new JsonArray(sheets.Select(s => (JsonNode)s.ToJson()).ToArray());
        if (r.OnSheet.Values.Any(v => v is null)) o["note"] = "Some rows are on a stock sheet whose number the app doesn't know.";
        o["saved_time"] = Ts(r.Saved);
        o["last_activity"] = Ts(r.Finished ?? r.Updated);
        o["done_time"] = r.Finished is { } f ? Ts(f) : null;
        return await Task.FromResult(o).ConfigureAwait(false);
    }

    private static JsonObject DeletedJson(DeletedReceipt d)
    {
        var run = d.FileNames.Select(ParseRun).FirstOrDefault(x => x is not null);
        return new JsonObject
        {
            ["receipt_id"] = d.Id,
            ["title"] = d.Title,
            ["store"] = d.Store.Length > 0 ? d.Store : null,
            ["date"] = d.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["file_names"] = new JsonArray(d.FileNames.Select(f => (JsonNode)f).ToArray()),
            ["run"] = run is null ? null : new JsonObject { ["run"] = run.Run, ["date"] = run.Date, ["vendor"] = run.Vendor, ["doc_number"] = run.Doc, ["total"] = run.Total },
            ["state"] = "DELETED",
            ["rows"] = d.Rows,
            ["stock_sheet_numbers"] = new JsonArray(d.OnSheet.Values.OfType<int>().Distinct().Select(i => (JsonNode)i).ToArray()),
            ["note"] = d.OnSheet.Count > 0 ? "Deleted after some rows went on a stock sheet: those sheets stay in eStream." : null,
            ["saved_time"] = Ts(d.Saved),
            ["deleted_time"] = Ts(d.Deleted),
            ["last_activity"] = Ts(d.Deleted),
        };
    }

    private async Task<JsonObject> ListReceiptsAsync(bool includeDone, bool includeDeleted, CancellationToken ct)
    {
        var all = src.Receipts().Where(r => includeDone || r.Finished is null).OrderByDescending(r => r.Finished ?? r.Updated).ToList();
        var facts = await SheetFactsAsync(all.SelectMany(r => r.OnSheet.Values.OfType<int>()), ct).ConfigureAwait(false);
        var openId = src.Status().OpenReceipt?.Id;
        var list = new JsonArray();
        foreach (var r in all) list.Add(await SummaryAsync(r, facts, openId, ct).ConfigureAwait(false));
        if (includeDeleted) foreach (var d in src.DeletedReceipts()) list.Add(DeletedJson(d));
        return new JsonObject
        {
            ["receipts"] = list,
            ["count"] = list.Count,
            ["estream_sheets_checked"] = facts.Count == 0 || facts.Values.All(f => f.EStreamChecked),
            ["notes"] = new JsonArray(
                "A receipt not listed here was never opened in the Assistant (NOT_STARTED).",
                "Deleted receipts are only recorded from Assistant v2.2.5 on.",
                "rows_ready / rows_to_do are as last saved; get_receipt_status recounts them."),
        };
    }

    private async Task<JsonObject> FindReceiptAsync(JsonObject args, CancellationToken ct)
    {
        var file = Text(args, "file_name");
        var run = file is null ? null : ParseRun(file);
        var vendor = Text(args, "vendor") ?? run?.Vendor;
        var date = Text(args, "date") ?? run?.Date;
        var doc = Text(args, "doc_number") ?? run?.Doc;
        decimal? total = Dec(args, "total") ?? run?.Total;
        if (file is null && vendor is null && date is null && doc is null && total is null)
            throw new ArgumentException("Give at least one of file_name, vendor, date, doc_number or total.");

        // Two things agreeing (e.g. document number, or date + vendor) unless fewer were given.
        int possible = (doc is { Length: > 0 } ? 40 : 0) + (vendor is { Length: > 0 } ? 15 : 0) + (date is { Length: > 0 } ? 20 : 0) + (total is not null ? 25 : 0);
        int needed = Math.Min(35, possible);
        static string Squash(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        var hits = new List<(int Score, List<string> Why, SavedReceipt? R, DeletedReceipt? D)>();

        void Score(string? store, DateOnly? rDate, IEnumerable<string> names, decimal? rTotal, SavedReceipt? r, DeletedReceipt? d)
        {
            var why = new List<string>();
            int score = 0;
            var nameList = names.Where(n => n.Length > 0).ToList();
            if (file is not null && nameList.Any(n => string.Equals(Path.GetFileName(n), Path.GetFileName(file), StringComparison.OrdinalIgnoreCase)))
            { score += 100; why.Add("same file name"); }
            if (doc is { Length: > 0 } && nameList.Any(n => Squash(n).Contains(Squash(doc), StringComparison.Ordinal)))
            { score += 40; why.Add($"document number {doc} in its name"); }
            if (vendor is { Length: > 0 } && store is { Length: > 0 } && (Squash(store).Contains(Squash(vendor), StringComparison.Ordinal) || Squash(vendor).Contains(Squash(store), StringComparison.Ordinal)))
            { score += 15; why.Add("same vendor"); }
            if (date is { Length: > 0 } && rDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) == date)
            { score += 20; why.Add("same date"); }
            if (total is { } t && rTotal is { } rt && Math.Abs(rt - t) <= 0.05m)
            { score += 25; why.Add("same total"); }
            if (score >= needed || why.Contains("same file name")) hits.Add((score, why, r, d));
        }

        foreach (var r in src.Receipts())
        {
            var names = r.Files.Select(f => f.FileName).Append(r.Name).Append(r.Source);
            var rt = r.Files.Select(f => ParseRun(f.FileName)?.Total).FirstOrDefault(x => x is not null)
                     ?? (r.Lines.Any(l => l.Input.LineTotal is not null) ? r.Lines.Sum(l => l.Input.LineTotal ?? 0) : null);
            Score(r.Store, r.Date, names, rt, r, null);
        }
        foreach (var d in src.DeletedReceipts())
            Score(d.Store, d.Date, d.FileNames.Append(d.Title), d.FileNames.Select(f => ParseRun(f)?.Total).FirstOrDefault(x => x is not null), null, d);

        var best = hits.OrderByDescending(h => h.Score).Take(5).ToList();
        var facts = await SheetFactsAsync(best.Where(h => h.R is not null).SelectMany(h => h.R!.OnSheet.Values.OfType<int>()), ct).ConfigureAwait(false);
        var openId = src.Status().OpenReceipt?.Id;
        var matches = new JsonArray();
        foreach (var h in best)
        {
            var o = h.R is not null ? await SummaryAsync(h.R, facts, openId, ct).ConfigureAwait(false) : DeletedJson(h.D!);
            o["match_score"] = h.Score;
            o["matched_on"] = new JsonArray(h.Why.Select(w => (JsonNode)w).ToArray());
            matches.Add(o);
        }
        return new JsonObject
        {
            ["looked_for"] = new JsonObject { ["file_name"] = file, ["vendor"] = vendor, ["date"] = date, ["doc_number"] = doc, ["total"] = total },
            ["found"] = matches.Count > 0,
            ["state"] = matches.Count == 0 ? "NOT_STARTED" : null,
            ["matches"] = matches,
            ["note"] = matches.Count == 0
                ? "The Assistant has no receipt like this: it was never opened there (or was deleted before v2.2.5, which didn't record deletes)."
                : "Best match first. A document number or the same feed file name is the strongest match; date, vendor and total back it up.",
        };
    }

    private async Task<JsonObject> ReceiptStatusAsync(string id, bool includeRows, CancellationToken ct)
    {
        var r = src.Receipts().FirstOrDefault(x => x.Id == id);
        if (r is null)
        {
            var d = src.DeletedReceipts().FirstOrDefault(x => x.Id == id);
            if (d is not null) return DeletedJson(d);
            throw new ArgumentException($"No receipt with id {id}. Use list_receipts or find_receipt.");
        }
        var sheetIds = r.OnSheet.Values.OfType<int>().Distinct().ToList();
        var facts = await SheetFactsAsync(sheetIds, ct).ConfigureAwait(false);
        var c = Count(r);
        var o = Identity(r);

        // Each sheet: its rows in eStream against what was sent (the 12-digit barcode drop, musemcp.txt).
        var sheetsJson = new JsonArray();
        int dropped = 0;
        bool rowsUnknown = false;
        foreach (var sid in sheetIds)
        {
            var f = facts[sid];
            var sj = f.ToJson();
            var sent = Sent(f.App ?? f.Removed, r, sid);
            sj["receipt_rows_on_it"] = r.OnSheet.Count(kv => kv.Value == sid);
            var check = await CompareAsync(sid, sent, f.InEStream, ct).ConfigureAwait(false);
            foreach (var (k, v) in check) sj[k] = v?.DeepClone();
            if (check["items_missing_from_sheet"] is JsonArray miss) dropped += miss.Count;
            if (check["rows_check"]?.GetValue<string>() is { } rc && !rc.StartsWith("checked", StringComparison.Ordinal)) rowsUnknown = true;
            sheetsJson.Add(sj);
        }

        var openId = src.Status().OpenReceipt?.Id;
        o["state"] = StateOf(r, c, facts.Values.ToList(), r.Id == openId, dropped);
        o["done"] = r.Finished is not null;
        int ready = c.Ready, toDo = c.ToDo;
        string countsFrom = "as last saved";
        if (src.ExactCounts is not null && r.Finished is null)
        {
            try { (ready, toDo) = await src.ExactCounts(r, ct).ConfigureAwait(false); countsFrom = "recounted now against eStream"; }
            catch (Exception ex) when (ex is not OperationCanceledException) { log?.Warn($"Muse MCP: recounting receipt {r.Id} failed: {ex.Message}"); }
        }
        o["rows"] = c.Rows;
        o["rows_ready"] = ready;
        o["rows_to_do"] = toDo;
        o["row_counts"] = countsFrom;
        o["rows_on_a_sheet"] = c.OnSheet;
        o["rows_left_out"] = c.LeftOut;
        o["rows_not_on_a_sheet_yet"] = c.NotOnSheet;
        o["rows_price_only"] = c.PriceOnly;
        o["rows_inactive_in_estream"] = c.Inactive;
        o["stock_sheets"] = sheetsJson;
        o["items_missing_from_posted_or_open_sheets"] = dropped;
        if (rowsUnknown) o["warning"] = "The rows of at least one sheet couldn't be checked in eStream: don't read this as complete.";
        if (r.OnSheet.Values.Any(v => v is null)) o["note"] = "Some rows are on a stock sheet whose number the app doesn't know.";
        o["saved_time"] = Ts(r.Saved);
        o["last_activity"] = Ts(r.Finished ?? r.Updated);
        o["done_time"] = r.Finished is { } fin ? Ts(fin) : null;

        // Cost / price changes from this receipt: still waiting in Pending changes, and SAVEs since that touched its items.
        var title = r.Title;
        var waiting = src.PendingChanges().Where(p => p.Request.Reason is { } why
            && (why.Contains("Receipt " + title, StringComparison.OrdinalIgnoreCase) || why.Contains("from " + title, StringComparison.OrdinalIgnoreCase))).ToList();
        o["pending_changes_from_it_not_saved"] = new JsonArray(waiting.Select(p => (JsonNode)new JsonObject
        {
            ["upc"] = p.Upc.ToString(CultureInfo.InvariantCulture), ["item"] = p.Description, ["changes"] = p.ChangesText, ["status"] = p.Status.ToString(),
        }).ToArray());
        var upcs = r.Lines.Select(l => l.Upc).OfType<long>().ToHashSet();
        var saves = src.History().Where(h => !h.IsDryRun && !h.IsInterrupted && h.Time >= r.Saved.AddMinutes(-5))
            .SelectMany(h => h.Rows.Where(row => long.TryParse(row.Upc.Trim(), out var u) && upcs.Contains(u))
                .Select(row => (Run: h, Row: row)))
            .OrderBy(x => x.Run.Time).Take(200).ToList();
        o["saves_since_for_its_items"] = new JsonArray(saves.Select(x => (JsonNode)new JsonObject
        {
            ["time"] = Ts(x.Run.Time), ["run"] = x.Run.Name, ["upc"] = x.Row.Upc, ["item"] = x.Row.Description, ["changes"] = x.Row.Changes,
            ["status"] = x.Row.MappedStatus.ToString(), ["saved_in_estream"] = x.Row.MappedStatus == RowStatus.Applied,
        }).ToArray());
        o["changes_note"] = "saves_since_for_its_items lists SAVEs after this receipt was saved that changed one of its items. " +
                            "The History doesn't record which receipt a change came from, so check the changes (e.g. case cost) match.";

        if (includeRows)
            o["receipt_rows"] = new JsonArray(r.Lines.OrderBy(l => l.Input.Line).Select(l => (JsonNode)new JsonObject
            {
                ["line"] = l.Input.Line,
                ["printed"] = l.Input.Text,
                ["code"] = l.Input.Code,
                ["qty"] = l.Input.Qty,
                ["case_price"] = l.Input.CasePrice,
                ["line_total"] = l.Input.LineTotal,
                ["upc"] = l.Upc?.ToString(CultureInfo.InvariantCulture),
                ["item"] = l.Item,
                ["status"] = l.Status.ToString(),
                ["needs_owner"] = l.NeedsOwner && !r.OnSheet.ContainsKey(l.Input.Line),
                ["on_sheet"] = r.OnSheet.TryGetValue(l.Input.Line, out var sh) ? (sh is int n ? n : "number unknown") : null,
                ["left_out"] = l.Input.Skipped,
                ["price_only"] = l.Input.PriceOnly,
            }).ToArray());
        return o;
    }

    /// <summary>What the app sent for a sheet (UPC → count): its own record, else the receipt's rows on it.</summary>
    private static Dictionary<long, decimal>? Sent(StockSheetRecord? app, SavedReceipt? r, int sheetId)
    {
        if (app is { CountsCsv.Length: > 0 })
        {
            var d = new Dictionary<long, decimal>();
            foreach (var row in CountsCsv.Parse(app.CountsCsv).Rows)
                if (long.TryParse(row.Upc, NumberStyles.None, CultureInfo.InvariantCulture, out var u)) d[u] = row.Count;
            return d;
        }
        if (r is null) return null;
        var upcs = r.Lines.Where(l => r.OnSheet.TryGetValue(l.Input.Line, out var s) && s == sheetId && l.Upc is not null).Select(l => l.Upc!.Value).Distinct();
        return upcs.ToDictionary(u => u, _ => -1m); // count unknown: only which items
    }

    private async Task<IReadOnlyList<StockSheetLine>> LinesAsync(int sheetId, CancellationToken ct)
    {
        lock (_gate) if (_closedLines.TryGetValue(sheetId, out var kept)) return kept;
        var lines = await src.EStreamSheetLines(sheetId, ct).ConfigureAwait(false);
        if (lines.Count > 0 && lines.All(l => l.SheetClosed)) lock (_gate) _closedLines[sheetId] = lines;
        return lines;
    }

    /// <summary>The sheet's rows in eStream against what was sent: the items missing from it, and extra ones.</summary>
    private async Task<JsonObject> CompareAsync(int sheetId, Dictionary<long, decimal>? sent, bool inEStream, CancellationToken ct)
    {
        var o = new JsonObject();
        if (!inEStream) { o["rows_check"] = "not checked: the sheet isn't in eStream"; return o; }
        IReadOnlyList<StockSheetLine> lines;
        try { lines = await LinesAsync(sheetId, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            o["rows_check"] = "sheet contents unavailable: " + ex.Message;
            return o;
        }
        if (sent is null) { o["rows_check"] = "not checked: the app has no record of what was sent for this sheet"; return o; }
        var onSheet = lines.Select(l => l.Upc).ToHashSet();
        var missing = sent.Keys.Where(u => !onSheet.Contains(u)).OrderBy(u => u).ToList();
        var extra = onSheet.Where(u => !sent.ContainsKey(u)).OrderBy(u => u).ToList();
        o["rows_check"] = $"checked: {sent.Count} item(s) sent, {lines.Count} row(s) on the sheet in eStream";
        o["items_missing_from_sheet"] = new JsonArray(missing.Select(u => (JsonNode)new JsonObject
        {
            ["upc"] = u.ToString(CultureInfo.InvariantCulture),
            ["upc_digits"] = u.ToString(CultureInfo.InvariantCulture).Length,
            ["item"] = src.NameOf(u),
            ["count_sent"] = sent[u] >= 0 ? sent[u] : null,
        }).ToArray());
        o["items_on_sheet_not_sent_by_app"] = extra.Count;
        return o;
    }

    // ---------- sheets ----------

    private async Task<JsonObject> ListSheetsAsync(bool onlyApp, int limit, CancellationToken ct)
    {
        var app = src.AppSheets().Where(s => s.SheetId is not null).ToList();
        var removed = src.RemovedSheets().Where(s => s.SheetId is not null).ToList();
        var byReceipt = ReceiptBySheet();
        IReadOnlyList<StockSheetInfo> es;
        string? problem = null;
        try
        {
            if (onlyApp) es = await src.EStreamSheetsById(app.Concat(removed).Select(s => s.SheetId!.Value).Distinct().ToList(), ct).ConfigureAwait(false);
            else
            {
                (IReadOnlyList<StockSheetInfo> List, DateTime At)? cached;
                lock (_gate) cached = _sheetList;
                if (cached is { } c && DateTime.UtcNow - c.At < TimeSpan.FromMinutes(2)) es = c.List;
                else
                {
                    es = await src.EStreamSheets(ct).ConfigureAwait(false);
                    lock (_gate) _sheetList = (es, DateTime.UtcNow);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            es = [];
            problem = "eStream's stock sheets couldn't be read: " + ex.Message;
        }
        var ids = es.Select(s => s.Id).Concat(app.Select(s => s.SheetId!.Value)).Concat(removed.Select(s => s.SheetId!.Value)).Distinct()
            .OrderByDescending(i => i).Take(limit).ToList();
        var esById = es.ToDictionary(s => s.Id);
        var appById = app.GroupBy(s => s.SheetId!.Value).ToDictionary(g => g.Key, g => g.First());
        var remById = removed.GroupBy(s => s.SheetId!.Value).ToDictionary(g => g.Key, g => g.First());
        var list = new JsonArray();
        foreach (var id in ids)
        {
            if (onlyApp && !appById.ContainsKey(id) && !remById.ContainsKey(id)) continue;
            var f = new SheetFacts(id, appById.GetValueOrDefault(id), remById.GetValueOrDefault(id), esById.GetValueOrDefault(id),
                problem is null && (onlyApp || esById.Count > 0 && id >= esById.Keys.Min()));
            var j = f.ToJson();
            j["receipts"] = byReceipt.TryGetValue(id, out var rs) ? new JsonArray(rs.Select(x => (JsonNode)new JsonObject { ["receipt_id"] = x.Id, ["title"] = x.Title }).ToArray()) : new JsonArray();
            list.Add(j);
        }
        return new JsonObject
        {
            ["sheets"] = list,
            ["count"] = list.Count,
            ["problem"] = problem,
            ["note"] = "posted = closed in eStream. made_by_app = the Assistant made it (its comment is \"Receipt <name>\"). " +
                       "Use get_sheet for a sheet's rows.",
        };
    }

    private Dictionary<int, List<SavedReceipt>> ReceiptBySheet() =>
        src.Receipts().SelectMany(r => r.OnSheet.Values.OfType<int>().Distinct().Select(s => (s, r)))
            .GroupBy(x => x.s).ToDictionary(g => g.Key, g => g.Select(x => x.r).ToList());

    private async Task<JsonObject> SheetAsync(int sheetId, CancellationToken ct)
    {
        var facts = (await SheetFactsAsync([sheetId], ct).ConfigureAwait(false))[sheetId];
        var o = facts.ToJson();
        var receipts = ReceiptBySheet().GetValueOrDefault(sheetId) ?? [];
        o["receipts"] = new JsonArray(receipts.Select(x => (JsonNode)new JsonObject { ["receipt_id"] = x.Id, ["title"] = x.Title }).ToArray());
        if (!facts.InEStream)
        {
            o["rows_check"] = facts.EStreamChecked ? "The sheet isn't in eStream (deleted there, or a wrong number)." : "eStream couldn't be read: sheet contents unavailable.";
            return o;
        }
        IReadOnlyList<StockSheetLine> lines;
        try { lines = await LinesAsync(sheetId, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            o["rows_check"] = "sheet contents unavailable: " + ex.Message;
            return o;
        }
        o["rows"] = new JsonArray(lines.OrderBy(l => l.Upc).Select(l => (JsonNode)new JsonObject
        {
            ["upc"] = l.Upc.ToString(CultureInfo.InvariantCulture),
            ["item"] = l.Description.Length > 0 ? l.Description : src.NameOf(l.Upc),
            ["system_count"] = l.System,
            ["counted"] = l.Counted,
            ["adjustment"] = l.Adjustment,
        }).ToArray());
        var sent = Sent(facts.App ?? facts.Removed, receipts.Count == 1 ? receipts[0] : null, sheetId);
        foreach (var (k, v) in await CompareAsync(sheetId, sent, true, ct).ConfigureAwait(false)) o[k] = v?.DeepClone();
        return o;
    }

    // ---------- building tab and history ----------

    private JsonObject PendingReceipts()
    {
        var openId = src.Status().OpenReceipt?.Id;
        var list = new JsonArray();
        foreach (var r in src.Receipts().Where(r => r.Finished is null).OrderBy(r => r.Saved))
        {
            var c = Count(r);
            var waiting = r.Lines.Where(l => l.NeedsOwner && !r.OnSheet.ContainsKey(l.Input.Line))
                .GroupBy(l => l.Status switch
                {
                    ReceiptLineStatus.NoMatch => "scan the barcode (not found in eStream)",
                    ReceiptLineStatus.NeedsChoice => "pick the item",
                    ReceiptLineStatus.Unreadable => "read the row on the receipt",
                    _ => "check the quantity / units",
                })
                .Select(g => (JsonNode)new JsonObject { ["what"] = g.Key, ["rows"] = g.Count() }).ToArray();
            var o = Identity(r);
            o["open_now"] = r.Id == openId;
            o["rows"] = c.Rows;
            o["rows_ready"] = c.Ready;
            o["rows_to_do"] = c.ToDo;
            o["rows_on_a_sheet"] = c.OnSheet;
            o["waiting_on"] = new JsonArray(waiting);
            o["saved_time"] = Ts(r.Saved);
            o["last_activity"] = Ts(r.Updated);
            list.Add(o);
        }
        return new JsonObject { ["receipts"] = list, ["count"] = list.Count, ["note"] = "Counts are as last saved." };
    }

    private JsonObject History(JsonObject args)
    {
        DateOnly? from = DateArg(args, "from"), to = DateArg(args, "to");
        var text = Text(args, "text");
        bool dry = Bool(args, "include_dry_runs") ?? true;
        int limit = Math.Clamp(Int(args, "limit") ?? 30, 1, 300);
        var runs = src.History()
            .Where(h => (dry || !h.IsDryRun)
                        && (from is null || DateOnly.FromDateTime(h.Time) >= from)
                        && (to is null || DateOnly.FromDateTime(h.Time) <= to)
                        && (text is null || h.Matches(text)))
            .OrderByDescending(h => h.Time).Take(limit).ToList();
        return new JsonObject
        {
            ["runs"] = new JsonArray(runs.Select(h => (JsonNode)new JsonObject
            {
                ["time"] = Ts(h.Time),
                ["name"] = h.Name,
                ["kind"] = h.IsInterrupted ? "Unfinished save" : h.IsDryRun ? "Dry run (practice: nothing was saved)" : "Save",
                ["is_dry_run"] = h.IsDryRun,
                ["summary"] = h.Summary,
                ["rows"] = new JsonArray(h.Rows.Take(100).Select(r => (JsonNode)new JsonObject
                {
                    ["upc"] = r.Upc, ["item"] = r.Description, ["changes"] = r.Changes, ["status"] = r.MappedStatus.ToString(),
                    ["saved_in_estream"] = !h.IsDryRun && r.MappedStatus == RowStatus.Applied, ["message"] = r.Message,
                }).ToArray()),
            }).ToArray()),
            ["count"] = runs.Count,
            ["note"] = "Only SAVEs (is_dry_run = false) with status Applied changed eStream. Stock sheets aren't in this list: see list_stock_sheets.",
        };
    }

    /// <summary>
    /// A saved receipt's ready / to-do rows counted the way the Building tab does: its rows matched again against
    /// eStream in a session of its own (nothing is saved, nothing shared with the open receipt).
    /// </summary>
    public static async Task<(int Ready, int ToDo)> RecountAsync(Data.ItemLookupService lookup, Func<IReadOnlyCollection<int>> endings,
        SavedReceipt r, ReceiptAbbreviations? abbreviations = null, CancellationToken ct = default)
    {
        // No remembered picks: matching with them records them again, and this check never writes anything.
        var session = new ReceiptSession(lookup, endings) { Abbreviations = abbreviations ?? ReceiptAbbreviations.BuiltIn };
        await session.RestoreAsync(r.Source, r.Lines.Select(l => l.Input).ToList(), r.OnSheet, r.Store, r.Date, ct).ConfigureAwait(false);
        var lines = session.Lines;
        var onSheet = session.LinesOnStockSheets;
        var questions = ReceiptQuestions.For(lines, onSheet);
        int ready = lines.Count(l => !onSheet.ContainsKey(l.Number) && !l.Input.Skipped && l.Item is { Inactive: false } && l.ReceivedUnits > 0
                                     && questions.All(q => !q.Covers(l.Number)));
        return (ready, questions.Count);
    }

    // ---------- helpers ----------

    /// <summary>A local PC time with its offset, e.g. 2026-12-11T14:50:00-08:00.</summary>
    internal static string Ts(DateTime t)
    {
        var local = t.Kind == DateTimeKind.Utc ? t.ToLocalTime() : DateTime.SpecifyKind(t, DateTimeKind.Local);
        return new DateTimeOffset(local).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
    }

    private static string? Text(JsonObject a, string k) =>
        a[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length > 0 ? s.Trim() : null;

    private static bool? Bool(JsonObject a, string k) => a[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    private static decimal? Dec(JsonObject a, string k)
    {
        if (a[k] is not JsonValue v) return null;
        // A number or a string like "$3,319.29": whatever the value holds, read it from its JSON text.
        var text = v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : v.ToJsonString();
        return decimal.TryParse(text.Replace("$", "").Replace(",", "").Trim(), NumberStyles.Number | NumberStyles.AllowExponent,
            CultureInfo.InvariantCulture, out var p) ? p : null;
    }

    private static int? Int(JsonObject a, string k) => Dec(a, k) is { } d ? (int)Math.Round(d) : null;

    private static DateOnly? DateArg(JsonObject a, string k) =>
        Text(a, k) is { } s ? DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d
            : throw new ArgumentException($"{k} must be a date like 2026-12-01.") : null;
}
