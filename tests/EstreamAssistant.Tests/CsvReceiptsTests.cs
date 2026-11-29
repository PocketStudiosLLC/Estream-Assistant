using EstreamAssistant.Core.Data;
using EstreamAssistant.Core.Models;
using EstreamAssistant.Core.Receipts;

namespace EstreamAssistant.Tests;

/// <summary>CSV receipts and price lists (the owner's examples in csvs/, cut down).</summary>
public class CsvReceiptsTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private const string LineItems =
        """
        receipt_date,vendor,document_number,line_no,item_code,description,quantity,unit_price,line_total,tax_flag,receipt_total
        2026-10-27,Costco Wholesale Courtenay #1092,004731,1,312787,DIET PEPSI,,,17.99,G,3506.74
        2026-10-27,Costco Wholesale Courtenay #1092,004731,2,,DEPOSIT CL,,,3.20,,3506.74
        2026-10-27,Costco Wholesale Courtenay #1092,004731,3,1266459,LESLEY STOWE,,,12.99,,3506.74
        2026-10-27,Costco Wholesale Courtenay #1092,004731,4,1266459,DISCOUNT,,,-3.00,,3506.74
        2026-10-27,Costco Wholesale Courtenay #1092,004731,5,6988,DIANAS PEACH,3,12.99,38.97,,3506.74
        2026-11-07,Real Canadian Superstore,175438,1,05980075023,AFTER EIGHT,3,5.00,15.00,GMRJ,279.10
        2026-11-07,Real Canadian Superstore,175438,2,05980074859,NSTL AFTER EIGHT,,,,GMRJ,279.10
        2026-11-07,Real Canadian Superstore,175438,3,06038302788,CANADA WINE GUMS,6,2.78,16.68,GMRJ,279.10
        2026-11-07,Real Canadian Superstore,175438,4,,GST,,,0.60,,279.10
        2026-11-17,Steiner Bakery,208749,1,70,24 oz white bread,1,,6.25,,69.35
        2026-11-17,Steiner Bakery,208749,3,19,"chocolate dip, sprinkles, coconut donut",4,3.00,12.00,,69.35
        2026-11-19,BDL (Brewers Distributor Ltd),16360830,1,1142063,UPC 082488141000 - BECKS 500ML 500C CAN (piece count 1),24,,,,
        """;

    private const string LdbList =
        """
        effective_date,vendor,change_type,category,listing_code,sku,upc,brand_name,container_size,old_price,new_price,diff
        2026-12-27,BC LDB Wholesale,Increase,Spirits - Whisky,G,893,48415000307,J.P. WISER'S DELUXE,.750,19.95,21.95,2.00
        2026-12-27,BC LDB Wholesale,Increase,Beer - Domestic - BC,XPPD,619874,,SIPS PACIFIC WEST CARIBOO GENU,8 x .355,10.49,10.72,0.23
        2026-12-27,BC LDB Wholesale,Decrease,Spirits - Whisky,G,34637,80686816126,CANADIAN CLUB - PREMIUM,1.750,41.69,40.93,-0.76
        """;

    [Fact]
    public void A_line_items_file_is_split_into_its_receipts()
    {
        var r = CsvReceipts.Read(LineItems, "lines.csv");
        Assert.Null(r.Problem);
        Assert.Equal(["Costco", "Superstore", "Steiner Bakery", "BDL"], r.Documents.Select(d => d.Store));
        Assert.All(r.Documents, d => Assert.Equal(CsvDocumentKind.Receipt, d.Kind));

        var costco = r.Documents[0];
        Assert.Equal(new DateOnly(2026, 10, 27), costco.Date);
        Assert.Equal("004731", costco.Number);
        Assert.Equal("lines.csv: Costco #004731", costco.Source);
        Assert.Equal(3506.74m, costco.Total);
        // Deposit and discount rows aren't items.
        Assert.Equal([1, 3, 5], costco.Lines.Select(l => l.Line));
        Assert.Equal(2, costco.LeftOut.Count);
        Assert.Equal(-3.00m, costco.Discounts);
        // One scan at the till: the total is the price of one.
        Assert.Equal(17.99m, costco.Lines[0].CasePrice);
        Assert.Null(costco.Lines[0].Qty);
        Assert.Equal(("312787", 3m, 12.99m), (costco.Lines[0].Code!, costco.Lines[2].Qty!.Value, costco.Lines[2].CasePrice!.Value));
    }

    [Fact]
    public void A_count_printed_once_for_several_rows_is_shared_and_asks()
    {
        var store = CsvReceipts.Read(LineItems, "lines.csv").Documents[1];
        Assert.Equal([1, 2, 3], store.Lines.Select(l => l.Line));
        Assert.All(store.Lines.Take(2), l =>
        {
            Assert.Null(l.Qty);
            Assert.Equal(3m, l.SharedQty);
            Assert.Equal(5.00m, l.CasePrice);
            Assert.Contains("lines 1–2 together", l.Note);
        });
        Assert.Equal(6m, store.Lines[2].Qty);
        Assert.Null(store.Lines[2].SharedQty);
        Assert.Equal((null, false), ReceiptSession.QtyOf(store.Lines[0]));
    }

    [Fact]
    public void Quoted_cells_qty_without_price_and_bdl_upcs_are_read()
    {
        var docs = CsvReceipts.Read(LineItems, "lines.csv").Documents;
        var bakery = docs[2];
        Assert.Equal(6.25m, bakery.Lines[0].CasePrice);
        Assert.Equal("chocolate dip, sprinkles, coconut donut", bakery.Lines[1].Text);

        var bdl = docs[3].Lines.Single();
        Assert.Equal("082488141000", bdl.Code);
        Assert.Equal("BECKS 500ML 500C CAN", bdl.Text);
        Assert.Equal(24m, bdl.Qty);
        Assert.Null(bdl.CasePrice);
        Assert.Equal("BDL code 1142063; piece count 1", bdl.Note);
    }

    [Fact]
    public void A_price_list_gives_new_unit_costs_with_its_start_date()
    {
        var r = CsvReceipts.Read(LdbList, "ldb.csv");
        var doc = Assert.Single(r.Documents);
        Assert.Equal(CsvDocumentKind.PriceList, doc.Kind);
        Assert.Equal("BC LDB Wholesale", doc.Store);
        Assert.Equal(new DateOnly(2026, 12, 27), doc.Date);
        var wisers = doc.Lines[0];
        Assert.Equal("J.P. WISER'S DELUXE 750ML", wisers.Text);
        Assert.Equal("48415000307", wisers.Code);
        Assert.Equal(21.95m, wisers.UnitPrice);
        Assert.Equal(19.95m, wisers.ListedWas);
        Assert.True(wisers.PriceOnly);
        Assert.Equal("Increase: $19.95 → $21.95; SKU 893", wisers.Note);
        // No UPC: the SKU may be the shelf code.
        Assert.Equal(("619874", "SIPS PACIFIC WEST CARIBOO GENU 8X355ML"), (doc.Lines[1].Code!, doc.Lines[1].Text));
        Assert.Equal("CANADIAN CLUB - PREMIUM 1.75L", doc.Lines[2].Text);
    }

    [Fact]
    public void Unknown_columns_say_what_is_needed()
    {
        var r = CsvReceipts.Read("UPC,Count\n123,4\n", "counts.csv");
        Assert.Empty(r.Documents);
        Assert.Contains("columns", r.Problem);
        Assert.Contains("no rows", CsvReceipts.Read("a,b\n", "x.csv").Problem);
    }

    [Theory]
    [InlineData("Costco Wholesale Courtenay #1092", "Costco")]
    [InlineData("Real Canadian Superstore", "Superstore")]
    [InlineData("BDL (Brewers Distributor Ltd)", "BDL")]
    [InlineData("Sleeman Breweries", "Sleeman Breweries")]
    public void Store_names_match_the_ones_photos_get(string vendor, string store) => Assert.Equal(store, CsvReceipts.ShortStore(vendor));

    private (ReceiptSession, ItemLookupService) Make(IEnumerable<Item> items)
    {
        var lookup = new ItemLookupService(new MockItemRepository(MockItemRepository.SampleItems().Concat(items)) { Delay = TimeSpan.Zero },
            new NameCache(Path.Combine(_dir.Path, "n.json")));
        return (new ReceiptSession(lookup, () => []), lookup);
    }

    [Fact]
    public async Task Price_list_rows_cost_per_unit_warn_about_the_start_date_and_never_ask_for_stock()
    {
        // eStream sells Wiser's singly at a unit cost the list agrees with, and Canadian Club by a 6-bottle case at a different cost.
        var wisers = new Item { Upc = 48415000307, Description = "WISERS DELUXE 750ML", Price = 34.99m, PacksPerCase = 1, UnitsPerPack = 1, UnitCost = 19.95m, CaseCost = 19.95m };
        var cc = new Item { Upc = 80686816126, Description = "CANADIAN CLUB 1.75L", Price = 64.99m, PacksPerCase = 1, UnitsPerPack = 6, UnitCost = 39.00m, CaseCost = 234.00m };
        var (s, _) = Make([wisers, cc]);
        var doc = CsvReceipts.Read(LdbList, "ldb.csv").Documents[0];
        var later = DateOnly.FromDateTime(DateTime.Today).AddDays(30);
        var lines = await s.SetLinesAsync(doc.Source, doc.Lines.Select(l => l with { Effective = later }).ToList());

        Assert.Equal(wisers.Upc, lines[0].Item?.Upc);
        Assert.Equal(21.95m, lines[0].NewCaseCost);
        Assert.Contains(lines[0].Warnings, w => w.StartsWith("New cost starts", StringComparison.Ordinal));
        Assert.DoesNotContain(lines[0].Warnings, w => w.Contains("old cost", StringComparison.Ordinal));
        Assert.Equal(ReceiptLineStatus.Check, lines[0].Status);
        Assert.Null(lines[0].ReceivedUnits);
        Assert.Null(ReceiptQuestions.For(lines[0]));

        Assert.Equal(cc.Upc, lines[2].Item?.Upc);
        Assert.Equal(245.58m, lines[2].NewCaseCost);
        Assert.Contains(lines[2].Warnings, w => w.Contains("old cost is $41.69", StringComparison.Ordinal));

        var counts = await s.ToReceivedCountsAsync([]);
        Assert.Empty(counts.Rows);
        Assert.Contains(counts.Problems, p => p.Contains("price list row", StringComparison.Ordinal));
        Assert.StartsWith("Price list", s.ToRequests([1], includePrice: false).Single().Reason);
    }

    [Fact]
    public async Task A_shared_count_row_asks_how_many_then_goes_on_the_stock_sheet()
    {
        var a = new Item { Upc = 5980075023, Description = "AFTER EIGHT 300G", Price = 7.99m, PacksPerCase = 1, UnitsPerPack = 1, UnitCost = 4.80m };
        var (s, _) = Make([a]);
        var doc = CsvReceipts.Read(LineItems, "lines.csv").Documents[1];
        var line = (await s.SetLinesAsync(doc.Source, doc.Lines.Take(1).ToList()))[0];
        Assert.Equal(a.Upc, line.Item?.Upc);
        Assert.Equal(5.00m, line.UnitCost);
        var q = ReceiptQuestions.For(line);
        Assert.Equal(QuestionKind.Quantity, q?.Kind);
        Assert.Contains("3 for this row and the rows next to it", q!.Detail);

        var answered = await s.UpdateLineAsync(1, i => i with { Qty = 2 });
        Assert.Equal(2m, answered?.ReceivedUnits);
        Assert.Null(ReceiptQuestions.For(answered!));
    }
}
