using System.Windows;
using System.Windows.Controls;
using EstreamAssistant.Core.Help;

namespace EstreamAssistant.App.Views;

/// <summary>One box in the help window: what it does, in plain English, numbered steps, and things to ask.</summary>
public sealed record HelpSection(string Title, string Text, IReadOnlyList<string> Examples)
{
    /// <summary>Which help tab it's on, shown on search results.</summary>
    public string Group { get; init; } = HelpWindow.WhatYouCanDo;

    /// <summary>For the step-by-step guides: one short instruction each, shown numbered.</summary>
    public IReadOnlyList<string> Steps { get; init; } = [];

    public IReadOnlyList<string> NumberedSteps => Steps.Select((s, i) => $"{i + 1}.  {s}").ToList();
    public bool HasText => Text.Length > 0;
    public bool HasExamples => Examples.Count > 0;
}

/// <summary>
/// The "?" help window: step-by-step guides for the main jobs, what you can ask Claude (with clickable examples),
/// what each tab of the app is for, and a search over all three.
/// </summary>
public partial class HelpWindow : Window
{
    public const string StepByStep = "Step by step", WhatYouCanDo = "What you can do", TheTabs = "The tabs";
    private readonly Action<string> _useExample;

    // ───────────────────────────── Tab 1: Step by step ─────────────────────────────

    /// <summary>The main jobs from start to finish, in short numbered steps.</summary>
    public static IReadOnlyList<HelpSection> GuideSections { get; } = new HelpSection[]
    {
        new("Receipt → stock sheet → posted (the main job)",
            "A supplier receipt becomes stock in eStream. Claude only reads the receipt; the rest happens on the Building tab.",
            [])
        {
            Steps =
            [
                "Assistant tab: drop, paste (Ctrl+V) or Attach… a photo or PDF of the receipt, then press Send. Claude reads every line. (A CSV opens straight away, without Claude.)",
                "The app takes you to the Building tab, with the receipt picked on the left.",
                "Answer the questions one at a time. The row it's asking about is highlighted on the receipt. Usually: scan the item's barcode, check the units, press OK.",
                "Made a mistake? Press ↶ Undo beside the answer box. Not sure yet? Press Later ▶. Not delivered? Press Leave it out.",
                "When the questions are done, press Make stock sheet… and say Yes. A window says MADE. (Stock hasn't changed yet.)",
                "Press the green Post button beside the receipt on the left. Read the post check, then type the sheet number. A window says POSTED. This is the step that adds the stock, and it has NO UNDO.",
                "Press Done to file the receipt away.",
            ],
        },
        new("Update costs (and prices) from a receipt",
            "Do this on the Building tab before or after the stock sheet. It's optional.",
            [])
        {
            Steps =
            [
                "Open the receipt on the Building tab and press Stock Sheet (or Split) to see the rows.",
                "Tick the rows whose cost should change. The new cost comes from the receipt.",
                "Want new prices too? Tick Also set a new price. The price comes from Settings > Pricing.",
                "Press Add ticked to changes. The changes go in Pending changes (bottom right).",
                "Check the list, then press SAVE. Don't touch the mouse or keyboard while it runs.",
                "A window says SAVED, NOT SAVED (nothing changed) or NOT ALL SAVED, with the reason for each row.",
            ],
        },
        new("Count the shelf → stock sheet → posted",
            "To fix stock numbers after counting what's really on the shelf.",
            [])
        {
            Steps =
            [
                "Stock counts tab: scan an item, type how many you counted, press Enter. Repeat. (Or Import CSV… a UPC,Count file.)",
                "Look at OVER/SHORT: it's what you counted minus what eStream thinks you have.",
                "Optional: type a comment (like Chips aisle) and press Check. It compares in eStream and changes nothing.",
                "Press Make stock sheet… and say Yes. A window says MADE. Stock hasn't changed yet.",
                "Press Post… on the sheet, read the check, then type the sheet number. A window says POSTED. NO UNDO.",
            ],
        },
        new("Change a price or cost",
            "Two ways: ask Claude in the chat, or use the item box on the Building tab.",
            [])
        {
            Steps =
            [
                "Chat: ask, like \"Set Coke 2L to $3.79\". For one item the app asks \"May I use the mouse and keyboard?\": press Yes and it's done.",
                "Item box: scan the barcode (or type it in the box at the top), press Change…, type the new values, press Add to changes.",
                "Several changes wait in Pending changes. Check them, then press SAVE.",
                "Then print a new shelf label: Reports tab > Shelf labels to print > Queue in eStream…, and print them from Labels Print in eStream.",
            ],
        },
        new("Make a new item (a barcode eStream doesn't know)",
            "",
            [])
        {
            Steps =
            [
                "Scan the barcode. The item box says Not in eStream. (On a receipt, the row has a New item… button next to Leave it out.)",
                "Press New item…. The form is filled in for you: name and cost from the receipt, category, deposit and fee from similar items, price from Settings > Pricing.",
                "Check it, fix anything that's wrong, press Add to changes.",
                "Press SAVE. A window names the new items it made.",
                "A new item starts with 0 in stock. On a receipt, the row is ready once SAVE made the item: make the stock sheet as usual.",
            ],
        },
        new("An item is switched off (inactive)",
            "Inactive items don't ring up at the register (\"item not found\").",
            [])
        {
            Steps =
            [
                "Scan it: the item box says \"Switched off in eStream\". Press Turn back on…, then Yes. Don't touch the mouse or keyboard for about 20 seconds.",
                "On a receipt: Make stock sheet… turns switched-off items back on first, then makes the sheet. The confirm window lists them.",
                "The register has them about 3 to 5 minutes later.",
                "If it fails: eStream Item List > Inactive Items tab, search the UPC, click its row, press Reactivate (NOT Delete ALL next to it).",
            ],
        },
        new("Order from a supplier",
            "",
            ["What should I order from Pepsi?"])
        {
            Steps =
            [
                "Reports tab: pick Suggested order, type the vendor number or name (pick Vendors to list them), press Show.",
                "Change Days of sales / Days of stock if you want, the same as eStream's Suggested Order form.",
                "Press Save UPC,Count file… and import that file in eStream's Purchase Order. The app never orders anything itself.",
            ],
        },
        new("Something went wrong",
            "",
            [])
        {
            Steps =
            [
                "Read the window: NOT SAVED, NOT POSTED or NOT made means nothing in eStream changed. It says why.",
                "A wrong answer on a receipt row: ↶ Undo, or Ask again on the row in the stock sheet list.",
                "Claude mixed up? Press New chat on the Assistant tab.",
                "Press Bugs at the top right to see the problems the app ran into, and send the issues.txt file in.",
            ],
        },
    }.Select(x => x with { Group = StepByStep }).ToList();

