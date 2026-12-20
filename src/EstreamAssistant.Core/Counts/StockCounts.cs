using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EstreamAssistant.Core.Changes;
using EstreamAssistant.Core.Data;
using EstreamAssistant.Core.Logging;

namespace EstreamAssistant.Core.Counts;

/// <summary>
/// One counted item. Over/short = counted − system on-hand. <paramref name="CountedAt"/> and <paramref name="SoldAtCount"/>
/// (eStream's Sold figure when it was counted) show whether it sold between counting and making the sheet.
/// <paramref name="Note"/> explains a count the app worked out (a receipt: "on hand 4 + received 24 = 28").
/// </summary>
public sealed record CountRow(long Upc, string Description, decimal Count, decimal SystemOnHand, decimal UnitCost,
    DateTime? CountedAt = null, decimal? SoldAtCount = null, string? Note = null)
{
    public decimal OverShort => Count - SystemOnHand;
    /// <summary>Value of the over/short at unit cost (an estimate).</summary>
    public decimal OverShortValue => Math.Round(OverShort * UnitCost, 2);
}

public sealed record CountInput(string Upc, decimal Count);

public sealed record CountOutcome(string Upc, bool Added, string Description, string Message, CountRow? Row);

/// <summary>A stock sheet this app created (stage 1). Only these can be posted, never a protected one.</summary>
public sealed record StockSheetRecord
{
    public int? SheetId { get; init; }
    public DateTime Created { get; init; }
    public string Comment { get; init; } = "";
    public int Rows { get; init; }
    public string CountsHash { get; init; } = "";
    public string CountsCsv { get; init; } = "";
    public bool Posted { get; init; }
    public DateTime? PostedTime { get; init; }
    /// <summary>Made by the mock engine: a TEST sheet that never touched eStream.</summary>
    public bool IsMock { get; init; }
    public string LastOutput { get; init; } = "";
    /// <summary>
    /// The script made the sheet but it doesn't match the counts (test 3: "sheet has 9 lines, expected 10"). It is left
    /// open in eStream and must never be posted from the app.
    /// </summary>
    public bool Failed { get; init; }
    public string Problem { get; init; } = "";
    /// <summary>The sheet isn't in eStream any more (deleted there, test 4: sheet 10763).</summary>
    public bool Gone { get; init; }
    /// <summary>Posted (closed) in eStream itself, not from the app (hand-off 10: such sheets still showed Post).</summary>
    public bool PostedInEStream { get; init; }
    /// <summary>When the owner took this (deleted in eStream) sheet off the app's list with Delete…; null = still listed.</summary>
    public DateTime? Removed { get; init; }
}

/// <summary>The plain answer after "Make stock sheet": MADE or NOT made, in its own window.</summary>
public sealed record SheetHeadline(string Title, string Text, ResultLevel Level)
{
    /// <summary>Null when the owner cancelled (nothing to report).</summary>
    public static SheetHeadline? ForMake(SheetRun run, int rows, Func<long, string>? name = null, bool fromReceipt = false)
    {
        if (run.Cancelled) return null;
        string Names(IEnumerable<long> upcs) => string.Join(", ", upcs.Select(u => name?.Invoke(u) is { Length: > 0 } n ? n : u.ToString(CultureInfo.InvariantCulture)));
        var back = (run.Reactivated.Count > 0 ? $"\n\nTurned back on in eStream: {Names(run.Reactivated)}. They ring up at the register in about 3 minutes." : "")
            + (run.NotReactivated.Count > 0 ? $"\n\nNOT turned back on, so left off the sheet: {Names(run.NotReactivated)}. Turn them on in eStream (Item List > Inactive Items > Reactivate), then make another sheet for them." : "");
        if (run.Ok && run.SheetId is int id)
            return new($"Stock sheet {id} MADE",
                $"Stock sheet {id} MADE in eStream ({rows - run.NotReactivated.Count} item{(rows - run.NotReactivated.Count == 1 ? "" : "s")}).\n\n" +
                (fromReceipt ? "The stock is NOT added yet: press Post beside the receipt on the Building tab." : "The stock is NOT added yet: post the sheet on the Stock counts tab.") + back,
                run.NotReactivated.Count > 0 ? ResultLevel.Warn : ResultLevel.Good);
        if (back.Length > 0) run = run with { Message = run.Message + back };
        if (run.SheetId is int wrong)
            return new($"Stock sheet {wrong} is NOT right", run.Message, ResultLevel.Warn);
        if (run.MadeWithoutNumber)
            return new("Stock sheet made: number unknown", run.Message, ResultLevel.Warn);
        return new("NO stock sheet made", "NO stock sheet was made. Nothing in eStream changed.\n\n" + run.Message, ResultLevel.Bad);
    }
}

public sealed record SheetRun(bool Ok, string Message, string Output, int? SheetId = null)
{
    /// <summary>Set by a POST: whether eStream shows the sheet posted. Null for every other run.</summary>
    public PostOutcome? Post { get; init; }
    /// <summary>The owner pressed Cancel at the confirmation: nothing ran.</summary>
    public bool Cancelled { get; init; }
    /// <summary>The sheet was made, but the script didn't report its number.</summary>
    public bool MadeWithoutNumber { get; init; }
    /// <summary>Items that were switched off (inactive) in eStream and were turned back on before the sheet was made.</summary>
    public IReadOnlyList<long> Reactivated { get; init; } = [];
    /// <summary>Items asked to be turned back on that weren't: the engine left them off the sheet.</summary>
    public IReadOnlyList<long> NotReactivated { get; init; } = [];
}

