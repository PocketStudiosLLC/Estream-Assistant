using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using EstreamAssistant.Core.Changes;
using EstreamAssistant.Core.Data;
using EstreamAssistant.Core.Logging;

namespace EstreamAssistant.Core.Counts;

/// <summary>
/// Dev stand-in: TEST sheets numbered from 90001 that never touch eStream. A mock POST sets the
/// MOCK sample data's on-hand to the counts (items not on the sheet are left alone, as in eStream).
/// </summary>
public sealed class MockStockSheetExecutor(IItemRepository repo) : IStockSheetExecutor
{
    private readonly Dictionary<int, string> _sheets = [];
    private int _next = 90001;

    public bool IsMock => true;
    public TimeSpan Delay { get; init; } = TimeSpan.FromSeconds(1.5);

    public async Task<SheetRun> CheckAsync(string countsCsv, CancellationToken ct)
    {
        await Task.Delay(Delay, ct).ConfigureAwait(false);
        var summary = await SummaryAsync(countsCsv, ct).ConfigureAwait(false);
        return new(true, "Check OK (simulated).", summary);
    }

    public async Task<SheetRun> CreateSheetAsync(string countsCsv, string comment, CancellationToken ct)
    {
        await Task.Delay(Delay * 2, ct).ConfigureAwait(false);
        int id;
        lock (_sheets) { id = _next++; _sheets[id] = countsCsv; }
        return new(true, $"Made TEST stock sheet {id} (simulated).",
            $"Created stock sheet {id} ({comment}).\nImported {countsCsv.Split('\n').Length - 2} lines (simulated).", id);
    }

    /// <summary>Mock -Reactivate: the sample item is switched back on, then the sheet is made.</summary>
    public async Task<SheetRun> CreateSheetAsync(string countsCsv, string comment, IReadOnlyCollection<long> reactivate, CancellationToken ct)
    {
        var back = new List<long>();
        foreach (var upc in reactivate)
        {
            var item = await repo.GetByBarcodeAsync(upc, ct).ConfigureAwait(false);
            if (item is null || repo is not MockItemRepository mock) continue;
            mock.SimulateEngineSave(item with { Inactive = false, LastUpdated = DateTime.Now });
            back.Add(upc);
        }
        var notBack = reactivate.Except(back).ToList();
        var csv = notBack.Count == 0 ? countsCsv
            : CountsCsv.Write(CountsCsv.Parse(countsCsv).Rows.Where(r => !notBack.Contains(long.Parse(r.Upc, CultureInfo.InvariantCulture)))
                .Select(r => new CountRow(long.Parse(r.Upc, CultureInfo.InvariantCulture), "", r.Count, 0, 0)));
        var run = await CreateSheetAsync(csv, comment, ct).ConfigureAwait(false);
        return run with { Reactivated = back, NotReactivated = notBack };
    }

    /// <summary>Mock Set-EsItemActive: the sample item is switched back on.</summary>
    public async Task<SheetRun> ReactivateAsync(long upc, CancellationToken ct)
    {
        await Task.Delay(Delay, ct).ConfigureAwait(false);
        var item = await repo.GetByBarcodeAsync(upc, ct).ConfigureAwait(false);
        if (item is null) return new(false, $"RESULT Skipped {upc} - not in Inventory (simulated)", "");
        if (!item.Inactive) return new(true, $"RESULT Skipped {upc} {item.Description} - already active (simulated)", "") { Reactivated = [upc] };
        if (repo is MockItemRepository mock) mock.SimulateEngineSave(item with { Inactive = false, LastUpdated = DateTime.Now });
        return new(true, $"RESULT Activated {upc} {item.Description} (simulated)", "") { Reactivated = [upc] };
    }

    public async Task<SheetRun> PostDryRunAsync(int sheetId, CancellationToken ct)
    {
        await Task.Delay(Delay, ct).ConfigureAwait(false);
        string? csv;
        lock (_sheets) csv = _sheets.GetValueOrDefault(sheetId);
        if (csv is null) return new(false, $"Sheet {sheetId} isn't open in the mock engine (it forgets sheets when the app restarts).", "");
        return new(true, "Post check OK (simulated). Nothing was posted.", await SummaryAsync(csv, ct).ConfigureAwait(false));
    }

