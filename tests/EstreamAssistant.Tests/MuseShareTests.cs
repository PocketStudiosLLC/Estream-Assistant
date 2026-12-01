using EstreamAssistant.Core.Data;
using EstreamAssistant.Core.Models;
using EstreamAssistant.Core.Reports;
using EstreamAssistant.Core.Sharing;

namespace EstreamAssistant.Tests;

/// <summary>The read-only CSV snapshots written to the shared OneDrive folder for Meta Muse.</summary>
public sealed class MuseShareTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly ItemLookupService _lookup;
    private readonly ReportService _reports;

    public MuseShareTests()
    {
        _lookup = new ItemLookupService(new MockItemRepository { Delay = TimeSpan.Zero }, new NameCache(Path.Combine(_dir.Path, "n.json")));
        _reports = new ReportService(_lookup, () => []);
    }

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Export_writes_every_file_and_a_readme()
    {
        await _lookup.Cache.RefreshAsync(_lookup.Repository);
        var folder = Path.Combine(_dir.Path, "Muse Share", "EstreamAssistant");
        Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
        var share = new MuseShare(_reports, _lookup, () => folder);

        var r = await share.ExportAsync();

        Assert.NotNull(r);
        Assert.Empty(r.Failed);
        foreach (var f in new[] { "items.csv", "stock-value-by-category.csv", "negative-stock.csv", "margin-problems.csv", "vendors.csv", MuseShare.ReadmeFile })
            Assert.True(File.Exists(Path.Combine(folder, f)), f);
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));

        var items = File.ReadAllLines(Path.Combine(folder, "items.csv"));
        Assert.StartsWith("UPC,Description,Department,Category,Price", items[0]);
        Assert.True(items.Length > 1);
        var readme = File.ReadAllText(Path.Combine(folder, MuseShare.ReadmeFile));
        Assert.Contains("items.csv", readme);
        Assert.Contains("read-only", readme);
    }

    [Fact]
    public async Task Export_does_not_change_the_reports_tab()
    {
        var shown = await _reports.VendorListAsync();
        var folder = Path.Combine(_dir.Path, "share");
        await new MuseShare(_reports, _lookup, () => folder).ExportAsync();
        Assert.Same(shown, _reports.Current);
    }

    [Fact]
    public async Task Export_is_off_when_the_folder_is_empty_or_its_parent_is_missing()
    {
        Assert.Null(await new MuseShare(_reports, _lookup, () => "").ExportAsync());
        var missing = Path.Combine(_dir.Path, "no such parent", "EstreamAssistant");
        Assert.Null(await new MuseShare(_reports, _lookup, () => missing).ExportAsync());
        Assert.False(Directory.Exists(missing));
        Assert.NotNull(MuseShare.Blocker(missing));
    }
}