/// <summary>What a POST did, checked against eStream's database (the sheet is closed once posted).</summary>
public enum PostOutcome { Posted, NotPosted, Unsure }

/// <summary>Stock sheet operations of the engine (spec 8.2). Post is only ever called from the owner's button.</summary>
public interface IStockSheetExecutor
{
    bool IsMock { get; }
    Task<SheetRun> CheckAsync(string countsCsv, CancellationToken ct);
    Task<SheetRun> CreateSheetAsync(string countsCsv, string comment, CancellationToken ct);
    /// <summary>
    /// Makes the sheet after turning these inactive items back on (inactive-report 5d: New-EsStockSheet.ps1 -Reactivate).
    /// An item that couldn't be turned back on is left off the sheet (<see cref="SheetRun.NotReactivated"/>).
    /// </summary>
    Task<SheetRun> CreateSheetAsync(string countsCsv, string comment, IReadOnlyCollection<long> reactivate, CancellationToken ct) =>
        reactivate.Count == 0 ? CreateSheetAsync(countsCsv, comment, ct)
            : Task.FromResult(new SheetRun(false, "This engine can't turn inactive items back on. Nothing was made.", ""));
    Task<SheetRun> PostDryRunAsync(int sheetId, CancellationToken ct);
    Task<SheetRun> PostAsync(int sheetId, CancellationToken ct);
    /// <summary>
    /// Turns one switched-off item back on (Set-EsItemActive.ps1 -Upc X: Inactive Items tab, OCR row check, Reactivate
    /// pressed by name). <see cref="SheetRun.Reactivated"/> holds the UPC when it worked or was already active.
    /// </summary>
    Task<SheetRun> ReactivateAsync(long upc, CancellationToken ct) =>
        Task.FromResult(new SheetRun(false, "This engine can't turn items back on. Nothing was changed.", ""));
}

public static class CountsCsv
{
    /// <summary>TEMPLATE-counts.csv: header UPC,Count, CRLF.</summary>
    public static string Write(IEnumerable<CountRow> rows)
    {
        var sb = new StringBuilder("UPC,Count\r\n");
        foreach (var r in rows.OrderBy(r => r.Upc))
            sb.Append(r.Upc.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(r.Count.ToString("0.##", CultureInfo.InvariantCulture)).Append("\r\n");
        return sb.ToString();
    }

    public static string Hash(string csv) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(csv)));

    /// <summary>Reads UPC,Count lines (header optional). Bad lines are reported, not guessed.</summary>
    public static (List<CountInput> Rows, List<string> Problems) Parse(string text)
    {
        var rows = new List<CountInput>();
        var problems = new List<string>();
        int n = 0;
        foreach (var rec in ResultsCsv.ParseRecords(text.TrimStart('﻿')))
        {
            n++;
            if (rec.All(c => c.Trim().Length == 0)) continue;
            if (n == 1 && rec[0].Trim().Equals("UPC", StringComparison.OrdinalIgnoreCase)) continue;
            if (rec.Count < 2) { problems.Add($"Line {n}: needs UPC,Count."); continue; }
            var upc = rec[0].Trim();
            if (!Upc.UpcNormalizer.LooksLikeUpc(upc)) { problems.Add($"Line {n}: '{upc}' isn't a UPC."); continue; }
            if (!decimal.TryParse(rec[1].Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var count) || count < 0 || count > 100_000)
            { problems.Add($"Line {n}: count '{rec[1].Trim()}' isn't valid."); continue; }
            rows.Add(new CountInput(upc, count));
        }
        return (rows, problems);
    }
}

/// <summary>
/// The stock count list and the app's stock sheets (spec 6.6, S5, S6).
/// - Preview (over/short) changes nothing.
/// - Create sheet (stage 1) needs a confirmation (it uses up a sheet number) and refuses counts
///   that were already imported (imports ACCUMULATE in eStream).
/// - POST (stage 2, NO UNDO) is only for sheets this app created, never a protected sheet,
///   never twice, and only after a post dry run and the owner typing the sheet number.
/// </summary>
public sealed class StockCounts
{
    public const int MaxRows = 2000;

    private readonly ItemLookupService _lookup;
    private readonly IStockSheetExecutor _executor;
    private readonly Func<IReadOnlyCollection<int>> _protectedSheets;
    private readonly string? _draftFile;
    private readonly string? _registryFile;
    private readonly AppLog? _log;
    private readonly object _gate = new();
    private List<CountRow> _rows = [];
    private List<StockSheetRecord> _sheets = [];

    public StockCounts(ItemLookupService lookup, IStockSheetExecutor executor, Func<IReadOnlyCollection<int>> protectedSheets,
        string? dataFolder = null, AppLog? log = null)
    {
        _lookup = lookup;
        _executor = executor;
        _protectedSheets = protectedSheets;
        _log = log;
        if (dataFolder is not null)
        {
            _draftFile = Path.Combine(dataFolder, "counts-draft.json");
            _registryFile = Path.Combine(dataFolder, executor.IsMock ? "stock-sheets-mock.json" : "stock-sheets.json");
            _rows = Load<List<CountRow>>(_draftFile) ?? [];
            _sheets = (Load<List<StockSheetRecord>>(_registryFile) ?? []).Select(MarkIfFailed).ToList();
            _removedFile = Path.Combine(dataFolder, executor.IsMock ? "stock-sheets-removed-mock.json" : "stock-sheets-removed.json");
            _removed = Load<List<StockSheetRecord>>(_removedFile) ?? [];
        }
    }