    public async Task<SheetRun> PostAsync(int sheetId, CancellationToken ct)
    {
        await Task.Delay(Delay * 2, ct).ConfigureAwait(false);
        string? csv;
        lock (_sheets) csv = _sheets.GetValueOrDefault(sheetId);
        if (csv is null) return new(false, $"Sheet {sheetId} isn't open in the mock engine.", "");
        var (rows, _) = CountsCsv.Parse(csv);
        foreach (var r in rows)
        {
            var item = await repo.GetByBarcodeAsync(long.Parse(r.Upc, CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
            if (item is not null && repo is MockItemRepository mock) mock.SimulateEngineSave(item with { OnHand = r.Count, LastUpdated = DateTime.Now });
        }
        lock (_sheets) _sheets.Remove(sheetId);
        return new(true, $"TEST sheet {sheetId} posted (simulated): on-hand set for {rows.Count} items.", "Posted (simulated).", sheetId);
    }

    private async Task<string> SummaryAsync(string csv, CancellationToken ct)
    {
        var (rows, _) = CountsCsv.Parse(csv);
        var sb = new StringBuilder();
        foreach (var r in rows)
        {
            var item = await repo.GetByBarcodeAsync(long.Parse(r.Upc, CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
            if (item is null) { sb.AppendLine($"{r.Upc}: not found"); continue; }
            sb.AppendLine($"{item.Description}: system {StockCounts.N(item.OnHand)}, counted {StockCounts.N(r.Count)} ({StockCounts.Signed(r.Count - item.OnHand)})");
        }
        return sb.ToString();
    }
}

/// <summary>
/// The real engine's stock sheet scripts:
///   New-EsStockSheet.ps1 -Path &lt;csv&gt; [-Comment x] [-Check]   exit 0/1/2, last line RESULT: {...,"id":&lt;sheet&gt;,"kind":"StockSheet"}
///   Publish-EsStockSheet.ps1 -SheetId N [-DryRun]             no RESULT line yet: "POSTED OK" / "DRY RUN: ... ready to post"
///                                                             (it exits 0 even on "POSTED BUT CHECK", see ToPublishRun)
/// Counts CSVs go to the app's runs folder, not Inbox\Counts (Invoke-EsCountCsv.ps1 would import those).
/// </summary>
public sealed partial class PowerShellStockSheetExecutor(string engineFolder, string runsFolder, AppLog? log = null) : IStockSheetExecutor
{
    public bool IsMock => false;
    public TimeSpan CheckTimeout { get; init; } = TimeSpan.FromMinutes(3);
    public TimeSpan CreateTimeout { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan PostTimeout { get; init; } = TimeSpan.FromMinutes(5);

    private const string NewSheet = "New-EsStockSheet.ps1";
    private const string Publish = "Publish-EsStockSheet.ps1";

    public async Task<SheetRun> CheckAsync(string countsCsv, CancellationToken ct)
    {
        var path = await WriteCsvAsync(countsCsv, ct).ConfigureAwait(false);
        return await RunAsync(NewSheet, ["-Path", path, "-Check"], CheckTimeout, ct, "Check").ConfigureAwait(false);
    }

    public async Task<SheetRun> CreateSheetAsync(string countsCsv, string comment, CancellationToken ct)
    {
        var path = await WriteCsvAsync(countsCsv, ct).ConfigureAwait(false);
        List<string> args = ["-Path", path];
        if (comment.Length > 0) { args.Add("-Comment"); args.Add(comment); }
        // Not cancellable once started: a half-made sheet is worse than waiting.
        return await RunAsync(NewSheet, args, CreateTimeout, CancellationToken.None, "Making the sheet", wantsId: true).ConfigureAwait(false);
    }

    /// <summary>
    /// New-EsStockSheet.ps1 -Reactivate (inactive-report 5d, 2026-12-19): before the sheet it runs Set-EsItemActive.ps1 for
    /// each inactive item ("Reactivate: RESULT Activated &lt;upc&gt; ..."); anything not Activated is left off the sheet.
    /// ~11-23 s per item, so the timeout grows with the list.
    /// </summary>
    public async Task<SheetRun> CreateSheetAsync(string countsCsv, string comment, IReadOnlyCollection<long> reactivate, CancellationToken ct)
    {
        if (reactivate.Count == 0) return await CreateSheetAsync(countsCsv, comment, ct).ConfigureAwait(false);
        var path = await WriteCsvAsync(countsCsv, ct).ConfigureAwait(false);
        List<string> args = ["-Path", path, "-Reactivate"];
        if (comment.Length > 0) { args.Add("-Comment"); args.Add(comment); }
        var run = await RunAsync(NewSheet, args, CreateTimeout + TimeSpan.FromSeconds(60) * reactivate.Count, CancellationToken.None,
            "Making the sheet", wantsId: true).ConfigureAwait(false);
        var back = Reactivated(run.Output, reactivate);
        return run with { Reactivated = back, NotReactivated = reactivate.Except(back).ToList() };
    }

    /// <summary>
    /// The items the output says were turned back on: "RESULT Activated &lt;upc&gt; ..." (Set-EsItemActive's line, as
    /// New-EsStockSheet passes it on), or "Skipped &lt;upc&gt; ... already active". A 12-digit UPC may carry a leading 0.
    /// </summary>
    public static IReadOnlyList<long> Reactivated(string output, IEnumerable<long> asked)
    {
        var on = new HashSet<long>();
        foreach (Match m in ActivatedPattern().Matches(output))
            if (long.TryParse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var u)) on.Add(u);
        return asked.Where(on.Contains).ToList();
    }

    [GeneratedRegex(@"RESULT\s+(?:Activated\s+0*(\d{4,14})\b|Skipped\s+0*(\d{4,14})\b[^\r\n]*already active)", RegexOptions.IgnoreCase)]
    private static partial Regex ActivatedPattern();

    public TimeSpan ReactivateTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Set-EsItemActive.ps1 -Upc X (inactive-report 5a, OCR fix hand-off 10 1B): last line
    /// "RESULT Activated|Skipped|DryRun|Unverified|Failed &lt;upc&gt; &lt;desc&gt; - &lt;msg&gt;", exit 0 Activated/Skipped/DryRun.
    /// Not cancellable once started (it presses Reactivate in eStream).
    /// </summary>
    public async Task<SheetRun> ReactivateAsync(long upc, CancellationToken ct)
    {
        var run = await EngineScripts.RunAsync(engineFolder, "Set-EsItemActive.ps1", ["-Upc", upc.ToString(CultureInfo.InvariantCulture)],
            ReactivateTimeout, CancellationToken.None, log).ConfigureAwait(false);
        return ToReactivateRun(run, upc);
    }

    internal static SheetRun ToReactivateRun(ScriptRun run, long upc)
    {
        if (run.Exit == -1 && !run.TimedOut) return new(false, run.Output, "");
        if (run.TimedOut) return new(false, "Turning the item back on took too long and was stopped. Check eStream's Item List (click Active Items).", run.Output);
        var result = run.Output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("RESULT ", StringComparison.OrdinalIgnoreCase));
        var on = Reactivated(run.Output, [upc]);
        var text = result is null ? ScriptRunner.LastLine(run.Output) : result["RESULT ".Length..].Trim();
        return on.Count > 0
            ? new(true, text, run.Output) { Reactivated = on }
            : new(false, $"Not turned back on: {text}", run.Output) { NotReactivated = [upc] };
    }

    public async Task<SheetRun> PostDryRunAsync(int sheetId, CancellationToken ct)
    {
        var run = await EngineScripts.RunAsync(engineFolder, Publish, ["-SheetId", sheetId.ToString(CultureInfo.InvariantCulture), "-DryRun"],
            PostTimeout, ct, log).ConfigureAwait(false);
        return ToPublishRun(run, dryRun: true);
    }

    public async Task<SheetRun> PostAsync(int sheetId, CancellationToken ct)
    {
        var run = await EngineScripts.RunAsync(engineFolder, Publish, ["-SheetId", sheetId.ToString(CultureInfo.InvariantCulture)],
            PostTimeout, CancellationToken.None, log).ConfigureAwait(false);
        return ToPublishRun(run, dryRun: false);
    }

    /// <summary>eStream's message for a sheet whose counts add up to 0: it refuses to post it.</summary>
    public const string NetZeroMessage = "net zero total item count";

    /// <summary>
    /// Publish-EsStockSheet.ps1 has no RESULT line, and test 2 (A6) showed it exits 0 even when eStream refused the post
    /// ("POSTED BUT CHECK: ... sheet is not marked closed"). So exit 0 is not enough: a real post must print "POSTED OK",
    /// a dry run "DRY RUN: ... ready to post". A RESULT line, if a later script version writes one, wins.
    /// </summary>
    internal static SheetRun ToPublishRun(ScriptRun run, bool dryRun)
    {
        var what = dryRun ? "Post check" : "POST";
        var basic = ToSheetRun(run, what, wantsId: false);
        if (!basic.Ok || run.Result is not null) return basic;
        var output = run.Output;
        if (output.Contains(NetZeroMessage, StringComparison.OrdinalIgnoreCase))
            return new(false, "eStream won't post this sheet: its counts add up to 0 (\"You cannot post a Stock Sheet with a net zero total item count\"). " +
                "Nothing was posted. To set items to 0, change On hand on the item card instead, and delete this sheet in eStream.", output);
        var marker = dryRun ? "DRY RUN:" : "POSTED OK";
        var line = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(marker, StringComparison.OrdinalIgnoreCase));
        if (line is not null) return new(true, line, output);
        var check = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("POSTED BUT CHECK", StringComparison.OrdinalIgnoreCase));
        return new(false, check is not null
            ? $"{what}: eStream didn't post it as expected. {check} Check the sheet in eStream."
            : $"{what}: the script finished but didn't say \"{marker}\", so it may not have worked. Check the sheet in eStream. {ScriptRunner.LastLine(output)}".Trim(), output);
    }

    [GeneratedRegex(@"(?:stock\s*)?sheet\s*(?:id|no\.?|number|#)?\s*[:=#]?\s*(\d{3,7})", RegexOptions.IgnoreCase)]
    private static partial Regex SheetIdPattern();

    /// <summary>
    /// The new sheet number: the RESULT line's id; for an older script without one, the LAST sheet number in the
    /// text (e.g. "Created stock sheet 10812").
    /// </summary>
    public static int? ParseSheetId(string output)
    {
        if (ScriptResult.Parse(output) is { } r) return r.DryRun ? null : r.Id;
        var matches = SheetIdPattern().Matches(output);
        return matches.Count == 0 ? null : int.Parse(matches[^1].Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private async Task<string> WriteCsvAsync(string csv, CancellationToken ct)
    {
        Directory.CreateDirectory(runsFolder);
        var path = Path.Combine(runsFolder, $"counts_{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        await File.WriteAllBytesAsync(path, ChangesCsv.Encode(csv), ct).ConfigureAwait(false);
        return path;
    }

    private async Task<SheetRun> RunAsync(string script, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, string what, bool wantsId = false)
    {
        var run = await EngineScripts.RunAsync(engineFolder, script, args, timeout, ct, log).ConfigureAwait(false);
        return ToSheetRun(run, what, wantsId);
    }

    /// <summary>Exit 0 = OK (and RESULT ok, when the script writes one), 2 = refused before touching eStream.</summary>
    internal static SheetRun ToSheetRun(ScriptRun run, string what, bool wantsId)
    {
        int? id = wantsId ? (run.Result is { } r ? (r.DryRun ? null : r.Id) : ParseSheetId(run.Output)) : null;
        if (run.Exit == -1 && !run.TimedOut) return new(false, run.Output, "");
        if (run.TimedOut) return new(false, $"{what} took too long and was stopped. Check the eStream screen.", run.Output, id);
        bool ok = run.Exit == 0 && run.Result is not { Ok: false };
        var detail = run.Result?.Message is { Length: > 0 } m ? m : ScriptRunner.LastLine(run.Output);
        if (ok) return new(true, run.Result?.Message is { Length: > 0 } msg ? msg.TrimEnd('.') + "." : $"{what} finished.", run.Output, id);
        return new(false, run.Refused ? $"{what} was refused: {detail}" : $"{what} failed (exit code {run.Exit}). {detail}", run.Output, id);
    }
}
