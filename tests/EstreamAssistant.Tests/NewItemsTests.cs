using System.Text.Json;
using EstreamAssistant.Core.Changes;
using EstreamAssistant.Core.Claude;
using EstreamAssistant.Core.Data;
using EstreamAssistant.Core.Models;
using EstreamAssistant.Core.Pricing;
using EstreamAssistant.Core.Receipts;
using EstreamAssistant.Core.Settings;

namespace EstreamAssistant.Tests;

public sealed class NewItemsTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    // Valid 12-digit UPC-A codes that aren't in the mock data.
    private const string NewUpc = "777777000013";
    private const string NewUpc2 = "062022120005";

    private static readonly Item[] Sodas =
    [
        Soda(77000000101, "JONES SODA CREAM 355ML"),
        Soda(77000000102, "JONES SODA BERRY 355ML"),
        Soda(77000000103, "JONES SODA GREEN APPLE 355ML"),
    ];

    private static Item Soda(long upc, string name) => new()
    {
        Upc = upc, Description = name, Price = 2.99m, For = 1, CaseCost = 24m, PacksPerCase = 1, UnitsPerPack = 12, UnitCost = 2m,
        Deposit = 10, CategoryId = 20,
    };

    private (PendingChanges Pending, MockItemRepository Repo, ItemLookupService Lookup, MockNewItemExecutor Maker) Make(bool withMaker = true)
    {
        var repo = new MockItemRepository(MockItemRepository.SampleItems().Concat(Sodas)) { Delay = TimeSpan.Zero };
        var lookup = new ItemLookupService(repo, new NameCache(Path.Combine(_dir.Path, "n.json")));
        var exec = new MockChangeExecutor(repo) { BaseDelay = TimeSpan.Zero, PerItemDelay = TimeSpan.Zero };
        var maker = new MockNewItemExecutor(repo) { Delay = TimeSpan.Zero };
        var pending = new PendingChanges(lookup, exec) { NewItems = withMaker ? maker : null };
        return (pending, repo, lookup, maker);
    }

    private static ChangeRequest New(string upc = NewUpc, string desc = "JONES SODA ROOT BEER 355ML", int category = 20, decimal price = 2.99m) => new()
    {
        Upc = upc, Price = price, For = 1, CaseCost = 24m, Deposit = 10, Levy = 0,
        NewItem = new NewItemSpec { Description = desc, PosName = "JONES ROOT BEER", Size = "355 ML", CategoryId = category, PacksPerCase = 1, UnitsPerPack = 12 },
    };

    // --- safety rules -----------------------------------------------------------

    [Theory]
    [InlineData("777777000013", null)]          // UPC-A, right check digit
    [InlineData("777777000012", "last digit")]  // typo
    [InlineData("62022120005", null)]           // UPC-A with its leading 0 dropped (how eStream stores it)
    [InlineData("4011", null)]                  // a PLU
    [InlineData("123456789", "digits")]         // 9 digits: not a barcode
    public void Barcode_rules(string digits, string? problem)
    {
        var p = NewItemValidator.BarcodeProblem(digits);
        if (problem is null) Assert.Null(p);
        else Assert.Contains(problem, p);
    }

    [Fact]
    public void Clean_makes_receipt_text_fit_estream()
    {
        Assert.Equal("JONES SODA CREAM", NewItemValidator.Clean("Jones Soda, Cream", 50));
        Assert.Equal("JONES SODA CREAM 355ML", NewItemValidator.Clean("Jones \"Soda\" (Cream) 355ml", 50));
        Assert.Equal("CAFE OLAIT", NewItemValidator.Clean("Café O'Lait", 50));
        Assert.Equal(20, NewItemValidator.Clean("A VERY LONG NAME THAT IS MORE THAN TWENTY", 20).Length);
    }

    [Fact]
    public async Task A_new_item_is_staged_with_every_value()
    {
        var (p, _, _, _) = Make();
        var o = Assert.Single(await p.StageAsync([New()]));
        Assert.True(o.Staged, o.Message);
        var row = Assert.Single(p.Rows);
        Assert.True(row.IsNew);
        Assert.Equal(777777000013, row.Upc);
        Assert.Contains("NEW ITEM", row.ChangesText);
        Assert.Contains(row.Fields, f => f.Field == ChangeField.Category && f.New == "20 SOFT DRINKS");
        Assert.Contains(row.Fields, f => f.Field == ChangeField.Deposit && f.NewValue == 10);
        Assert.NotNull(row.GmNew);
    }

    [Theory]
    [InlineData("60410079591", "Already in eStream")]   // LAYS ALL DRESS
    [InlineData("065633001022", "check digit")]         // OLD DUTCH stored without its check digit
    public async Task A_barcode_already_in_estream_is_refused(string upc, string why)
    {
        var (p, _, _, _) = Make();
        var o = Assert.Single(await p.StageAsync([New(upc)]));
        Assert.False(o.Staged);
        Assert.Contains(why, o.Message);
    }

    [Fact]
    public async Task Bad_values_are_skipped_with_the_reason()
    {
        var (p, _, _, _) = Make();
        Assert.Contains("category", (await p.StageAsync([New(category: 0)]))[0].Message);
        Assert.Contains("doesn't exist", (await p.StageAsync([New(category: 999)]))[0].Message);
        Assert.Contains("commas", (await p.StageAsync([New(desc: "JONES, CREAM")]))[0].Message);
        Assert.Contains("stock sheet", (await p.StageAsync([New() with { OnHand = 12 }]))[0].Message);
        Assert.Contains("won't take", (await p.StageAsync([New(price: 5.01m) with { For = 2 }]))[0].Message);
        // New-EsItem.ps1 refuses a case cost of 0 (hand-off 7), so the app stops it first.
        Assert.Contains("case cost", (await p.StageAsync([New() with { CaseCost = 0 }]))[0].Message);
        Assert.Contains("last digit", (await p.StageAsync([New("777777000012")]))[0].Message);
    }

    [Fact]
    public async Task Without_the_store_pc_script_new_items_say_what_to_do()
    {
        var (p, _, _, _) = Make(withMaker: false);
        var o = Assert.Single(await p.StageAsync([New()]));
        Assert.False(o.Staged);
        Assert.Contains("New-EsItem.ps1", o.Message);
    }

    [Fact]
    public void The_csv_has_every_column_new_esitem_reads()
    {
        var row = new ChangeRow
        {
            Upc = 777777000013, Description = "X", Request = New(),
            Fields =
            [
                new(ChangeField.Description, "new", "JONES SODA ROOT BEER 355ML", 0, 0),
                new(ChangeField.PosName, "new", "JONES ROOT BEER", 0, 0),
                new(ChangeField.Category, "new", "20 SOFT DRINKS", 0, 20),
                new(ChangeField.Price, "new", "$2.99", 0, 2.99m),
                new(ChangeField.CaseCost, "new", "$24.00", 0, 24m),
                new(ChangeField.PacksPerCase, "new", "1", 0, 1),
                new(ChangeField.UnitsPerPack, "new", "12", 0, 12),
                new(ChangeField.Deposit, "new", "10", 0, 10),
            ],
        };
        var csv = NewItemsCsv.Write([row]);
        Assert.Equal(NewItemsCsv.Header + "\r\n777777000013,JONES SODA ROOT BEER 355ML,JONES ROOT BEER,,20,2.99,1,24.00,1,12,10,0,,,,\r\n", csv);
    }

    // --- dry run and SAVE --------------------------------------------------------

    [Fact]
    public async Task Save_makes_new_items_together_with_other_changes()
    {
        var (p, repo, _, maker) = Make();
        await p.StageAsync([New(), New(NewUpc2, "JONES SODA LIME 355ML"), new ChangeRequest { Upc = "60410079591", Price = 4.79m }]);
        Assert.Equal(3, p.Rows.Count(r => r.Status == RowStatus.Staged));

        var dry = await p.DryRunAsync();
        Assert.True(dry.Passed, dry.Summary);
        Assert.Contains("777777000013", dry.NewCsv);
        Assert.DoesNotContain("777777000013", dry.Csv); // new items never go through the item editor CSV
        Assert.Equal(0, maker.ApplyCalls);
        Assert.Null(await repo.GetByBarcodeAsync(777777000013)); // a dry run makes nothing

        var save = await p.SaveAsync(dry.Hash);
        Assert.True(save.Ok, save.Summary);
        Assert.Equal(3, save.Applied);
        var made = await repo.GetByBarcodeAsync(777777000013);
        Assert.NotNull(made);
        Assert.Equal("JONES SODA ROOT BEER 355ML", made.Description);
        Assert.Equal(20, made.CategoryId);
        Assert.Equal(12, made.UnitsPerPack);
        Assert.Equal(10, made.Deposit);
        Assert.NotNull(await repo.GetByBarcodeAsync(62022120005));
        Assert.StartsWith("New item made", p.Rows.Single(r => r.Upc == 777777000013).Message);
    }

    [Fact]
    public async Task A_new_item_that_reads_back_wrong_is_unverified()
    {
        var (p, _, _, maker) = Make();
        maker.UnverifiedUpcs.Add(777777000013);
        await p.StageAsync([New()]);
        var dry = await p.DryRunAsync();
        var save = await p.SaveAsync(dry.Hash);
        Assert.False(save.Ok);
        Assert.Equal(RowStatus.Unverified, Assert.Single(p.Rows).Status);
    }

    [Fact]
    public async Task A_barcode_made_meanwhile_is_skipped_at_the_dry_run()
    {
        var (p, repo, _, _) = Make();
        await p.StageAsync([New()]);
        repo.SimulateEngineSave(new Item { Upc = 777777000013, Description = "MADE BY HAND" });
        var dry = await p.DryRunAsync();
        Assert.False(dry.Passed);
        Assert.Contains("Already in eStream", Assert.Single(p.Rows).Message);
    }

    // --- filling in ---------------------------------------------------------------

    private NewItemDrafter Drafter(ItemLookupService lookup, MarginSource source = MarginSource.Category) =>
        new(lookup, c => DefaultPricing.For(source, PricingMode.Markup, 30, source == MarginSource.Category ? c : null), () => []);

    [Fact]
    public async Task The_draft_takes_category_and_deposit_from_similar_items_and_price_from_cost()
    {
        var (_, _, lookup, _) = Make();
        await lookup.RefreshCacheAsync();
        var d = await Drafter(lookup).DraftAsync(new NewItemHints { Upc = NewUpc, Name = "Jones Soda Root Beer 355ml", CasePrice = 24m, UnitsPerPack = 12 });
        Assert.Equal("JONES SODA ROOT BEER 355ML", d.Spec.Description);
        Assert.Equal("JONES SODA ROOT BEER", d.Spec.PosName);
        Assert.Equal(20, d.Spec.CategoryId);
        Assert.Equal(10, d.Request.Deposit);
        Assert.Equal(24m, d.Request.CaseCost);
        // Unit cost $2.00 at SOFT DRINKS' 30% margin = $2.857 -> $2.86.
        Assert.Equal(2.86m, d.Request.Price);
        Assert.Contains(d.Notes, n => n.Contains("SOFT DRINKS"));
        Assert.Contains(d.Notes, n => n.StartsWith("Deposit 10"));
    }

    [Fact]
    public async Task The_draft_asks_for_what_it_cant_guess()
    {
        var (_, _, lookup, _) = Make();
        await lookup.RefreshCacheAsync();
        var d = await Drafter(lookup).DraftAsync(new NewItemHints { Upc = NewUpc, Name = "ZZQX WIDGET" });
        Assert.Equal(0, d.Spec.CategoryId);
        Assert.Null(d.Request.Price);
        Assert.Contains(d.Notes, n => n.Contains("pick the category"));
        Assert.Contains(d.Notes, n => n.Contains("type the price"));
    }

    // --- receipts -------------------------------------------------------------------

    [Fact]
    public async Task A_receipt_row_waits_for_its_new_item_without_asking()
    {
        var (p, repo, lookup, _) = Make();
        await p.StageAsync([New()]);
        var s = new ReceiptSession(lookup, () => [])
        {
            PendingNewItem = upc => p.Rows.FirstOrDefault(r => r.IsNew && r.Upc.ToString() == upc.TrimStart('0'))?.Description,
        };
        var line = (await s.SetLinesAsync("Superstore", [new ReceiptLineInput { Line = 1, Text = "JONES ROOT BEER", Qty = 2, CasePrice = 24m, Upc = NewUpc }]))[0];
        Assert.True(line.WaitingForNewItem);
        Assert.Null(ReceiptQuestions.For(line));

        // Once SAVE has made it, the row matches the new item.
        var dry = await p.DryRunAsync();
        await p.SaveAsync(dry.Hash);
        var after = await s.UpdateLineAsync(1, i => i);
        Assert.False(after!.WaitingForNewItem);
        Assert.Equal(777777000013, after.Item!.Upc);
        Assert.Equal(24m, after.ReceivedUnits); // 2 cases × 1 × 12
        _ = repo;
    }

    // --- chat ---------------------------------------------------------------------

    private (ToolExecutor Tools, PendingChanges Pending, MockItemRepository Repo, List<string> Asked) Chat(bool yes)
    {
        var (pending, repo, lookup, maker) = Make();
        var direct = new PendingChanges(lookup, new MockChangeExecutor(repo) { BaseDelay = TimeSpan.Zero, PerItemDelay = TimeSpan.Zero }) { NewItems = maker };
        var asked = new List<string>();
        var tools = new ToolExecutor(lookup, new AppSettings(), pending)
        {
            Direct = direct, Drafter = Drafter(lookup), AskOwner = q => { asked.Add(q); return Task.FromResult(yes); },
        };
        return (tools, pending, repo, asked);
    }

    private static IReadOnlyDictionary<string, JsonElement> In(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    private const string Make1 = """
        {"upc":"777777000013","description":"JONES SODA ROOT BEER 355ML","pos_name":"","size":"355 ML","category_id":20,"price":2.99,"for":1,
         "case_cost":24,"packs_per_case":1,"units_per_pack":12,"deposit":10,"levy":0,"shelf_code":null,"vendor_id":null,"min":null,"max":null,"reason":"owner asked"}
        """;

    [Fact]
    public async Task Chat_makes_one_new_item_only_after_the_owners_yes()
    {
        var (tools, pending, repo, asked) = Chat(yes: true);
        var draft = await tools.ExecuteAsync(ChatTools.NewItemDraft, In("""{"upc":"777777000013","name":"jones root beer 355ml","case_cost":24,"units_per_pack":12,"size":null,"packs_per_case":null,"price":null,"for":null,"category_id":null,"deposit":null,"levy":null,"shelf_code":null,"vendor_id":null}"""));
        Assert.False(draft.IsError, draft.Json);
        Assert.Contains("\"passes_safety_rules\":true", draft.Json);
        Assert.Contains("\"category_id\":20", draft.Json);

        var r = await tools.ExecuteAsync(ChatTools.MakeNewItem, In(Make1));
        Assert.Contains("\"result\":\"made\"", r.Json);
        Assert.Contains("NEW item", Assert.Single(asked));
        Assert.Equal("JONES SODA ROOT BEER 355ML", (await repo.GetByBarcodeAsync(777777000013))!.Description);
        Assert.Empty(pending.Rows);
    }

    [Fact]
    public async Task Chat_no_means_no_item_and_existing_barcodes_are_pointed_elsewhere()
    {
        var (tools, _, repo, _) = Chat(yes: false);
        Assert.Contains("\"result\":\"cancelled\"", (await tools.ExecuteAsync(ChatTools.MakeNewItem, In(Make1))).Json);
        Assert.Null(await repo.GetByBarcodeAsync(777777000013));
        Assert.Contains("\"already_in_estream\":true", (await tools.ExecuteAsync(ChatTools.NewItemDraft, In("""{"upc":"60410079591","name":"lays","case_cost":null,"units_per_pack":null,"size":null,"packs_per_case":null,"price":null,"for":null,"category_id":null,"deposit":null,"levy":null,"shelf_code":null,"vendor_id":null}"""))).Json);
        Assert.False(ChatTools.All.Single(t => t.Name == ChatTools.MakeNewItem).Strict);
        Assert.False(ChatTools.All.Single(t => t.Name == ChatTools.NewItemDraft).Strict);
    }

    [Fact]
    public void Category_is_found_by_number_or_name()
    {
        List<CategoryInfo> cats =
        [
            new(20510, "CHIPS", 1, "GROCERY", 30), new(20, "SOFT DRINKS", 2, "BEVERAGE", 25),
            new(205, "CHIP DIP", 1, "GROCERY", 30), new(310, "POTATO CHIPS BULK", 1, "GROCERY", 30), new(40, "CANDY", 1, "GROCERY", 35),
        ];
        IEnumerable<int> Ids(string q) => NewItemValidator.MatchCategories(cats, q).Select(c => c.Id);

        Assert.Equal([20, 205, 20510], Ids("20"));          // number: start of the category number; exact first
        Assert.Equal(20510, Ids("20510").Single());
        Assert.Equal([205, 20510, 310], Ids("chip"));       // name: anywhere, starts-with first
        Assert.Equal([20510], Ids("chips 205"));            // both words must fit
        Assert.Equal([310], Ids("potato"));
        Assert.Equal([20510], Ids("CHIPS · 20510"));        // the picked label
        Assert.Equal(5, Ids("  ").Count());
        Assert.Empty(Ids("zzz"));
    }

    [Fact]
    public async Task A_new_item_without_a_shelf_code_gets_its_upc()
    {
        // Owner's rule (hand-off 6): eStream won't keep a blank shelf code, and "New Item <UPC>" is its own default.
        var (p, _, _, _) = Make();
        var o = Assert.Single(await p.StageAsync([New() with { ShelfCode = null }]));
        Assert.True(o.Staged, o.Message);
        Assert.Equal("777777000013", p.Rows.Single().Request.ShelfCode);
        Assert.Contains(p.Rows.Single().Fields, f => f.Field == ChangeField.ShelfCode && f.New == "777777000013");
    }

    [Fact]
    public void Save_results_start_with_saved_or_not_saved()
    {
        ChangeRow Row(RowStatus s, string msg) => new()
        {
            Upc = 1, Description = "ZZ TEST ITEM D", Request = new ChangeRequest { Upc = "1" }, Fields = [], Status = s, Message = msg,
        };
        var check = SaveHeadline.CheckFailed([Row(RowStatus.Failed, "The Type list didn't close")]);
        Assert.Equal("NOT SAVED", check.Title);
        Assert.StartsWith("NOT SAVED. Nothing in eStream was changed.", check.Text);
        Assert.Contains("The Type list didn't close", check.Text);
        Assert.Equal(ResultLevel.Bad, check.Level);

        Assert.Equal("SAVED", SaveHeadline.After(new SaveRecord(true, DateTime.Now, "", 2, 0, 0, 0), []).Title);
        Assert.Equal("NOT SAVED", SaveHeadline.After(new SaveRecord(false, DateTime.Now, "", 0, 0, 1, 0), [Row(RowStatus.Failed, "x")]).Title);
        var part = SaveHeadline.After(new SaveRecord(false, DateTime.Now, "", 0, 1, 0, 0),
            [Row(RowStatus.Unverified, "Item made but NOT priced: Item List reload failed")]);
        Assert.Equal("NOT ALL SAVED", part.Title);
        Assert.Contains("fix it in eStream before selling it", part.Text);
        Assert.Equal(ResultLevel.Warn, part.Level);
    }

    [Fact]
    public void Saved_result_names_the_new_items_it_made()
    {
        var made = new ChangeRow
        {
            Upc = 777777000013, Description = "ZZ TEST NEW", Status = RowStatus.Applied,
            Request = New(),
        };
        var h = SaveHeadline.After(new SaveRecord(true, DateTime.Now, "", 1, 0, 0, 0), [made]);
        Assert.Equal(ResultLevel.Good, h.Level);
        Assert.Contains("New item made in eStream", h.Text);
        Assert.Contains("ZZ TEST NEW (777777000013)", h.Text);
    }
}