    private readonly string? _removedFile;
    private readonly List<StockSheetRecord> _removed = [];

    /// <summary>Sheets taken off the list with Delete… (deleted in eStream), newest first. Kept so Muse's check can say so.</summary>
    public IReadOnlyList<StockSheetRecord> RemovedSheets { get { lock (_gate) return _removed.OrderByDescending(s => s.Removed).ToList(); } }

    public event EventHandler? Changed;
    /// <summary>
    /// A stock sheet run finished, made or not (not when the owner pressed Cancel): the app shows a window saying
    /// which, whoever started it (Building tab, Stock counts tab or the chat). Raised off the UI thread.
    /// </summary>
    public event EventHandler<SheetHeadline>? SheetFinished;
    /// <summary>Raised around engine work (for the "don't touch" overlay). The string says what's running.</summary>
    public event EventHandler<string>? WorkStarted;
    public event EventHandler? WorkFinished;

    /// <summary>Set by the app: returns why the engine can't run now (e.g. eStream not open), or null.</summary>
    public Func<string?> EngineBlocker { get; set; } = () => null;

    /// <summary>
    /// Set by the app: the in-app confirmation for creating a sheet (also used when Claude asks).
    /// The third argument is the timing warnings from <see cref="TimingCheckAsync"/> (may be empty).
    /// </summary>
    public Func<IReadOnlyList<CountRow>, string, IReadOnlyList<string>, Task<bool>> ConfirmCreate { get; set; } = (_, _, _) => Task.FromResult(false);

    /// <summary>A count older than this gets a warning before the sheet is made.</summary>
    public static readonly TimeSpan OldCount = TimeSpan.FromHours(24);

    /// <summary>
    /// eStream records system stock when the sheet is MADE (manual: Stock Sheets - Creating). Items that sold after
    /// they were counted will show a wrong over/short. Re-reads Sold for each row and returns plain warnings.
    /// </summary>
    public async Task<IReadOnlyList<string>> TimingCheckAsync(IReadOnlyList<CountRow> rows, CancellationToken ct = default)
    {
        var sold = new List<(CountRow Row, decimal Since)>();
        foreach (var r in rows)
        {
            if (r.SoldAtCount is not decimal then) continue;
            var item = await _lookup.Repository.GetByBarcodeAsync(r.Upc, ct).ConfigureAwait(false);
            if (item is not null && item.Sold > then) sold.Add((r, item.Sold - then));
        }
        var w = new List<string>();
        if (sold.Count > 0)
        {
            var names = string.Join(", ", sold.OrderByDescending(x => x.Since).Take(6).Select(x => $"{x.Row.Description} ({N(x.Since)} sold)"));
            w.Add($"{sold.Count} item{(sold.Count == 1 ? "" : "s")} sold since {(sold.Count == 1 ? "it was" : "they were")} counted: {names}" +
                  $"{(sold.Count > 6 ? $" and {sold.Count - 6} more" : "")}. eStream takes system stock when the sheet is made, so these will show as short " +
                  "by what sold. Recount them, or lower their counts by what sold, before making the sheet.");
        }
        var old = rows.Where(r => r.CountedAt is { } t && DateTime.Now - t > OldCount).ToList();
        if (old.Count > 0)
            w.Add($"{old.Count} count{(old.Count == 1 ? " is" : "s are")} more than a day old (oldest {old.Min(r => r.CountedAt):MMM d, h:mm tt}). " +
                  "Sales and deliveries since then can make the over/short wrong.");
        return w;
    }

    /// <summary>The manual's checklist for accurate counts (shown when making a sheet).</summary>
    public static IReadOnlyList<string> CountChecklist { get; } =
    [
        "Received invoices, transfers and credit notes are finished in eStream.",
        "The registers' sales are in (after end-of-day polling), and nothing was sold from the counted area since counting.",
    ];

    public bool IsMock => _executor.IsMock;
    public bool IsRunning { get; private set; }
    public IReadOnlyList<CountRow> Rows { get { lock (_gate) return _rows.ToList(); } }
    public IReadOnlyList<StockSheetRecord> Sheets { get { lock (_gate) return _sheets.OrderByDescending(s => s.Created).ToList(); } }

    /// <summary>F6.5: no real (non-mock) sheet has been posted yet.</summary>
    public bool IsFirstRealPost { get { lock (_gate) return !_executor.IsMock && !_sheets.Any(s => s.Posted && !s.IsMock); } }

    // --- the count list -------------------------------------------------------

