using System.Text.Json;

namespace EstreamAssistant.Core.Claude;

/// <summary>
/// The tools Claude may call (spec 7.3). Every schema is strict (additionalProperties false,
/// all properties required; optional values are nullable).
/// There is deliberately NO apply/save tool and NO post-stock-sheet tool: only the owner's
/// buttons can do those (spec S3). stage_changes only fills the pending list and run_dry_run
/// only runs a dry run (eStream's Exit throws the typed values away). create_stock_sheet always
/// shows the owner an in-app confirmation first; posting a sheet is a button only.
/// Strict-schema limits per request (all tools together): 20 strict tools, 24 optional parameters,
/// 16 parameters with union/nullable types. Going over makes EVERY chat request fail with a 400,
/// so ChatToolsTests keeps a margin. Prefer a sentinel (e.g. 0) over a new nullable parameter.
/// There is also an undocumented limit on the compiled grammar's size ("The compiled grammar is too large"): v0.2.1's
/// 39 strict properties worked, v0.2.2's 44 failed every request. Big or growing schemas go non-strict.
/// </summary>
public static class ChatTools
{
    public const string LookupItem = "lookup_item";
    public const string FindItems = "find_items";
    public const string ListItems = "list_items";
    public const string GetCodes = "get_codes";
    public const string CalcPrice = "calc_price";
    public const string StageChanges = "stage_changes";
    public const string StageShelfCodes = "stage_shelf_codes";
    public const string ChangeItemNow = "change_item_now";
    public const string NewItemDraft = "new_item_draft";
    public const string MakeNewItem = "make_new_item";
    public const string RunDryRun = "run_dry_run";
    public const string StockCountPreview = "stock_count_preview";
    public const string CreateStockSheet = "create_stock_sheet";
    public const string ShowReceiptLines = "show_receipt_lines";
    public const string PriceReceiptLines = "price_receipt_lines";
    public const string StockReport = "stock_report";
    public const string StockSheets = "stock_sheets";
    public const string StoreReport = "store_report";
    public const string ItemSales = "item_sales";
    public const string ReceiptStockSheet = "receipt_stock_sheet";
    public const string QueueShelfLabels = "queue_shelf_labels";
    public const string SavedReceipts = "search_receipts";

    /// <param name="Strict">false for simple read-only tools: they don't count toward the strict-schema limits,
    /// and ToolExecutor re-checks every input anyway.</param>
    public sealed record Definition(string Name, string Description, string SchemaJson, bool Strict = true)
    {
        /// <summary>The schema as the raw dictionary the SDK's InputSchema is built from.</summary>
        public IReadOnlyDictionary<string, JsonElement> Schema =>
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(SchemaJson)!;
    }