    // ───────────────────────────── Tab 2: What you can do ─────────────────────────────

    /// <summary>What you can ask Claude in the chat, with examples to click.</summary>
    public static IReadOnlyList<HelpSection> AllSections { get; } =
    [
        new("Look up an item",
            "Scan a barcode, or type a UPC or name in the box at the top. The item box shows price, cost, deposit, stock, margin (GM%) and the last 4 weeks of sales. Or ask Claude.",
            ["What's the price of Lays Classic 235g?", "Look up 060410079591"]),
        new("Check stock",
            "How many eStream thinks you have on hand.",
            ["How many cans of Coke 355ml are in stock?", "How much milk do we have?"]),
        new("List a whole brand",
            "Every item with a brand or word in its name.",
            ["Show me all the Lays items", "How many Pepsi items do we carry?"]),
        new("Sales of one item",
            "How much of an item sold, day by day.",
            ["How many Coke 2L did we sell this week?"]),
        new("Change prices and costs",
            "New prices, \"2 for\" deals, case costs, deposits, eco fees or shelf codes. One item: the app asks \"May I use the mouse and keyboard?\" and changes it when you press Yes. " +
            "Several items: they go in Pending changes first, and SAVE puts them in eStream. Claude warns you if the item is in a mix match group or on special.",
            ["Set Coke 2L to $3.79", "Make Kraft Dinner 2 for $4", "Change the case cost of Pepsi 2L to $21.60"]),
        new("Work out a price",
            "Claude does the margin math and rounds to your price endings (Settings > Pricing).",
            ["What should I charge with a 30% markup on a $4.29 cost?", "Price Doritos at a 35% margin"]),
        new("Add a new item",
            "Claude fills in one new item from the barcode and name, shows you the values, and the app asks you before making it. For several (from a receipt), use New item… on the Building tab.",
            ["Add barcode 062022120001 as a new item: Jones cream soda 355 ml"]),
        new("Read a receipt or invoice",
            "Drop, paste or Attach a photo or PDF in the chat box and press Send. Claude reads each line and matches it to your items, then it goes to the Building tab. " +
            "Short words on receipts (CR CHSE = CREAM CHEESE) are written out; add your own to receipt-abbreviations.txt in the app's folder (like CHSE = CHEESE), then restart.",
            ["Read this receipt", "What did this receipt cost in total?"]),
        new("Questions about past receipts",
            "Claude can answer from receipts already read, without the picture: what you paid, which ones aren't posted yet.",
            ["What did we pay for Lays on the last receipt?", "Which receipts still need a stock sheet?"]),
        new("Stock counts",
            "Tell Claude what you counted, or send a photo of a count sheet, to see over/short. Claude can put them on the Stock counts list and make the stock sheet (you still post it).",
            ["I counted 24 Coke 2L and 10 Pepsi 2L", "Make a stock sheet from my counts"]),
        new("Stock reports",
            "Items with negative stock, zero stock, below their minimum or above their max. The full list goes on the Reports tab.",
            ["Which items are negative?", "What's below minimum?", "What's out of stock?"]),
        new("Store reports",
            "Suggested orders by vendor, margin checks (items selling below cost first), stock value by category, mix match groups, specials and pending price batches.",
            ["What should I order from Pepsi?", "Which items lose money?", "What's on special right now?"]),
        new("eStream stock sheets",
            "See the stock sheets in eStream and what's over or short on one. Claude only looks: you post a sheet yourself.",
            ["Show me the open stock sheets", "What's short on stock sheet 12?"]),
        new("Shelf labels",
            "Every price change goes on a list of shelf labels to print. Claude can queue them in eStream; you print them from Labels Print in eStream.",
            ["Queue the shelf labels in eStream"]),
        new("Deposit and eco-fee codes",
            "eStream's deposit and levy codes with their amounts.",
            ["What are the deposit codes?"]),
        new("Check changes without saving (dry run)",
            "Run in Pending changes types the changes into eStream to check them, then throws them away. SAVE does this check by itself, so you rarely need it. Don't touch the mouse or keyboard while it runs.",
            ["Do a dry run of the pending changes"]),
        new("What Claude can't do",
            "Claude can't press SAVE, post a stock sheet, or press Done/Delete on a receipt. Those are always your buttons. If Claude gets mixed up, press New chat.",
            []),
    ];