    /// <summary>Adds counts. <paramref name="addToExisting"/>: counting the same item in two places adds up.</summary>
    public async Task<IReadOnlyList<CountOutcome>> AddAsync(IReadOnlyList<CountInput> inputs, bool addToExisting, CancellationToken ct = default)
    {
        var outcomes = new List<CountOutcome>();
        foreach (var input in inputs)
        {
            if (input.Count < 0 || input.Count > 100_000) { outcomes.Add(new(input.Upc, false, "", "Count must be between 0 and 100000.", null)); continue; }
            var found = await _lookup.LookupUpcAsync(input.Upc, ct).ConfigureAwait(false);
            if (found.Item is null) { outcomes.Add(new(input.Upc, false, "", "Not in eStream.", null)); continue; }
            var item = found.Item;
            if (item.Inactive) { outcomes.Add(new(input.Upc, false, item.Description, "The item is inactive.", null)); continue; }

            CountRow row;
            lock (_gate)
            {
                var i = _rows.FindIndex(r => r.Upc == item.Upc);
                if (i < 0 && _rows.Count >= MaxRows) { outcomes.Add(new(input.Upc, false, item.Description, "The count list is full.", null)); continue; }
                bool adding = i >= 0 && addToExisting;
                var count = adding ? _rows[i].Count + input.Count : input.Count;
                // Adding to an earlier count keeps the earliest time: that's when the snapshot started to age.
                row = new CountRow(item.Upc, item.Description, count, item.OnHand, item.UnitCost,
                    adding ? _rows[i].CountedAt ?? DateTime.Now : DateTime.Now,
                    adding ? _rows[i].SoldAtCount ?? item.Sold : item.Sold);
                if (i >= 0) _rows[i] = row; else _rows.Add(row);
            }
            outcomes.Add(new(input.Upc, true, item.Description, $"Counted {N(row.Count)} (system {N(row.SystemOnHand)}, {Signed(row.OverShort)})", row));
        }
        SaveDraft();
        Raise();
        return outcomes;
    }

    public void SetCount(long upc, decimal count)
    {
        lock (_gate)
        {
            var i = _rows.FindIndex(r => r.Upc == upc);
            if (i < 0 || count < 0 || count > 100_000) return;
            _rows[i] = _rows[i] with { Count = count };
        }
        SaveDraft();
        Raise();
    }

    public void Remove(long upc)
    {
        lock (_gate) _rows.RemoveAll(r => r.Upc == upc);
        SaveDraft();
        Raise();
    }

    public void Clear()
    {
        lock (_gate) _rows.Clear();
        SaveDraft();
        Raise();
    }

    /// <summary>Over/short against system on-hand, from the database right now. Changes nothing (F6.2).</summary>
    public async Task<IReadOnlyList<CountOutcome>> PreviewAsync(IReadOnlyList<CountInput> inputs, CancellationToken ct = default)
    {
        var list = new List<CountOutcome>();
        foreach (var input in inputs)
        {
            var found = await _lookup.LookupUpcAsync(input.Upc, ct).ConfigureAwait(false);
            if (found.Item is null) { list.Add(new(input.Upc, false, "", "Not in eStream.", null)); continue; }
            var r = new CountRow(found.Item.Upc, found.Item.Description, input.Count, found.Item.OnHand, found.Item.UnitCost);
            list.Add(new(input.Upc, !found.Item.Inactive, r.Description,
                found.Item.Inactive ? "The item is inactive." : $"System {N(r.SystemOnHand)}, counted {N(r.Count)}: {Signed(r.OverShort)}", r));
        }
        return list;
    }

    /// <summary>Refreshes system on-hand for every row (it may have changed since counting started).</summary>
    public async Task RefreshSystemAsync(CancellationToken ct = default)
    {
        foreach (var r in Rows)
        {
            var item = await _lookup.Repository.GetByBarcodeAsync(r.Upc, ct).ConfigureAwait(false);
            if (item is null) continue;
            lock (_gate)
            {
                var i = _rows.FindIndex(x => x.Upc == r.Upc);
                if (i >= 0) _rows[i] = _rows[i] with { SystemOnHand = item.OnHand, UnitCost = item.UnitCost };
            }
        }
        SaveDraft();
        Raise();
    }

    // --- engine operations ------------------------------------------------------

    /// <summary>
    /// eStream refuses to post a sheet whose counts add up to 0 ("net zero total item count", test 2 A6), and the post
    /// check doesn't catch it. So the app never makes one.
    /// </summary>
    public const string ZeroTotalReason =
        "eStream can't post a stock sheet whose counts add up to 0. To set items to 0 on hand, use Change… on the item card " +
        "(On hand) instead, or count them on a sheet together with other items.";

    /// <summary>"Check with eStream": the engine's own preview (-Check). Changes nothing.</summary>
    public Task<SheetRun> CheckAsync(CancellationToken ct = default)
    {
        var rows = Rows;
        if (rows.Count == 0) return Task.FromResult(new SheetRun(false, "There are no counts to check.", ""));
        return RunEngineAsync("Checking the counts", () => _executor.CheckAsync(CountsCsv.Write(rows), ct));
    }

