using System.Globalization;
using System.Text;
using EstreamAssistant.Core.Data;
using EstreamAssistant.Core.Logging;
using EstreamAssistant.Core.Models;
using EstreamAssistant.Core.Reports;

namespace EstreamAssistant.Core.Sharing;

/// <summary>What one export wrote.</summary>
public sealed record MuseShareResult(string Folder, IReadOnlyList<string> Written, IReadOnlyList<string> Failed, DateTime When)
{
    public string Describe() => Failed.Count == 0
        ? $"Updated {Written.Count} files in {Folder} at {When:h:mm tt}."
        : $"Updated {Written.Count} files in {Folder} at {When:h:mm tt}; couldn't make: {string.Join(", ", Failed)}.";
}

/// <summary>
/// Writes read-only snapshots of the store's data (item list and the Reports tab's store reports) as CSV files to a
/// shared folder, e.g. a OneDrive folder that Meta Muse reads. Nothing here changes eStream, and nothing is read
/// back from the folder: Muse can look, but every change still goes through this app.
/// </summary>
public sealed class MuseShare
{
    public const string ReadmeFile = "README.txt";

    private readonly ReportService _reports;
    private readonly ItemLookupService _lookup;
    private readonly Func<string> _folder;
    private readonly AppLog? _log;
    private readonly SemaphoreSlim _busy = new(1, 1);

    public MuseShare(ReportService reports, ItemLookupService lookup, Func<string> folder, AppLog? log = null)
    {
        _reports = reports;
        _lookup = lookup;
        _folder = folder;
        _log = log;
    }

    public MuseShareResult? Last { get; private set; }

    /// <summary>The share folder with %VARIABLES% expanded, or null when sharing is off (empty setting).</summary>
    public static string? Resolve(string setting) =>
        string.IsNullOrWhiteSpace(setting) ? null : Path.GetFullPath(Environment.ExpandEnvironmentVariables(setting.Trim()));

    /// <summary>
    /// Why an export can't run now, or null when it can. The folder's parent must already exist (e.g. the OneDrive
    /// "Muse Share" folder), so a mistyped path or a PC without OneDrive doesn't grow a stray folder.
    /// </summary>
    public static string? Blocker(string setting)
    {
        var folder = Resolve(setting);
        if (folder is null) return "Sharing with Muse is off (no folder set).";
        if (Directory.Exists(folder)) return null;
        var parent = Path.GetDirectoryName(folder);
        return parent is not null && Directory.Exists(parent) ? null : $"The folder {parent} doesn't exist on this PC.";
    }

    /// <summary>The files and what each one holds (also written to README.txt for Muse).</summary>
    private IEnumerable<(string File, string About, Func<CancellationToken, Task<Report>> Make)> Exports() =>
    [
        ("items.csv", "Every active item: UPC, description, department, category, price, unit cost, gross margin %, on hand and units sold.", ItemsAsync),
        ("stock-value-by-category.csv", "Stock on hand by category, valued at cost and at retail.", ct => _reports.StockValueAsync(ct)),
        ("negative-stock.csv", "Items whose on hand is below 0 (usually sold but never received).", ct => Stock(StockFilter.Negative, ct)),
        ("zero-stock.csv", "Items with exactly 0 on hand.", ct => Stock(StockFilter.Zero, ct)),
        ("below-minimum.csv", "Items with a minimum set whose on hand is below it (candidates to reorder).", ct => Stock(StockFilter.BelowMin, ct)),
        ("above-max.csv", "Items with a re-order max set whose on hand is above it (overstocked).", ct => Stock(StockFilter.AboveMax, ct)),
        ("margin-problems.csv", "Items priced below cost, at cost, with no cost or price, or below their category's target margin.", async ct => (await _reports.MarginsAsync(true, ct).ConfigureAwait(false)).Report),
        ("vendors.csv", "Vendors (suppliers) and how many items each has.", ct => _reports.VendorListAsync(ct)),
        ("specials.csv", "Special (sale) events with their dates and item counts.", ct => _reports.SpecialsListAsync(ct)),
        ("mix-and-match.csv", "Mix and match groups (multi-buy deals) with their price and item counts.", ct => _reports.MixMatchListAsync(ct)),
        ("price-batches.csv", "eStream price batches (pending and applied price changes).", ct => _reports.BatchListAsync(ct)),
        ("stock-sheets.csv", "Open stock count sheets.", async ct => (await _reports.SheetListAsync(false, ct).ConfigureAwait(false)).Report),
    ];

    private async Task<Report> Stock(StockFilter f, CancellationToken ct) =>
        (await _reports.StockAsync(f, false, ct).ConfigureAwait(false)).Report;