    // ───────────────────────────── Tab 3: The tabs ─────────────────────────────

    /// <summary>The app's tabs, the top bar, Settings and the words it uses, in very simple terms.</summary>
    public static IReadOnlyList<HelpSection> TabSections { get; } = new HelpSection[]
    {
        new("The top bar",
            "The box at the top: scan a barcode or type a UPC or name to see the item. The dots show if eStream and Claude are connected (green is good). " +
            "? (or F1) opens this help. Bugs lists problems the app ran into, to send in.",
            []),
        new("Assistant tab",
            "The chat with Claude. Type a question and press Enter, or drop, paste or Attach… a receipt (photo, PDF or CSV) and press Send. " +
            "Stop cancels, Retry sends again, New chat starts over. The cost estimate shows what the chat has cost so far.",
            []),
        new("Building tab: the receipt list",
            "On the left: every receipt being worked on (the tab shows how many). Each says what's left: questions, stock sheet made, posted. " +
            "Post (green) posts a receipt's made stock sheet. Rename gives it your own name, which also goes on the stock sheet. " +
            "Done files it away; Delete throws it out. This tab doesn't use Claude.",
            []),
        new("Building tab: the receipt and its questions",
            "Receipt, Stock Sheet and Split pick what you see (Split: the receipt on top, the rows below). − and + or Ctrl+scroll zoom. " +
            "The row being asked about is highlighted: yellow = barcode not found, green = a number Claude couldn't read, blue = anything else. " +
            "The question card: OK accepts, ↶ Undo takes back the answer, ◀ Back and Later ▶ move between questions, Leave it out keeps a row off the sheet, New item… makes an unknown barcode. " +
            "In the rows list, Ask again undoes a row and Put back returns a row you left out. " +
            "The four buttons: Add ticked to changes, Also set a new price, Export CSV… (a file only) and Make stock sheet….",
            []),
        new("Building tab: the item box and Pending changes",
            "Scan a barcode: the item box pops up in the middle with the item's cost, price, stock, min/max, sales and when it was last received. Close or Esc puts it away; the next scan brings it back. INACTIVE means it won't ring up: press Turn back on…. " +
            "Change… adds a change; New item… makes a barcode eStream doesn't know. " +
            "Pending changes (bottom right) holds every change waiting to go in: Edit or × a row, Run to check without saving, SAVE to put them in eStream, Clear to empty the list. " +
            "A big price jump needs Allow large change… on its row.",
            []),
        new("Stock counts tab",
            "Scan an item, type the count, press Enter. Import CSV… loads a UPC,Count file. \"Add to an earlier count\" adds up an item counted in two places. " +
            "Refresh on-hand reloads eStream's numbers. Then Check (changes nothing), Make stock sheet…, and Post… (NO UNDO). " +
            "The sheets the app made are listed here; Enter number… types in a sheet's number if the app couldn't tell it, Delete… takes off a sheet that was deleted in eStream.",
            []),
        new("Reports tab",
            "Lists to look at; nothing here changes eStream. Negative, zero, below minimum and above max stock; stock sheets; suggested orders; vendors; margin checks; " +
            "stock value by category; mix match groups; specials; pending price batches; and shelf labels. Export CSV… or Print… any of them. " +
            "Shelf labels to print: Queue in eStream… adds them to eStream's label queue; Clear list… once they're on the shelves.",
            []),
        new("History tab",
            "Everything the app did in eStream, with the date and time: each SAVE, stock sheet and dry run. Click a run to see its rows and log lines. " +
            "Filter by UPC, name or status; untick Dry runs to see only real changes.",
            []),
        new("Settings tab",
            "The app's setup. You won't need it day to day. Press Save settings after changing anything.\n" +
            "• Pricing: the margin Price from cost uses (one flat % or each category's target in eStream) and price endings like .99.\n" +
            "• Claude: the API key, which Claude model reads chats and receipts, and Test connection.\n" +
            "• eStream: the database connection, the scripts folder, and sheet or batch numbers the app must never touch.\n" +
            "• Share with Muse: copies of the item list and reports for Meta Muse, in a folder. Read-only.\n" +
            "• Muse receipt check (live): lets Muse ask which receipts are posted or still waiting. It can't change anything. Off until ticked.\n" +
            "• Scanner: how fast keys must come to count as a scan. Leave it alone unless scans go wrong.\n" +
            "• Refresh item names: re-reads every item name from eStream.",
            []),
        new("Words you'll see",
            "Stock sheet: eStream's list of how many you have. Making one changes nothing. " +
            "Post: puts the sheet's numbers into eStream's stock. NO UNDO. " +
            "SAVE: puts the Pending changes into eStream, after checking them. " +
            "Pending changes: changes waiting for SAVE. " +
            "Dry run: a check that saves nothing. " +
            "Inactive: switched off in eStream; won't ring up at the register. " +
            "GM%: gross margin, how much of the price is profit.",
            ["Make a stock sheet from my counts", "Show me the open stock sheets"]),
    }.Select(x => x with { Group = TheTabs }).ToList();

    public HelpWindow(Action<string> useExample)
    {
        InitializeComponent();
        _useExample = useExample;
        Guides.ItemsSource = GuideSections;
        Sections.ItemsSource = AllSections;
        Tabs.ItemsSource = TabSections;
        Loaded += (_, _) => SearchBox.Focus();
    }

    /// <summary>Every box on the help tabs that matches the search, best first.</summary>
    public static IReadOnlyList<HelpSection> Search(string query) =>
        HelpSearch.Find(GuideSections.Concat(AllSections).Concat(TabSections), query, s => s.Title,
            s => s.Text + " " + string.Join(" ", s.Steps) + " " + string.Join(" ", s.Examples));

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var query = SearchBox.Text.Trim();
        bool searching = query.Length > 0;
        var found = searching ? Search(query) : [];
        Results.ItemsSource = found;
        HelpTabs.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
        ResultsPanel.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
        NoResults.Visibility = searching && found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSearch.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        SearchBox.Focus();
    }

    private void Example_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string text })
        {
            _useExample(text);
            Close();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