    public static IReadOnlyList<Definition> All { get; } =
    [
        new(LookupItem,
            "Look up one eStream item by its UPC/PLU barcode number. Handles leading zeros and missing or extra check digits. " +
            "Use this whenever the owner gives or scans a number. Returns the item's price, For quantity, costs, deposit, levy, stock and GM%, or found=false.",
            """
            {"type":"object","properties":{
              "upc":{"type":"string","description":"The barcode digits exactly as given or scanned."}
            },"required":["upc"],"additionalProperties":false}
            """),
        new(FindItems,
            "Search eStream items by name. eStream names are abbreviated and misspelled (e.g. 'CUCMBER LAYS'), so this is a fuzzy search. " +
            "Returns up to 'max' matches with a match percent, and 'needs_choice'=true when the owner must pick. Search ONCE per item the owner mentions.",
            """
            {"type":"object","properties":{
              "text":{"type":"string","description":"The item name words the owner used, e.g. 'lays cucumber'."},
              "max":{"type":"integer","description":"How many matches to return, 1 to 8. Use 8 unless told otherwise."}
            },"required":["text","max"],"additionalProperties":false}
            """),
        new(ListItems,
            "List EVERY eStream item whose name contains a brand or keyword, e.g. all 'lays' or all 'coke 2l'. Read-only. " +
            "Ignores capitals, apostrophes and spacing (LAYS, Lays, LAY'S and LAY S all match 'lays'), so ONE call finds them all; " +
            "never repeat it with other spellings or capitals. Every word given must be in the name. Returns the total count and the items " +
            "(UPC, name, units sold). Use find_items instead to pin down one specific item.",
            """
            {"type":"object","properties":{
              "text":{"type":"string","description":"The brand or keyword(s), e.g. 'lays' or 'lays 40g'."},
              "include_inactive":{"type":"boolean","description":"true to include inactive items. Use false unless the owner asks for them."}
            },"required":["text","include_inactive"],"additionalProperties":false}
            """, Strict: false),
        new(GetCodes,
            "List eStream's deposit codes and fee/levy codes with their dollar amounts.",
            """
            {"type":"object","properties":{},"required":[],"additionalProperties":false}
            """),
        new(CalcPrice,
            "Calculate a selling price from a cost. ALWAYS use this for price math; never do the arithmetic yourself. " +
            "mode 'markup': price = cost x (1 + pct/100). mode 'margin': price = cost / (1 - pct/100). " +
            "Returns the exact price, the price rounded to the cent, the final price (after the store's price-ending rule if apply_endings is true) and the GM%.",
            """
            {"type":"object","properties":{
              "cost":{"type":"number","description":"Cost of ONE item sold at the till (lookup_item's sell_cost = case cost / (packs per case x units per pack)), times the For quantity for a 'N for' price. Dollars, excluding deposit and eco fees."},
              "mode":{"type":"string","enum":["markup","margin"]},
              "pct":{"type":"number","description":"The markup or margin percent, e.g. 30 for 30%."},
              "apply_endings":{"type":"boolean","description":"true to round up to the store's price endings (e.g. .49/.99) from Settings."}
            },"required":["cost","mode","pct","apply_endings"],"additionalProperties":false}
            """),
        new(StageChanges,
            "Add or update rows in the owner's Pending changes list. This does NOT change eStream: the owner reviews the list, " +
            "a dry run checks it, and only the owner's SAVE button can save. Give the NEW values eStream should end up with; " +
            "use null for every field that should stay as it is. Only stage items the owner has confirmed (never a guess). " +
            "The app re-checks every row with the safety rules and tells you which rows were skipped and why. " +
            "Large changes (price or case cost more than 50%, on hand more than 500) are skipped until the owner allows them on the row.",
            """
            {"type":"object","properties":{
              "rows":{"type":"array","description":"One entry per item.","items":{"type":"object","properties":{
                "upc":{"type":"string","description":"The item's UPC as returned by lookup_item or find_items."},
                "price":{"type":["number","null"],"description":"New selling price in dollars for the 'for' quantity, e.g. 5.00 for '2 for $5'."},
                "for":{"type":["integer","null"],"description":"New For quantity (2 for '2 for $5'); null to keep."},
                "case_cost":{"type":["number","null"]},
                "deposit":{"type":["integer","null"],"description":"Deposit code from get_codes; 0 = none."},
                "levy":{"type":["integer","null"],"description":"Fee/levy code from get_codes; 0 = none."},
                "on_hand":{"type":["number","null"]},
                "min":{"type":["number","null"]},
                "max":{"type":["number","null"]},
                "reason":{"type":"string","description":"Short reason in the owner's words, e.g. 'new cost from Pepsi invoice'."}
              },"required":["upc","price","for","case_cost","deposit","levy","on_hand","min","max","reason"],"additionalProperties":false}}
            },"required":["rows"],"additionalProperties":false}
            """),
        // Not strict: stage_changes already uses the strict grammar's known-good size (ClaudeTests), and the app
        // re-checks every value. Its own tool, so the strict schema doesn't grow.
        new(StageShelfCodes,
            "Add Shelf Code changes to the owner's Pending changes list (the Shelf (Re-order) Code on the item's Vendor tab; " +
            "for Costco items it is Costco's item number). Like stage_changes, this does NOT change eStream: only the owner's " +
            "SAVE button saves. lookup_item shows an item's current shelf_code. Only stage codes the owner gave or confirmed.",
            """
            {"type":"object","properties":{
              "rows":{"type":"array","description":"One entry per item.","items":{"type":"object","properties":{
                "upc":{"type":"string","description":"The item's UPC as returned by lookup_item or find_items."},
                "shelf_code":{"type":"string","description":"The new shelf code, e.g. '242470'. Up to 20 characters, no commas or quotes."},
                "vendor_id":{"type":["integer","null"],"description":"A vendor to ADD with it, only when the owner asks (23 = Costco); null = leave the vendor as it is."},
                "reason":{"type":"string","description":"Short reason in the owner's words."}
              },"required":["upc","shelf_code","vendor_id","reason"],"additionalProperties":false}}
            },"required":["rows"],"additionalProperties":false}
            """, Strict: false),
        // Not strict (grammar size). Claude can't save with it on its own: the APP asks the owner Yes/No in its own window
        // first, and only their Yes runs it (dry run, then save, for this one item).
        new(ChangeItemNow,
            "Change ONE item in eStream right away, without the Pending changes list. Use it when the owner asks for a change to a " +
            "single item (\"change the shelf code for PITA BITES to 242470\", \"make Coke 2L $3.79\"). The app itself asks the owner " +
            "\"May I use the mouse and keyboard?\" with Yes/No; only their Yes changes eStream (a dry run, then the save, about a minute). " +
            "Don't ask in the chat first. Give the NEW values; null for every field that stays. For several items, or anything from a receipt, " +
            "use stage_changes instead. Large changes (price or case cost over 50%) are refused here: stage them instead.",
            """
            {"type":"object","properties":{
              "upc":{"type":"string","description":"The item's UPC as returned by lookup_item or find_items."},
              "price":{"type":["number","null"],"description":"New selling price for the 'for' quantity."},
              "for":{"type":["integer","null"]},
              "case_cost":{"type":["number","null"]},
              "deposit":{"type":["integer","null"],"description":"Deposit code from get_codes; 0 = none."},
              "levy":{"type":["integer","null"],"description":"Fee/levy code from get_codes; 0 = none."},
              "on_hand":{"type":["number","null"]},
              "min":{"type":["number","null"]},
              "max":{"type":["number","null"]},
              "shelf_code":{"type":["string","null"],"description":"New Shelf (Re-order) Code; for Costco items, Costco's item number."},
              "vendor_id":{"type":["integer","null"],"description":"A vendor to ADD to the item, e.g. 23 = Costco; existing vendors stay."},
              "reason":{"type":"string","description":"Short reason in the owner's words."}
            },"required":["upc","price","for","case_cost","deposit","levy","on_hand","min","max","shelf_code","vendor_id","reason"],"additionalProperties":false}
            """, Strict: false),
        // Not strict (grammar size); read-only.
        new(NewItemDraft,
            "NEW items (a barcode that isn't in eStream yet): fill in a new item from what is known, read-only. The app picks the " +
            "category, deposit and fee from items with a similar name, and the price from the store's pricing rule and the cost. " +
            "Returns every value, where each guess came from, and whether it would pass the safety rules. Show the owner the values " +
            "and change any they correct before make_new_item. Give what you know; null for the rest.",
            """
            {"type":"object","properties":{
              "upc":{"type":"string","description":"The barcode digits exactly as scanned or given."},
              "name":{"type":"string","description":"The item's name, e.g. 'JONES CREAM SODA 355ML'. Short and clear, like eStream's names."},
              "size":{"type":["string","null"],"description":"Size, e.g. '355 ML'; null if not known."},
              "case_cost":{"type":["number","null"],"description":"What one case/pack costs the store; null if not known."},
              "packs_per_case":{"type":["integer","null"]},
              "units_per_pack":{"type":["integer","null"],"description":"Selling units in one pack, e.g. 12 for a 12-pack sold one can at a time."},
              "price":{"type":["number","null"],"description":"Selling price the owner asked for; null to work it out from the cost."},
              "for":{"type":["integer","null"]},
              "category_id":{"type":["integer","null"],"description":"Only if the owner named the category; null to let the app pick."},
              "deposit":{"type":["integer","null"],"description":"Deposit code from get_codes; null to let the app pick."},
              "levy":{"type":["integer","null"],"description":"Fee/levy code; null to let the app pick."},
              "shelf_code":{"type":["string","null"]},
              "vendor_id":{"type":["integer","null"]}
            },"required":["upc","name","size","case_cost","packs_per_case","units_per_pack","price","for","category_id","deposit","levy","shelf_code","vendor_id"],"additionalProperties":false}
            """, Strict: false),
        // Not strict (grammar size). Like change_item_now: only the owner's Yes in the app's own window makes the item.
        new(MakeNewItem,
            "Make ONE new item in eStream (its barcode isn't in eStream yet). Use new_item_draft first and give the values the owner " +
            "agreed to. The app asks the owner \"May I use the mouse and keyboard?\" with every value; only their Yes makes the item " +
            "(a check, then the save, a few minutes). Don't ask in the chat first. Stock isn't set: it goes in on a stock sheet afterwards. " +
            "For several new items (e.g. from a receipt) the owner uses New item on the Building tab instead.",
            """
            {"type":"object","properties":{
              "upc":{"type":"string","description":"The barcode digits exactly as scanned."},
              "description":{"type":"string","description":"eStream's long name, up to 50 characters, capitals, no quotes or commas."},
              "pos_name":{"type":"string","description":"The till receipt name, up to 20 characters; '' to cut it from the description."},
              "size":{"type":"string","description":"e.g. '355 ML'; '' for none."},
              "category_id":{"type":"integer"},
              "price":{"type":"number","description":"Selling price for the 'for' quantity."},
              "for":{"type":"integer","description":"1 unless it sells as 'N for $X'."},
              "case_cost":{"type":"number","description":"Cost of one case; must be above 0 (ask the owner if not known)."},
              "packs_per_case":{"type":"integer"},
              "units_per_pack":{"type":"integer"},
              "deposit":{"type":"integer","description":"Deposit code; 0 = none."},
              "levy":{"type":"integer","description":"Fee/levy code; 0 = none."},
              "shelf_code":{"type":["string","null"]},
              "vendor_id":{"type":["integer","null"]},
              "min":{"type":["number","null"]},
              "max":{"type":["number","null"]},
              "reason":{"type":"string","description":"Short reason in the owner's words."}
            },"required":["upc","description","pos_name","size","category_id","price","for","case_cost","packs_per_case","units_per_pack","deposit","levy","shelf_code","vendor_id","min","max","reason"],"additionalProperties":false}
            """, Strict: false),
        new(RunDryRun,
            "Run a dry run of the whole Pending changes list: the engine types each change into eStream and then exits WITHOUT saving, " +
            "to check it would work. Takes about 10-20 seconds per item, and the owner must not touch the mouse or keyboard meanwhile. " +
            "Only call it when the owner asks for a dry run or agrees to one. Returns each row's result.",
            """
            {"type":"object","properties":{},"required":[],"additionalProperties":false}
            """),
        new(StockReport,
            "Stock report: list ALL items with negative stock, zero stock, stock below their minimum, or stock above their re-order max. " +
            "Read-only. The full list goes to the Reports tab (the owner can export it to CSV or print it); you get the totals and the " +
            "first rows (worst first). Use it for questions like 'which items are negative?' or 'what's below min?'.",
            """
            {"type":"object","properties":{
              "filter":{"type":"string","enum":["negative","zero","below_min","above_max"],
                "description":"negative: on hand below 0. zero: on hand exactly 0. below_min: a minimum is set and on hand is below it. above_max: a re-order max is set and on hand is above it."},
              "include_inactive":{"type":"boolean","description":"true to include inactive items. Use false unless the owner asks for them."}
            },"required":["filter","include_inactive"],"additionalProperties":false}
            """, Strict: false),
        new(StoreReport,
            "Store reports, read-only. report: suggested_order (what to order from one vendor, using eStream's own suggested-order math), " +
            "vendors (list vendors), margins (items below cost, at cost, with no cost or no price, or a suspicious 1 x 1 case size), " +
            "margins_with_targets (the same plus items under their category's target GP%), stock_value (stock value at cost and retail by category), " +
            "mix_match_groups, specials (special events on now / coming), price_batches (pending price batches and which apply by themselves), " +
            "estream_label_flags (items eStream has flagged for a new shelf label), shelf_labels (prices saved by this app that need new shelf labels). " +
            "The full list goes to the Reports tab; you get totals and the first rows. Nothing is ordered or changed.",
            """
            {"type":"object","properties":{
              "report":{"type":"string","enum":["suggested_order","vendors","margins","margins_with_targets","stock_value","mix_match_groups","specials","price_batches","estream_label_flags","shelf_labels"]},
              "vendor":{"type":"string","description":"suggested_order only: vendor number or part of its name. Empty string otherwise."},
              "method":{"type":"string","enum":["reorder_quantity","top_up_to_max","sales_history"],
                "description":"suggested_order only. reorder_quantity: order the Re-Order/Max amount when on hand is at or below Min. top_up_to_max: order up to Re-Order/Max when on hand is at or below Min. sales_history: Min + sold per day x days_needed - on hand. Use the owner's choice; default top_up_to_max."},
              "history_days":{"type":"integer","description":"sales_history only: days of sales to look at (e.g. 28). 0 for the default (28)."},
              "days_needed":{"type":"integer","description":"sales_history only: days of stock the order should cover (e.g. 7). 0 for the default (7)."}
            },"required":["report","vendor","method","history_days","days_needed"],"additionalProperties":false}
            """, Strict: false),
        new(ItemSales,
            "One item's sales from the registers, day by day (read-only): units and dollars per day, units per day, and how many days the stock on hand lasts. " +
            "The day-by-day list goes to the Reports tab.",
            """
            {"type":"object","properties":{
              "upc":{"type":"string","description":"The item's UPC."},
              "days":{"type":"integer","description":"How many days back, 1 to 366 (e.g. 7, 30, 90)."}
            },"required":["upc","days"],"additionalProperties":false}
            """, Strict: false),
        new(StockSheets,
            "Stock sheets in eStream, read-only. With sheet=0: lists the stock sheets (open ones first) with their cut-off date, comment " +
            "and number of items. With a sheet number: that sheet's items (system vs counted, over/short), totals, and checks to look at " +
            "before posting (items counted 0, big differences, negative system stock, a sheet that wasn't counted yet). " +
            "The full list goes to the Reports tab. This never changes or posts a sheet.",
            """
            {"type":"object","properties":{
              "sheet":{"type":"integer","description":"The stock sheet number, or 0 to list the sheets."},
              "include_closed":{"type":"boolean","description":"When listing: true to include closed sheets too. Ignored when a sheet number is given."}
            },"required":["sheet","include_closed"],"additionalProperties":false}
            """, Strict: false),
        new(StockCountPreview,
            "Stock counts: show counted vs system on-hand (over/short) for items. Changes nothing in eStream. " +
            "With add_to_list=true the counts also go into the owner's count list on the Stock counts tab " +
            "(only for counts the owner gave you, e.g. typed or read from a photo they confirmed).",
            """
            {"type":"object","properties":{
              "rows":{"type":"array","items":{"type":"object","properties":{
                "upc":{"type":"string","description":"The item's UPC."},
                "count":{"type":"number","description":"Units counted on the shelf and in the back."}
              },"required":["upc","count"],"additionalProperties":false}},
              "add_to_list":{"type":"boolean","description":"true to put these counts in the count list (replacing earlier counts of the same items)."}
            },"required":["rows","add_to_list"],"additionalProperties":false}
            """),
        new(CreateStockSheet,
            "Stock counts stage 1: make an eStream stock sheet from the owner's count list (Stock counts tab) and import the counts. " +
            "The owner gets a confirmation window first (it uses up a sheet number). Only call it when the owner asks for a stock sheet. " +
            "This does NOT post the sheet: posting (no undo) is only the owner's button on the Stock counts tab.",
            """
            {"type":"object","properties":{
              "comment":{"type":"string","description":"Short sheet comment, e.g. 'Chips aisle'. Up to 60 characters."}
            },"required":["comment"],"additionalProperties":false}
            """),
        new(ReceiptStockSheet,
            "Receipts: add the received stock to eStream through a stock sheet (stage 1). For each receipt line the app works out " +
            "count = on hand now + units received (cases x packs x units; a negative on hand counts as 0), makes a new stock sheet and imports " +
            "those counts. The owner gets a confirmation window first. Only call it when the owner asks to add or receive the stock. " +
            "Lines already on a stock sheet are left out. This does NOT post the sheet: posting (no undo) is only the owner's button on the Stock counts tab.",
            """
            {"type":"object","properties":{
              "lines":{"type":"array","items":{"type":"integer"},"description":"Receipt line numbers; empty for every matched line."}
            },"required":["lines"],"additionalProperties":false}
            """, Strict: false),
        new(QueueShelfLabels,
            "Shelf labels: queue the app's whole 'Shelf labels to print' list in eStream (in the label design from Settings), so the owner " +
            "can print them from eStream's Labels Print. Nothing is printed. The owner gets a confirmation window first. Only call it when the owner asks.",
            """
            {"type":"object","properties":{},"required":[],"additionalProperties":false}
            """, Strict: false),
        new(SavedReceipts,
            "Receipts: search the lines of receipts on the owner's Building tab or finished before, by item words, code or UPC. " +
            "Returns each matching line with its receipt, date, quantity, case/unit price and line total as printed, and the item it matched. " +
            "Use it for questions about what was bought or paid, instead of asking for the receipt again. Empty text lists the saved receipts.",
            """
            {"type":"object","properties":{
              "text":{"type":"string","description":"Item words, a code or a UPC, e.g. 'lays 220'; empty to list the receipts."}
            },"required":["text"],"additionalProperties":false}
            """, Strict: false),
        new(ShowReceiptLines,
            "Receipts: put the lines you read from the attached receipt or invoice into the owner's receipt table. " +
            "The app matches each line's code to an eStream item as a UPC AND as the store's Shelf Code (e.g. Costco item numbers), then by name and works out the unit cost itself " +
            "(case price / (packs per case x units per pack)). Copy numbers exactly as printed; NEVER invent or guess a number: " +
            "if any part of a line can't be read for sure, send it with readable=false. Leave out tax, totals, discounts, deposit and eco-fee lines. " +
            "Sending a line number again replaces that line. Changes nothing in eStream. When your reply ends, the app moves the receipt to the " +
            "Building tab: the owner scans barcodes, picks items, updates costs and makes the stock sheet there, so don't ask them line by line in the chat.",
            """
            {"type":"object","properties":{
              "source":{"type":"string","description":"Short name for the receipt, e.g. 'Pepsi invoice Nov 18'."},
              "store":{"type":"string","description":"The store or supplier printed on the receipt, short, e.g. 'Superstore', 'Costco', 'Pepsi'; '' if not printed."},
              "date":{"type":"string","description":"The date printed on the receipt as YYYY-MM-DD; '' if not printed or not readable."},
              "lines":{"type":"array","items":{"type":"object","properties":{
                "line":{"type":"integer","description":"Line number on the receipt, from 1, top to bottom."},
                "text":{"type":"string","description":"The item description exactly as printed."},
                "code":{"type":["string","null"],"description":"UPC or vendor item code as printed, or null."},
                "qty":{"type":["number","null"],"description":"How many cases/units were bought. On a till receipt a line with no count printed is 1 (one scan); a count line like '10 @ 2.59' above it gives 10. null only if a printed count can't be read."},
                "case_price":{"type":["number","null"],"description":"Price of ONE case or pack before deposits and eco fees (not the line total), or null."},
                "unit_price":{"type":["number","null"],"description":"Price of ONE selling unit, only if the receipt prints it per unit; otherwise null."},
                "line_total":{"type":["number","null"],"description":"The line's extended total as printed, or null."},
                "readable":{"type":"boolean","description":"false if you can't read the line's item or numbers for sure."},
                "upc":{"type":["string","null"],"description":"The eStream UPC the owner confirmed for this line; null if not confirmed."},
                "note":{"type":["string","null"],"description":"Anything the owner should know, e.g. 'price smudged'."},
                "picture":{"type":"integer","description":"N of the [picture N] the line is on; 0 if not known."},
                "top":{"type":"integer","description":"Where the line starts on that picture: percent of its height from the top, 0-100; 0 if not known."},
                "bottom":{"type":"integer","description":"Where the line ends on that picture: percent of its height from the top, 0-100; 0 if not known."}
              },"required":["line","text","code","qty","case_price","unit_price","line_total","readable","upc","note","picture","top","bottom"],"additionalProperties":false}}
            },"required":["source","store","date","lines"],"additionalProperties":false}
            """, Strict: false), // too big for the strict grammar (v0.2.2 failed every request); ToolExecutor checks every value
        new(PriceReceiptLines,
            "Receipts: work out proposed selling prices for receipt table lines from their new unit cost, e.g. when the owner says " +
            "'30% markup on the chips'. Only for a receipt read in this same reply (it moves to the Building tab after). It does not stage them. Then tell the owner the prices (Now -> New) " +
            "and stage them with stage_changes (price and case_cost) only once they agree.",
            """
            {"type":"object","properties":{
              "lines":{"type":"array","items":{"type":"integer"},"description":"Receipt line numbers; empty for every matched line."},
              "mode":{"type":"string","enum":["markup","margin"]},
              "pct":{"type":"number","description":"The markup or margin percent, e.g. 30."},
              "apply_endings":{"type":"boolean","description":"true to round up to the store's price endings."}
            },"required":["lines","mode","pct","apply_endings"],"additionalProperties":false}
            """),
    ];
}