    /// <summary>
    /// Writes every file. Each file is written whole and then swapped in, so OneDrive never uploads half a file.
    /// Returns null when another export is still running or sharing is off.
    /// </summary>
    public async Task<MuseShareResult?> ExportAsync(CancellationToken ct = default)
    {
        var setting = _folder();
        if (Blocker(setting) is { } why) { _log?.Info("Muse share: " + why); return null; }
        if (!await _busy.WaitAsync(0, ct).ConfigureAwait(false)) return null;
        try
        {
            var folder = Resolve(setting)!;
            Directory.CreateDirectory(folder);
            var written = new List<string>();
            var failed = new List<string>();
            var about = new List<(string File, string About, Report? Report)>();
            using (_reports.Quietly())
            {
                foreach (var (file, text, make) in Exports())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var report = await make(ct).ConfigureAwait(false);
                        WriteFile(Path.Combine(folder, file), report.ToCsv());
                        written.Add(file);
                        about.Add((file, text, report));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        failed.Add(file);
                        about.Add((file, text, null));
                        _log?.Warn($"Muse share: couldn't make {file}: {ex.Message}");
                    }
                }
            }
            var when = DateTime.Now;
            WriteFile(Path.Combine(folder, ReadmeFile), Readme(about, when));
            Last = new MuseShareResult(folder, written, failed, when);
            _log?.Info("Muse share: " + Last.Describe());
            return Last;
        }
        finally
        {
            _busy.Release();
        }
    }

    /// <summary>Runs <see cref="ExportAsync"/> now-ish and then every <paramref name="every"/> until cancelled.</summary>
    public async Task RunAsync(TimeSpan firstDelay, Func<TimeSpan> every, CancellationToken ct)
    {
        try
        {
            await Task.Delay(firstDelay, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                try { await ExportAsync(ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _log?.Error("Muse share failed", ex); }
                var wait = every();
                await Task.Delay(wait > TimeSpan.Zero ? wait : TimeSpan.FromHours(1), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<Report> ItemsAsync(CancellationToken ct)
    {
        var facts = await _lookup.Repository.GetItemFactsAsync(ct).ConfigureAwait(false);
        var cats = (await _lookup.Repository.GetCategoriesAsync(ct).ConfigureAwait(false)).ToDictionary(c => c.Id);
        var rows = facts
            .Select(f => (F: f, Name: _lookup.Cache.Get(f.Upc)?.Description ?? "", Cat: cats.GetValueOrDefault(f.CategoryId)))
            .OrderBy(x => x.Cat?.DeptName ?? "~", StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Cat?.Name ?? "~", StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => new object?[]
            {
                x.F.Upc, x.Name, x.Cat?.DeptName ?? "", x.Cat?.Name ?? "", x.F.Price, (decimal)x.F.For,
                x.F.UnitCost, x.F.GmPct, x.F.OnHand, x.F.Sold,
            })
            .ToList();
        return new Report
        {
            Kind = ReportKind.Items,
            Title = "Items",
            Summary = $"{rows.Count} active items",
            Columns =
            [
                new("UPC", ReportColumnKind.Upc), new("Description"), new("Department"), new("Category"),
                new("Price", ReportColumnKind.Money), new("For", ReportColumnKind.Number), new("Unit cost", ReportColumnKind.Money),
                new("GM%", ReportColumnKind.Number), new("On hand", ReportColumnKind.Number), new("Sold", ReportColumnKind.Number),
            ],
            Rows = rows,
        };
    }

    internal static string Readme(IEnumerable<(string File, string About, Report? Report)> files, DateTime when)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append("eStream Assistant: store data for Muse\r\n");
        sb.Append("=======================================\r\n\r\n");
        sb.Append("Last updated: ").Append(when.ToString("yyyy-MM-dd HH:mm", inv)).Append(" (store PC time)\r\n\r\n");
        sb.Append("eStream Assistant writes these files from the store's eStream System 5 database and replaces them on a\r\n");
        sb.Append("schedule. They are read-only copies: editing them changes nothing in eStream. Make changes (prices,\r\n");
        sb.Append("costs, stock counts) in eStream Assistant on the store PC.\r\n\r\n");
        sb.Append("Notes for reading the files:\r\n");
        sb.Append("- Money is in Canadian dollars. \"Price\" is the shelf price for \"For\" units (Price 5.00, For 2 = 2 for $5).\r\n");
        sb.Append("- UPC is the item's barcode number; short numbers are PLUs (produce, bulk).\r\n");
        sb.Append("- GM% is gross margin: (unit price - unit cost) / unit price x 100.\r\n");
        sb.Append("- \"Sold\" is units sold as eStream counts them.\r\n");
        sb.Append("- Stock numbers are only as good as eStream's on hand and costs.\r\n\r\n");
        sb.Append("Files:\r\n");
        foreach (var (file, about, report) in files)
        {
            sb.Append("\r\n").Append(file).Append("\r\n  ").Append(about).Append("\r\n");
            if (report is null) { sb.Append("  (Not updated this time: it couldn't be made.)\r\n"); continue; }
            if (report.Summary.Length > 0) sb.Append("  Now: ").Append(report.Summary).Append("\r\n");
            foreach (var n in report.Notes) sb.Append("  Note: ").Append(n).Append("\r\n");
        }
        return sb.ToString();
    }

    private static void WriteFile(string path, string text)
    {
        var tmp = path + ".tmp";
        // UTF-8 with a BOM so Excel shows accents and the dollar formatting right.
        File.WriteAllText(tmp, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        File.Move(tmp, path, overwrite: true);
    }
}