    /// <summary>
    /// Stage 1: creates a stock sheet with these counts after the owner confirms. Uses the count list
    /// when <paramref name="rows"/> is null (the button), or Claude's rows (create_stock_sheet).
    /// </summary>
    /// <param name="notes">Shown first in the confirmation (e.g. receipt lines that were left out).</param>
    /// <param name="reactivate">Inactive items on <paramref name="rows"/> the owner said to turn back on first (receipts).</param>
    public async Task<SheetRun> CreateSheetAsync(IReadOnlyList<CountRow>? rows, string comment, CancellationToken ct = default,
        IReadOnlyList<string>? notes = null, IReadOnlyCollection<long>? reactivate = null)
    {
        rows ??= Rows;
        var run = await CreateSheetCoreAsync(rows, comment, ct, notes, reactivate ?? []).ConfigureAwait(false);
        var names = rows.DistinctBy(r => r.Upc).ToDictionary(r => r.Upc, r => r.Description);
        if (SheetHeadline.ForMake(run, rows.Count, u => names.GetValueOrDefault(u, ""), rows.Any(r => r.Note is not null)) is { } h)
        {
            try { SheetFinished?.Invoke(this, h); }
            catch (Exception ex) { _log?.Error("Showing the stock sheet result failed", ex); }
        }
        return run;
    }

    private async Task<SheetRun> CreateSheetCoreAsync(IReadOnlyList<CountRow> rows, string comment, CancellationToken ct,
        IReadOnlyList<string>? notes, IReadOnlyCollection<long> reactivate)
    {
        comment = (comment ?? "").Trim();
        if (comment.Length > 60) comment = comment[..60];
        if (rows.Count == 0) return new(false, "There are no counts.", "");
        if (rows.Sum(r => r.Count) == 0) return new(false, ZeroTotalReason, "");
        var csv = CountsCsv.Write(rows);
        var hash = CountsCsv.Hash(csv);
        StockSheetRecord? dup;
        lock (_gate) dup = _sheets.FirstOrDefault(s => s.CountsHash == hash && !s.Failed && !s.Gone);
        if (dup is not null)
            return new(false, $"These exact counts were already imported into sheet {dup.SheetId?.ToString() ?? "(number unknown)"} on {dup.Created:MMM d}. " +
                              "Imports add up in eStream, so the app won't import them again.", "");

        var timing = (await TimingCheckAsync(rows, ct).ConfigureAwait(false)).ToList();
        foreach (var t in timing) _log?.Warn("Before making a stock sheet: " + t);
        if (!await ConfirmCreate(rows, comment, [.. notes ?? [], .. timing]).ConfigureAwait(false))
            return new(false, "Cancelled. No stock sheet was made.", "") { Cancelled = true };

        if (reactivate.Count > 0) _log?.Info($"Making a stock sheet; turning {reactivate.Count} inactive item(s) back on first: {string.Join(", ", reactivate)}.");
        var run = await RunEngineAsync(reactivate.Count > 0 ? "Turning items back on, then making the stock sheet" : "Making the stock sheet",
            () => _executor.CreateSheetAsync(csv, comment, reactivate, ct)).ConfigureAwait(false);
        if (run.Reactivated.Count > 0)
        {
            _log?.Info($"Turned back on in eStream: {string.Join(", ", run.Reactivated)}.");
            try { await _lookup.Cache.SetInactiveAsync(run.Reactivated, inactive: false, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log?.Error("Updating the item cache after turning items back on failed", ex); }
        }
        if (run.NotReactivated.Count > 0) _log?.Warn($"NOT turned back on (left off the sheet): {string.Join(", ", run.NotReactivated)}.");
        if (!run.Ok && run.SheetId is null) return run;
        // Items that couldn't be turned back on aren't on the sheet: the record holds what is.
        if (run.NotReactivated.Count > 0)
        {
            rows = rows.Where(r => !run.NotReactivated.Contains(r.Upc)).ToList();
            csv = CountsCsv.Write(rows);
            hash = CountsCsv.Hash(csv);
        }

        var record = new StockSheetRecord
        {
            SheetId = run.SheetId,
            Created = DateTime.Now,
            Comment = comment,
            Rows = rows.Count,
            CountsHash = hash,
            CountsCsv = csv,
            IsMock = _executor.IsMock,
            LastOutput = Clip(run.Output),
            Failed = !run.Ok && run.SheetId is not null,
            Problem = !run.Ok && run.SheetId is not null ? run.Message : "",
        };
        lock (_gate) _sheets.Add(record);
        SaveRegistry();
        Raise();
        if (record.Failed)
        {
            _log?.Warn($"Stock sheet {record.SheetId} was made but is NOT right ({rows.Count} counts): {run.Message}");
            return run with { Ok = false, Message = WrongSheetMessage(record.SheetId!.Value, run.Message, rows) };
        }
        _log?.Info($"Stock sheet created: {record.SheetId?.ToString() ?? "number unknown"} ({rows.Count} items, mock={record.IsMock}).");
        return run.SheetId is null
            ? run with { Ok = false, MadeWithoutNumber = true, Message = "The sheet was made, but its number wasn't in the script output. Look it up in eStream, then use \"Enter number\" on the sheet." }
            : run;
    }

    // 12-digit barcodes: eStream's import dropped them until the store-PC script wrote them with a leading 0
    // (hand-off 6, 2026-12-10: sheet 10775 imported 732494000524). The check after the sheet still catches any miss.

    /// <summary>
    /// The owner's message for a sheet the script made but that doesn't match the counts. Names the missing items
    /// instead of the script's "732494000524 missing from sheet" text.
    /// </summary>
    internal static string WrongSheetMessage(int sheetId, string scriptMessage, IReadOnlyList<CountRow> rows)
    {
        var missing = System.Text.RegularExpressions.Regex.Matches(scriptMessage, @"(\d{6,}) missing from sheet")
            .Select(m => long.TryParse(m.Groups[1].Value, out var u) ? rows.FirstOrDefault(r => r.Upc == u)?.Description ?? m.Groups[1].Value : m.Groups[1].Value)
            .ToList();
        var why = missing.Count > 0 ? $"Missing: {string.Join(", ", missing)}." : "It doesn't match the counts.";
        return $"Sheet {sheetId} is wrong. DON'T post it. {why} Delete it in eStream (Inventory > Stock Sheets), then make it again.";
    }

    /// <summary>True when a sheet with exactly these counts was made (even if its number isn't known).</summary>
    public bool HasSheetFor(IReadOnlyList<CountRow> rows)
    {
        var hash = CountsCsv.Hash(CountsCsv.Write(rows));
        lock (_gate) return _sheets.Any(s => s.CountsHash == hash && !s.Failed && !s.Gone);
    }

    /// <summary>A sheet was taken off the app's list (sheet number): receipt rows on it can go on a new sheet.</summary>
    public event EventHandler<int>? SheetRemoved;

    /// <summary>
    /// Takes a sheet that was deleted in eStream off the app's list (Delete… on the Stock counts tab). Only a sheet
    /// marked Gone: the app never deletes anything in eStream itself. False when it isn't one.
    /// </summary>
    public bool RemoveGoneSheet(int sheetId)
    {
        List<StockSheetRecord> removed;
        lock (_gate)
        {
            var now = DateTime.Now;
            var gone = _sheets.Where(s => s.SheetId == sheetId && s.Gone && !s.Posted).ToList();
            if (gone.Count == 0) return false;
            _sheets.RemoveAll(gone.Contains);
            _removed.AddRange(gone.Select(g => g with { Removed = now }));
            removed = _removed.ToList();
        }
        _log?.Info($"Stock sheet {sheetId} (deleted in eStream) taken off the app's list by the owner.");
        SaveRegistry();
        if (_removedFile is not null) Save(_removedFile, removed);
        Raise();
        try { SheetRemoved?.Invoke(this, sheetId); }
        catch (Exception ex) { _log?.Error($"Freeing the receipt rows on sheet {sheetId} failed", ex); }
        return true;
    }

    /// <summary>For a sheet whose number the script didn't report: the owner types it from eStream.</summary>
    public string? SetSheetNumber(DateTime created, int sheetId)
    {
        if (_protectedSheets().Contains(sheetId)) return $"Sheet {sheetId} is protected (not ours). Check the number.";
        lock (_gate)
        {
            if (_sheets.Any(s => s.SheetId == sheetId)) return $"Sheet {sheetId} is already in the list.";
            var i = _sheets.FindIndex(s => s.Created == created && s.SheetId is null);
            if (i < 0) return "That sheet wasn't found.";
            _sheets[i] = _sheets[i] with { SheetId = sheetId };
        }
        SaveRegistry();
        Raise();
        return null;
    }

    /// <summary>Why a sheet can't be posted (S5/S6), or null.</summary>
    public string? PostBlockedReason(int? sheetId)
    {
        if (sheetId is not int id) return "The sheet number isn't known yet.";
        if (_protectedSheets().Contains(id)) return $"Sheet {id} is protected (not ours). It can't be posted from this app.";
        StockSheetRecord? s;
        lock (_gate) s = _sheets.FirstOrDefault(x => x.SheetId == id);
        if (s is null) return $"Sheet {id} wasn't made by this app, so it can't be posted here.";
        if (s.Posted) return s.PostedInEStream ? $"Sheet {id} is already posted (closed in eStream)." : $"Sheet {id} was already posted on {s.PostedTime:MMM d}.";
        if (s.Gone) return $"Sheet {id} isn't in eStream any more (it was deleted there).";
        if (s.Failed) return $"Sheet {id} isn't right ({s.Problem.TrimEnd('.')}). Don't post it: delete it in eStream.";
        if (s.CountsCsv is { Length: > 0 } csv && CountsCsv.Parse(csv).Rows is { Count: > 0 } lines && lines.Sum(l => l.Count) == 0)
            return ZeroTotalReason;
        if (s.IsMock != _executor.IsMock) return s.IsMock ? "This is a TEST sheet from the mock engine." : "This sheet was made with the real engine; switch back to PowerShell to post it.";
        return null;
    }

    /// <summary>
    /// Marks the app's unposted sheets that aren't in eStream any more, and those posted (closed) in eStream itself
    /// (read-only SQL). Errors are only logged: this is a convenience, never a reason to stop.
    /// </summary>
    public async Task CheckSheetsStillInEStreamAsync(CancellationToken ct = default)
    {
        if (_executor.IsMock) return;
        List<StockSheetRecord> ours;
        lock (_gate) ours = _sheets.Where(s => s.SheetId is not null && !s.Posted && !s.Gone && !s.IsMock).ToList();
        if (ours.Count == 0) return;
        IReadOnlyDictionary<int, bool> inEStream;
        try
        {
            // Just the app's own sheet numbers: quick, so a sheet deleted in eStream shows on the next tab switch.
            inEStream = await _lookup.Repository.GetStockSheetStatesAsync(ours.Select(s => s.SheetId!.Value).ToList(), ct).ConfigureAwait(false);
            // None found at all: make sure the table isn't simply empty or unreadable before calling them all deleted.
            if (inEStream.Count == 0
                && (await _lookup.Repository.GetStockSheetsAsync(includeClosed: true, ct).ConfigureAwait(false)).Count == 0) return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.Error("Checking the app's stock sheets in eStream failed", ex);
            return;
        }
        var gone = ours.Where(s => !inEStream.ContainsKey(s.SheetId!.Value)).Select(s => s.SheetId!.Value).ToHashSet();
        var closed = ours.Where(s => inEStream.TryGetValue(s.SheetId!.Value, out var c) && c).Select(s => s.SheetId!.Value).ToHashSet();
        if (gone.Count == 0 && closed.Count == 0) return;
        lock (_gate)
            for (int i = 0; i < _sheets.Count; i++)
            {
                if (_sheets[i].SheetId is not int id || _sheets[i].Posted) continue;
                if (gone.Contains(id)) _sheets[i] = _sheets[i] with { Gone = true };
                else if (closed.Contains(id)) _sheets[i] = _sheets[i] with { Posted = true, PostedInEStream = true };
            }
        if (gone.Count > 0) _log?.Info($"Stock sheets no longer in eStream (deleted there): {string.Join(", ", gone)}.");
        if (closed.Count > 0) _log?.Info($"Stock sheets posted in eStream itself (not from the app): {string.Join(", ", closed)}.");
        SaveRegistry();
        Raise();
    }

    /// <summary>
    /// True when every item on one of the app's sheets is a "ZZ TEST" record. Test sheets are deleted in eStream, not
    /// posted (hand-off 6: TEST sheet 10776 was posted by mistake).
    /// </summary>
    public async Task<bool> OnlyTestItemsAsync(int sheetId, CancellationToken ct = default)
    {
        StockSheetRecord? s;
        lock (_gate) s = _sheets.FirstOrDefault(x => x.SheetId == sheetId);
        if (s?.CountsCsv is not { Length: > 0 } csv) return false;
        var rows = CountsCsv.Parse(csv).Rows;
        if (rows.Count == 0) return false;
        foreach (var r in rows)
        {
            var item = (await _lookup.LookupUpcAsync(r.Upc, ct).ConfigureAwait(false)).Item;
            if (item is null || !item.Description.TrimStart().StartsWith("ZZ TEST", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    /// <summary>
    /// Turns one switched-off item back on in eStream (the owner said yes). The register has it ~3-5 minutes later
    /// (eStream Server copies Inventory.Inactive to Products). The item cache is updated straight away.
    /// </summary>
    public async Task<SheetRun> ReactivateAsync(long upc, string description, CancellationToken ct = default)
    {
        _log?.Info($"Turning {upc} {description.Trim()} back on in eStream (owner said yes).");
        var run = await RunEngineAsync($"Turning {description.Trim()} back on", () => _executor.ReactivateAsync(upc, ct)).ConfigureAwait(false);
        _log?.Info($"Turn back on {upc}: {(run.Reactivated.Contains(upc) ? "ON" : "NOT turned on")}. {run.Message}");
        if (run.Reactivated.Contains(upc))
        {
            try { await _lookup.Cache.SetInactiveAsync([upc], inactive: false, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log?.Error("Updating the item cache after turning an item back on failed", ex); }
        }
        return run;
    }

    /// <summary>POST step 1: the engine's dry run (shows what would change). Changes nothing.</summary>
    public async Task<SheetRun> PostDryRunAsync(int sheetId, CancellationToken ct = default)
    {
        await CheckSheetsStillInEStreamAsync(ct).ConfigureAwait(false);
        var blocked = PostBlockedReason(sheetId);
        if (blocked is not null) return new SheetRun(false, blocked, "");
        return await RunEngineAsync($"Checking sheet {sheetId} before posting", () => _executor.PostDryRunAsync(sheetId, ct)).ConfigureAwait(false);
    }

    /// <summary>
    /// POST step 2 (NO UNDO). Only from the owner's button, after <see cref="PostDryRunAsync"/> passed and the owner
    /// typed the sheet number: <paramref name="typedConfirmation"/> must equal it exactly.
    /// </summary>
    public async Task<SheetRun> PostAsync(int sheetId, string typedConfirmation, bool dryRunPassed)
    {
        static SheetRun Refused(int id, string why) => new(false, $"NOT POSTED: sheet {id} was not posted. {why}", "") { Post = PostOutcome.NotPosted };
        var blocked = PostBlockedReason(sheetId);
        if (blocked is not null) return Refused(sheetId, blocked);
        if (!dryRunPassed) return Refused(sheetId, "Run the post check first.");
        if (typedConfirmation.Trim() != sheetId.ToString(CultureInfo.InvariantCulture))
            return Refused(sheetId, "The typed number doesn't match the sheet number. Nothing was posted.");

        _log?.Warn($"POST of stock sheet {sheetId} confirmed by the owner (typed the number).");
        // Never cancelled half-way.
        var engine = await RunEngineAsync($"POSTING sheet {sheetId}", () => _executor.PostAsync(sheetId, CancellationToken.None)).ConfigureAwait(false);
        // eStream closes a sheet when it's posted: that, not the script's word, says whether it worked.
        bool? closed = _executor.IsMock ? engine.Ok : await SheetClosedAsync(sheetId).ConfigureAwait(false);
        var run = PostVerdict(sheetId, engine, closed);
        if (run.Post == PostOutcome.Posted)
        {
            lock (_gate)
            {
                var i = _sheets.FindIndex(s => s.SheetId == sheetId);
                if (i >= 0) _sheets[i] = _sheets[i] with { Posted = true, PostedTime = DateTime.Now, LastOutput = Clip(run.Output) };
            }
            SaveRegistry();
            Raise();
        }
        _log?.Info($"POST sheet {sheetId}: {run.Post} (script {(engine.Ok ? "ok" : "failed")}, closed in eStream: {closed?.ToString() ?? "unknown"}): {run.Message}");
        return run;
    }

    /// <summary>Closed in eStream's database (posted), open, or null when it can't be read or the sheet is gone.</summary>
    private async Task<bool?> SheetClosedAsync(int sheetId)
    {
        try
        {
            var sheets = await _lookup.Repository.GetStockSheetsAsync(includeClosed: true).ConfigureAwait(false);
            return sheets.FirstOrDefault(s => s.Id == sheetId)?.Closed;
        }
        catch (Exception ex)
        {
            _log?.Error($"Reading sheet {sheetId} after the post failed", ex);
            return null;
        }
    }

    /// <summary>
    /// The owner's plain answer after a POST: POSTED, NOT POSTED, or NOT SURE (check eStream before trying again).
    /// <paramref name="closed"/> is the sheet's state in eStream's database afterwards (null = couldn't read it).
    /// </summary>
    public static SheetRun PostVerdict(int sheetId, SheetRun engine, bool? closed)
    {
        var why = engine.Message.Trim();
        var (post, text) = (engine.Ok, closed) switch
        {
            (_, true) => (PostOutcome.Posted,
                $"POSTED: sheet {sheetId} is posted in eStream. On hand is updated for its items." +
                (engine.Ok ? "" : $" (The script reported a problem, but eStream shows the sheet posted: {why})")),
            (true, null) => (PostOutcome.Posted,
                $"POSTED: the script says sheet {sheetId} is posted (eStream's database couldn't be read to double-check it)."),
            (true, false) => (PostOutcome.Unsure,
                $"NOT SURE: the script says sheet {sheetId} posted, but eStream still shows it open. Check it in Stock Sheet Maintenance before trying again."),
            (false, false) => (PostOutcome.NotPosted,
                $"NOT POSTED: sheet {sheetId} is still open in eStream; on hand didn't change. {why}"),
            (false, null) => (PostOutcome.Unsure,
                $"NOT SURE: sheet {sheetId} may or may not be posted. Check it in Stock Sheet Maintenance before trying again. {why}"),
        };
        return engine with { Ok = post == PostOutcome.Posted, Message = text.Trim(), Post = post };
    }

    private async Task<SheetRun> RunEngineAsync(string what, Func<Task<SheetRun>> op)
    {
        var blocker = EngineBlocker();
        if (blocker is not null) return new(false, blocker, "");
        lock (_gate)
        {
            if (IsRunning) return new(false, "Another stock sheet operation is running.", "");
            IsRunning = true;
        }
        WorkStarted?.Invoke(this, what);
        try
        {
            return await op().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new(false, "Cancelled.", "");
        }
        catch (Exception ex)
        {
            _log?.Error(what + " failed", ex);
            return new(false, $"{what} failed: {ex.Message}", "");
        }
        finally
        {
            lock (_gate) IsRunning = false;
            WorkFinished?.Invoke(this, EventArgs.Empty);
            Raise();
        }
    }

    private void SaveDraft()
    {
        if (_draftFile is null) return;
        List<CountRow> copy;
        lock (_gate) copy = _rows.ToList();
        Save(_draftFile, copy);
    }

    private void SaveRegistry()
    {
        if (_registryFile is null) return;
        List<StockSheetRecord> copy;
        lock (_gate) copy = _sheets.ToList();
        Save(_registryFile, copy);
    }

    private void Save<T>(string path, T value)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(value));
            File.Move(tmp, path, overwrite: true);
        }
        catch (IOException ex) { _log?.Error("Saving " + Path.GetFileName(path) + " failed", ex); }
    }

    /// <summary>
    /// Sheets saved by v0.1.7 and older before failed sheets were recognised: New-EsStockSheet.ps1 prints
    /// "PROBLEM on sheet N: ..." when the sheet doesn't match the counts (test 3, sheet 10763).
    /// </summary>
    internal static StockSheetRecord MarkIfFailed(StockSheetRecord s)
    {
        if (s.Failed || s.Posted) return s;
        var line = s.LastOutput.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("PROBLEM on sheet", StringComparison.OrdinalIgnoreCase));
        return line is null ? s : s with { Failed = true, Problem = line };
    }

    private static T? Load<T>(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : default; }
        catch (Exception ex) when (ex is IOException or JsonException) { return default; }
    }

    private void Raise() => Changed?.Invoke(this, EventArgs.Empty);
    private static string Clip(string s) => s.Length <= 4000 ? s : s[^4000..];
    internal static string N(decimal v) => v.ToString("0.##", CultureInfo.InvariantCulture);
    internal static string Signed(decimal v) => v == 0 ? "no change" : v > 0 ? $"over {N(v)}" : $"short {N(-v)}";
}
