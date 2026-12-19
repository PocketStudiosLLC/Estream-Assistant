using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EstreamAssistant.Core.Counts;
using EstreamAssistant.Core.Data;
using EstreamAssistant.Core.Logging;
using EstreamAssistant.App.Services;
using EstreamAssistant.Core.Receipts;

namespace EstreamAssistant.App.ViewModels;

/// <summary>A receipt in the Pending tab's list.</summary>
public sealed partial class SavedReceiptCardViewModel(SavedReceipt record) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(Detail), nameof(StateText), nameof(Level))]
    private SavedReceipt _record = record;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(Level))]
    private bool _isDone;

    /// <summary>The receipt's stock sheet that can be posted now (made, not posted, not blocked); null = none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(Level), nameof(CanPost), nameof(PostToolTip))]
    private int? _postSheetId;

    /// <summary>Why the receipt's unposted sheet can't be posted from here (e.g. it came out wrong); null = it can.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    private string? _sheetProblem;

    public bool CanPost => PostSheetId is not null && !IsDone;
    public string PostToolTip => PostSheetId is int id ? $"Post stock sheet {id}: post check first, then type the number. NO UNDO." : "";

    public string Id => Record.Id;
    public string Title => Record.Title;
    public string Detail => $"{Record.Lines.Count} row{(Record.Lines.Count == 1 ? "" : "s")} · saved {Record.Saved:MMM d, h:mm tt}"
        + (Record.Name.Length > 0 && ReceiptNames.Title(Record.Store, Record.Date, Record.Source) is { Length: > 0 } auto ? $"\n{auto}" : "");
    public string StateText => IsDone ? "Done: ready to finish"
        : Record.NeedsOwner > 0 ? $"{Record.NeedsOwner} to do"
        : PostSheetId is not null ? "Stock sheet made"
        : SheetProblem is { } p ? p
        : "Ready for a stock sheet";
    public StatusLevel Level => IsDone ? StatusLevel.Ok : Record.NeedsOwner > 0 ? StatusLevel.Warn : StatusLevel.Unknown;
}

public static class IssueBrushes
{
    private static readonly Color Yellow = Color.FromRgb(0xF5, 0xC5, 0x42), Green = Color.FromRgb(0x30, 0xA4, 0x6C), Blue = Color.FromRgb(0x3E, 0x8B, 0xFF);
    private static Color Of(ReceiptIssue i) => i switch { ReceiptIssue.NotFound => Yellow, ReceiptIssue.Unreadable => Green, _ => Blue };
    private static Brush Make(Color c, byte alpha) { var b = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B)); b.Freeze(); return b; }
    public static Brush Stroke(ReceiptIssue i) => Make(Of(i), 0xFF);
    public static Brush Fill(ReceiptIssue i) => Make(Of(i), 0x38);
    public static Brush StrongFill(ReceiptIssue i) => Make(Of(i), 0x66);
    public static Brush Tint(ReceiptIssue i) => Make(Of(i), 0x26);

    public static ReceiptIssue? IssueOf(ReceiptLine l, ReceiptQuestion? q) => ReceiptIssues.Of(l, q);
    public static bool NoPriceRead(ReceiptLine l) => ReceiptIssues.NoPriceRead(l);
}

/// <summary>A row of the saved receipt highlighted on its picture: the band from Top to Bottom percent.</summary>
public sealed partial class HighlightViewModel(int line, double top, double bottom, string tip, bool exact = false,
    ReceiptIssue issue = ReceiptIssue.Other) : ObservableObject
{
    public ReceiptIssue Issue { get; } = issue;
    public Brush Stroke { get; } = IssueBrushes.Stroke(issue);
    public Brush Fill { get; } = IssueBrushes.Fill(issue);
    public Brush StrongFill { get; } = IssueBrushes.StrongFill(issue);
    // A little extra above and below: Claude's place is an estimate; the text reader's is exact, so just a sliver.
    private static double Pad(bool exact, double top, double bottom) => exact ? (bottom - top) * 0.15 : 0.8;
    public int Line { get; } = line;
    public string Tip { get; } = tip;
    public GridLength Above { get; } = new(Math.Max(0, top - Pad(exact, top, bottom)), GridUnitType.Star);
    public GridLength Band { get; } = new(Math.Max(0.3, bottom - top + 2 * Pad(exact, top, bottom)), GridUnitType.Star);
    public GridLength Below { get; } = new(Math.Max(0, 100 - bottom - Pad(exact, top, bottom)), GridUnitType.Star);
    [ObservableProperty] private bool _isCurrent;
}

/// <summary>One picture of the saved receipt (a photo, a strip of a long one, or a scanned page).</summary>
public sealed class SavedPictureViewModel(ImageSource? image, string label)
{
    public ImageSource? Image { get; } = image;
    public string Label { get; } = label;
    public bool HasLabel => Label.Length > 0;
    public ObservableCollection<HighlightViewModel> Highlights { get; } = [];
}

/// <summary>One row of the stock sheet being built from the saved receipt.</summary>
public sealed partial class SavedRowViewModel(ReceiptLine line, ReceiptQuestion? question, (bool Yes, int? Sheet) onSheet) : ObservableObject
{
    private static readonly CultureInfo Ca = CultureInfo.GetCultureInfo("en-CA");
    public ReceiptLine Line { get; } = line;
    public ReceiptQuestion? Question { get; } = question;
    public int Number => Line.Number;
    public string RowText => $"Row {Line.Number}";
    public string ReceiptText => Line.Input.Text
        + (Line.Qty is { } q ? $"  ·  qty {q.ToString("0.##", CultureInfo.InvariantCulture)}" : "")
        + (Line.Input.CasePrice is { } cp ? $"  ·  {cp.ToString("C2", Ca)}" : Line.Input.UnitPrice is { } up ? $"  ·  {up.ToString("C2", Ca)}/unit" : "");
    public string ItemText => Line.Item is { } i ? $"{i.Description}  (UPC {i.Upc})" : "";
    public string StockText => onSheet.Yes ? $"On stock sheet {onSheet.Sheet?.ToString(CultureInfo.InvariantCulture) ?? "(number unknown)"}"
        : Line.Input.Skipped ? "Left out"
        : Line.ReceivedUnits is { } r ? (Line.Status == ReceiptLineStatus.Inactive ? "Switched off in eStream (won't ring up). Make stock sheet asks to turn it back on. " : "")
          + $"Adds {r.ToString("0.##", CultureInfo.InvariantCulture)} unit{(r == 1 ? "" : "s")}"
          + (Line.ReceivedMath.Contains('×') || Line.ReceivedMath.Contains("owner") ? $" ({Line.ReceivedMath})" : "")
        : "";
    public bool NeedsYou => Question is not null;
    public ReceiptIssue? Issue { get; } = onSheet.Yes ? null : IssueBrushes.IssueOf(line, question);
    public Brush Tint => Issue is { } i ? IssueBrushes.Tint(i) : Brushes.Transparent;
    public Brush Edge => Issue is { } i ? IssueBrushes.Stroke(i) : Brushes.Transparent;

    /// <summary>Ticked: its new case cost (and a price from cost) goes to Pending changes with "Add ticked to changes".</summary>
    [ObservableProperty] private bool _isChecked;
    public bool CanCheck => Line.CanStageCost;
    public string CostText
    {
        get
        {
            if (Line.Item is not { } i || Line.UnitCost is not { } uc) return IssueBrushes.NoPriceRead(Line) ? "No price read: check it on the receipt." : "";
            var change = Line.CostChangePct is { } p && p != 0 ? $" ({(p > 0 ? "+" : "")}{p:0.#}%)" : " (same)";
            var cost = Line.NewCaseCost is { } cc ? $"Case cost {i.CaseCost.ToString("C2", Ca)} → {cc.ToString("C2", Ca)}" : $"Unit cost {uc.ToString("C2", Ca)}";
            var price = Line.ProposedPrice is { } pp ? $"  ·  price {i.Price.ToString("C2", Ca)} → {pp.ToString("C2", Ca)}" : $"  ·  price {i.Price.ToString("C2", Ca)}";
            return cost + change + price;
        }
    }
    /// <summary>The receipt's code, when it should become the item's Shelf Code in eStream (Costco).</summary>
    public string? NewShelfCode { get; init; }
    public string ShelfCodeText => NewShelfCode is { } c && Line.Item is { } i
        ? $"Shelf code {(i.ShelfCode.Trim().Length == 0 ? "none" : i.ShelfCode.Trim())} → {c}"
        : "";
    public bool IsLeftOut => Line.Input.Skipped && !onSheet.Yes;
    /// <summary>Answered by the owner (scan, pick, units) and not on a sheet yet: "Ask again" undoes the answers.</summary>
    public bool CanAskAgain => Line.Input.HasAnswers && !onSheet.Yes && !IsLeftOut;
    public string StatusText => onSheet.Yes ? "On sheet" : Line.Input.Skipped ? "Left out" : Line.WaitingForNewItem ? "New: SAVE it" : Question is null
        ? (Line.Status == ReceiptLineStatus.Inactive ? "Switched off" : "Ready")
        : Question.Kind switch
        {
            QuestionKind.ScanBarcode => "Scan barcode",
            QuestionKind.PickItem => "Pick item",
            QuestionKind.ReadLine => "Read it",
            QuestionKind.Quantity => "Quantity?",
            QuestionKind.Units => "Units?",
            _ => "Check it",
        };
    public StatusLevel Level => onSheet.Yes ? StatusLevel.Ok
        : Question is not null || Line.WaitingForNewItem || (Line.Status == ReceiptLineStatus.Inactive && !Line.Input.Skipped) ? StatusLevel.Warn
        : Line.Input.Skipped ? StatusLevel.Unknown : StatusLevel.Ok;
    [ObservableProperty] private bool _isCurrent;
}

/// <summary>
/// The Pending tab: receipts saved for later. Opening one shows its pictures and the stock sheet rows (one or both), and takes
/// the owner through what's missing one row at a time (scan a barcode, type a quantity, check a row), with the row
/// highlighted on the receipt. Nothing here uses Claude, so it costs no tokens. Making the stock sheet goes through
/// the same confirmation as everywhere else; posting stays on the Stock counts tab.
/// </summary>
public sealed partial class PendingReceiptsViewModel : ObservableObject
{
    private readonly SavedReceipts _saved;
    private readonly ItemLookupService _lookup;
    private readonly StockCounts? _counts;
    private readonly ReceiptFolder? _folder;
    private readonly AppLog _log;
    private readonly Func<IReadOnlyCollection<int>> _priceEndings;
    private ReceiptSession? _session;
    private SavedReceipt? _open;
    /// <summary>Rows found on the pictures by Windows' text reader, for rows Claude didn't place (row number → place).</summary>
    private IReadOnlyDictionary<int, LinePlace> _located = new Dictionary<int, LinePlace>();

    /// <summary>Reads the text lines on the receipt pictures (Windows' text reader; replaced in tests and demos).</summary>
    public Func<IReadOnlyList<ImageSource?>, Task<IReadOnlyList<OcrLine>>>? ReadText { get; init; }
    private IReadOnlyList<ReceiptQuestion> _questions = [];
    /// <summary>The tick boxes on the rows (row number → ticked), kept while the rows are rebuilt.</summary>
    private readonly Dictionary<int, bool> _ticks = [];

    /// <summary>Set by the app: a barcode scanned with nothing waiting for one (the item box, like a scan anywhere else).</summary>
    public Func<string, Task>? ShowItem { get; set; }
    /// <summary>Set by the app: shows an item in the item box without a chat message (a barcode or pick that answered a row).</summary>
    public Func<string, Task>? ShowItemCard { get; set; }

    /// <summary>Set by the app: the Pending changes list, for "Add ticked to changes" and new items.</summary>
    public Core.Changes.PendingChanges? Changes
    {
        get => _changes;
        set
        {
            if (_changes is not null) _changes.Changed -= OnChangesChanged;
            _changes = value;
            if (_changes is not null) _changes.Changed += OnChangesChanged;
        }
    }
    private Core.Changes.PendingChanges? _changes;

    /// <summary>Set by the app: opens the New item form filled in from these hints; true = it went into Pending changes.</summary>
    public Func<Core.Changes.NewItemHints, Task<bool>>? MakeNewItem { get; set; }

    /// <summary>The barcode just scanned for a row that isn't in eStream: New item… makes it. "" = none.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanNewItem))] private string _unknownBarcode = "";
    public bool CanNewItem => UnknownBarcode.Length > 0 && MakeNewItem is not null && Question?.WantsBarcode == true;

    /// <summary>The description of a new item waiting in Pending changes for this barcode (the row waits for SAVE).</summary>
    private string? PendingNewItem(string upc)
    {
        var digits = Core.Upc.UpcNormalizer.Normalize(upc).TrimStart('0');
        if (_changes is null || !long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var u)) return null;
        return _changes.Rows.FirstOrDefault(r => r.IsNew && r.Upc == u && r.Status != Core.Changes.RowStatus.Applied)?.Description;
    }

    /// <summary>
    /// Pending changes changed: a new item a row waits for may now be made (SAVE) or gone (removed), so those rows
    /// are matched again.
    /// </summary>
    private void OnChangesChanged(object? sender, EventArgs e) => OnUi(async () =>
    {
        if (_session is null || _changes is null || _changes.IsRunning) return;
        var recheck = _session.Lines.Where(l => l.Item is null && l.Input.Upc is { Length: > 0 } u
                                                && (l.WaitingForNewItem || PendingNewItem(u) is not null)).Select(l => l.Number).ToList();
        if (recheck.Count == 0) return;
        try
        {
            foreach (var n in recheck) await _session.UpdateLineAsync(n, i => i);
            Save();
            RefreshOpen();
        }
        catch (Exception ex) { _log.Error("Matching rows again after a new item failed", ex); }
    });
    /// <summary>Set by the app: the markup/margin for an item (Settings > Pricing: flat, or its category's target).</summary>
    public Func<Core.Models.Item, Task<Core.Pricing.DefaultRule>>? RuleFor { get; set; }
    /// <summary>Raised after rows were added to Pending changes.</summary>
    public event EventHandler? ChangesStaged;

    /// <summary>"Add ticked to changes" also sets a new price from the new cost (Settings > Pricing).</summary>
    [ObservableProperty] private bool _stagePrices = true;
    private int _currentLine;

    /// <summary>Items picked for a store's codes before (shared with the Assistant tab's receipt).</summary>
    public RememberedPicks? Remembered { get; init; }
    /// <summary>Receipt short words the name search writes out (the owner's file and the built-in list).</summary>
    public ReceiptAbbreviations Abbreviations { get; init; } = ReceiptAbbreviations.BuiltIn;

    public PendingReceiptsViewModel(SavedReceipts saved, ItemLookupService lookup, StockCounts? counts, ReceiptFolder? folder,
        AppLog log, Func<IReadOnlyCollection<int>> priceEndings)
    {
        _saved = saved;
        _lookup = lookup;
        _counts = counts;
        _folder = folder;
        _log = log;
        _priceEndings = priceEndings;
        saved.Changed += (_, _) => OnUi(RefreshList);
        if (counts is not null) counts.Changed += (_, _) => OnUi(() =>
        {
            RefreshList();
            if (_session is not null) RefreshOpen();
            MakeStockSheetCommand.NotifyCanExecuteChanged();
            ExportCsvCommand.NotifyCanExecuteChanged();
        });
        // A sheet deleted in eStream was taken off the list: its receipt rows are ready for a new sheet.
        if (counts is not null) counts.SheetRemoved += (_, id) => OnUi(() =>
        {
            int freed = 0;
            if (_session is not null && _open is not null)
            {
                freed = _session.ReleaseStockSheet(id);
                if (freed > 0) Save();
            }
            freed += _saved.ReleaseStockSheet(id, except: _open?.Id);
            if (freed > 0)
            {
                _log.Info($"Sheet {id} removed: {freed} receipt row(s) can go on a new stock sheet.");
                if (_session is not null) RefreshOpen();
                MakeStockSheetCommand.NotifyCanExecuteChanged();
            }
        });
        RefreshList();
    }

    /// <summary>Opens the receipt with this id (it was just moved here from the chat).</summary>
    public void Show(string id)
    {
        RefreshList();
        if (Receipts.FirstOrDefault(r => r.Id == id) is { } card) Selected = card;
    }

    /// <summary>Set by the window: a Yes/No question (title, text).</summary>
    public Func<string, string, bool> Confirm { get; set; } = (_, _) => false;

    /// <summary>The answer box should take the focus (a new question is showing).</summary>
    public event EventHandler? FocusAnswerRequested;

    public ObservableCollection<SavedReceiptCardViewModel> Receipts { get; } = [];
    public string TabHeader => Receipts.Count == 0 ? "  Building  " : $"  Building ({Receipts.Count})  ";
    public bool HasReceipts => Receipts.Count > 0;

    [ObservableProperty] private SavedReceiptCardViewModel? _selected;

    public bool HasOpen => _open is not null;

    private (int Ready, int ToDo) _openCounts;

    /// <summary>The receipt open now and its counts, for Muse's status check (read on the UI thread).</summary>
    public Core.Sharing.MuseOpenReceipt? OpenForMuse =>
        _open is { } o ? new Core.Sharing.MuseOpenReceipt(o.Id, o.Title, _openCounts.Ready, _openCounts.ToDo) : null;
    public bool ShowEmpty => !HasOpen;
    public string EmptyText => Receipts.Count == 0
        ? "No receipts yet.\n\nDrop a receipt in the chat on the Assistant tab. Once Claude has read it, it comes here: " +
          "scan the barcodes, check the rows, update costs and make the stock sheet."
        : _opening.Length > 0 ? _opening
        : "Pick a receipt on the left.";
    private string _opening = "";

    [ObservableProperty] private string _openTitle = "";

    /// <summary>The name box (Rename): "Superstore · Nov 25, 2026" or the owner's own name.</summary>
    [ObservableProperty] private string _nameText = "";
    [ObservableProperty] private bool _isRenaming;

    [RelayCommand]
    private void StartRename()
    {
        if (_open is null) return;
        NameText = _open.Title;
        IsRenaming = true;
    }

    /// <summary>Keeps the owner's name (also used for the eStream stock sheet comment); empty goes back to store and date.</summary>
    [RelayCommand]
    private void SaveName()
    {
        if (_open is null || _session is null) return;
        IsRenaming = false;
        var name = NameText.Trim();
        var auto = ReceiptNames.Title(_open.Store, _open.Date, _open.Source);
        if (name == _open.Title) return;
        try
        {
            _open = _saved.Rename(_open.Id, name == auto ? "" : name, DateTime.Now);
            _session.Name = _open.Name;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Status = "Couldn't rename it: " + ex.Message;
        }
        RefreshOpen();
    }

    [RelayCommand]
    private void CancelRename()
    {
        IsRenaming = false;
        if (_open is not null) NameText = _open.Title;
    }
    [ObservableProperty] private string _openSummary = "";
    [ObservableProperty] private string _status = "";

    public ObservableCollection<SavedPictureViewModel> Pictures { get; } = [];
    public ObservableCollection<SavedRowViewModel> Rows { get; } = [];
    public bool HasPictures => Pictures.Count > 0;
    /// <summary>A PDF the app couldn't draw in the receipt box: only the file to open.</summary>
    public bool HasPdfOnly => _open is { } o && Pictures.Count == 0 && !_drawingPdf && MissingPictures.Length == 0
        && o.Files.Any(f => f.StoredAs.Length > 0 && _saved.OriginalPath(o, f) is { } path && File.Exists(path));
    public bool NoPictures => _open is not null && Pictures.Count == 0 && !_drawingPdf && !HasPdfOnly;
    /// <summary>The receipt had pictures, but none of them (nor its original file) can be shown now. "" = not so.</summary>
    [ObservableProperty] private string _missingPictures = "";
    public string NoPicturesText => MissingPictures.Length > 0 ? MissingPictures : "No picture was saved with this receipt.";
    partial void OnMissingPicturesChanged(string value) => OnPropertyChanged(nameof(NoPicturesText));
    /// <summary>The receipt's PDF is being drawn into the receipt box.</summary>
    public bool DrawingPdf => _drawingPdf;
    private bool _drawingPdf;

    /// <summary>Picture zoom: 1 = fit the width.</summary>
    [ObservableProperty] private double _zoom = 1.0;
    public string ZoomText => $"{Zoom * 100:0}%";
    partial void OnZoomChanged(double value) => OnPropertyChanged(nameof(ZoomText));

    // ----- The receipt box: the receipt, the stock sheet, or both (receipt on top) -----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReceiptView), nameof(IsSheetView), nameof(IsSplitView), nameof(ShowReceiptPane), nameof(ShowSheetPane),
        nameof(ReceiptRowHeight), nameof(SheetRowHeight), nameof(ShowZoom))]
    private PendingView _view = PendingView.Split;

    public bool IsReceiptView { get => View == PendingView.Receipt; set { if (value) ShowView(PendingView.Receipt); } }
    public bool IsSheetView { get => View == PendingView.Sheet; set { if (value) ShowView(PendingView.Sheet); } }
    public bool IsSplitView { get => View == PendingView.Split; set { if (value) ShowView(PendingView.Split); } }
    public bool ShowReceiptPane => View != PendingView.Sheet;
    public bool ShowSheetPane => View != PendingView.Receipt;
    public GridLength ReceiptRowHeight => ShowReceiptPane ? new(1, GridUnitType.Star) : new(0);
    public GridLength SheetRowHeight => ShowSheetPane ? new(1, GridUnitType.Star) : new(0);
    public bool ShowZoom => ShowReceiptPane && HasPictures;

    /// <summary>Shows one view, then scrolls the receipt and the rows to the row being worked on.</summary>
    public void ShowView(PendingView view)
    {
        View = view;
        // After the new layout: turning IsCurrent off and on scrolls each to it again (BringIntoView).
        OnUi(() =>
        {
            foreach (var r in Rows.Where(r => r.IsCurrent).ToList()) { r.IsCurrent = false; r.IsCurrent = true; }
            foreach (var h in Pictures.SelectMany(p => p.Highlights).Where(h => h.IsCurrent).ToList()) { h.IsCurrent = false; h.IsCurrent = true; }
        });
    }

    // The question being asked.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQuestion), nameof(ShowBarcode), nameof(BarcodeLabel), nameof(ShowNumber), nameof(ShowYes), nameof(NumberLabel),
        nameof(Candidates), nameof(HasCandidates), nameof(QuestionText), nameof(QuestionDetail), nameof(QuestionHeading), nameof(QuestionBullets), nameof(StepText), nameof(ShowAllDone), nameof(CanNewItem))]
    private ReceiptQuestion? _question;

    public bool HasQuestion => Question is not null;
    public bool ShowAllDone => _open is not null && Question is null;
    public bool ShowBarcode => Question?.WantsBarcode == true;
    public string BarcodeLabel => Question?.Kind == QuestionKind.PickItem ? "New or not listed? Scan its barcode" : "Barcode (scan or type)";
    public bool ShowNumber => Question?.WantsNumber == true;
    /// <summary>
    /// No separate Yes button any more: the units the app worked out are already in the box, so OK agrees and a typed
    /// number corrects it (the owner asked for one button).
    /// </summary>
    public bool ShowYes => false;
    public string NumberLabel => Question?.Kind switch
    {
        QuestionKind.Units or QuestionKind.Confirm => "Units that came in",
        _ => "Quantity on the receipt",
    };
    public string QuestionText => Question?.Text ?? "";
    public string QuestionDetail => Question?.Detail ?? "";
    public string QuestionHeading => Question?.Heading ?? "";
    public IReadOnlyList<string> QuestionBullets => Question?.Bullets ?? [];
    public string StepText
    {
        get
        {
            if (Question is null) return "";
            var i = _questions.ToList().FindIndex(q => q.Line == Question.Line);
            return $"{i + 1} of {_questions.Count} to do";
        }
    }
    public IReadOnlyList<ReceiptCandidateViewModel> Candidates =>
        Question?.Kind == QuestionKind.PickItem && _session?.Lines.FirstOrDefault(l => l.Number == Question.Line) is { } line
            ? line.Candidates.Select(c => new ReceiptCandidateViewModel(line.Number, c)).ToList()
            : [];
    public bool HasCandidates => Candidates.Count > 0;

    [ObservableProperty] private string _barcodeText = "";
    [ObservableProperty] private string _numberText = "";

    /// <summary>When there's nothing left to ask: what happens next.</summary>
    [ObservableProperty] private string _doneText = "";

    partial void OnSelectedChanged(SavedReceiptCardViewModel? value) => _ = OpenAsync(value);

    private void RefreshList()
    {
        var pending = _saved.Pending;
        foreach (var gone in Receipts.Where(c => pending.All(p => p.Id != c.Id)).ToList()) Receipts.Remove(gone);
        foreach (var r in pending)
        {
            var card = Receipts.FirstOrDefault(c => c.Id == r.Id);
            if (card is null) Receipts.Add(card = new SavedReceiptCardViewModel(r));
            else card.Record = r;
            card.IsDone = IsDone(r);
            (card.PostSheetId, card.SheetProblem) = SheetToPost(r);
        }
        if (_open is not null && pending.All(p => p.Id != _open.Id)) Close();
        OnPropertyChanged(nameof(TabHeader));
        OnPropertyChanged(nameof(HasReceipts));
        OnPropertyChanged(nameof(EmptyText));
    }

    /// <summary>
    /// The receipt's first stock sheet that is made but not posted, if the app can post it (Post on the card), else why
    /// not. Sheets the app doesn't know any more (deleted, taken off the list) are passed over.
    /// </summary>
    private (int? Id, string? Problem) SheetToPost(SavedReceipt r)
    {
        if (_counts is null) return (null, null);
        var sheets = _counts.Sheets;
        string? problem = null;
        foreach (var id in r.OnSheet.Values.Distinct().Order())
        {
            if (id is not int sheet) { problem ??= "Stock sheet made: enter its number on Stock counts"; continue; }
            var rec = sheets.FirstOrDefault(s => s.SheetId == sheet);
            if (rec is null || rec.Posted || rec.Gone) continue;
            if (_counts.PostBlockedReason(sheet) is null) return (sheet, null);
            problem ??= rec.Failed ? $"Sheet {sheet} is NOT right: see Stock counts" : $"Sheet {sheet}: see Stock counts";
        }
        return (null, problem);
    }

    /// <summary>Set by the app: the Stock counts tab's guarded POST (post check, typed number) for this sheet.</summary>
    public Func<int, Task>? PostSheet { get; set; }

    /// <summary>Post on a receipt card: the same guarded POST as the Stock counts tab, for the receipt's sheet.</summary>
    [RelayCommand]
    private async Task PostReceiptSheet(SavedReceiptCardViewModel? card)
    {
        if (card?.PostSheetId is not int id || PostSheet is null || _counts is null) return;
        if (_counts.IsRunning) { Status = "Wait: eStream is busy with another job."; return; }
        _log.Info($"Building tab: Post pressed for sheet {id} ({card.Title}).");
        await PostSheet(id);
        RefreshList();
        if (_session is not null) RefreshOpen();
    }

    /// <summary>Every row is on a posted stock sheet, left out, or inactive.</summary>
    private bool IsDone(SavedReceipt r)
    {
        var posted = (_counts?.Sheets ?? []).Where(s => s.Posted && s.SheetId is not null).Select(s => s.SheetId!.Value).ToHashSet();
        return r.Lines.Count > 0 && r.Lines.All(l => l.Input.Skipped || l.Status == ReceiptLineStatus.Inactive
            || (r.OnSheet.TryGetValue(l.Input.Line, out var id) && id is int sheet && posted.Contains(sheet)));
    }

    private async Task OpenAsync(SavedReceiptCardViewModel? card)
    {
        if (card is null) { Close(); return; }
        if (_open?.Id == card.Id) return;
        var record = _saved.Get(card.Id);
        if (record is null) return;
        var session = new ReceiptSession(_lookup, _priceEndings) { Remembered = Remembered, Abbreviations = Abbreviations, PendingNewItem = PendingNewItem };
        _opening = $"Opening {record.Title}…\nMatching its {record.Lines.Count} rows to eStream items.";
        OnPropertyChanged(nameof(EmptyText));
        try
        {
            // Matched again: an item added or a case size fixed in eStream since the receipt was saved shows up now.
            await Task.Run(() => session.RestoreAsync(record.Source, record.Lines.Select(l => l.Input).ToList(), record.OnSheet, record.Store, record.Date));
            session.Name = record.Name;
        }
        catch (Exception ex)
        {
            _log.Error($"Opening saved receipt {record.Id} failed", ex);
            _opening = "Couldn't read the items from eStream. Is the database there? Pick the receipt again in a moment.";
            OnPropertyChanged(nameof(EmptyText));
            if (Selected?.Id == card.Id) Selected = null; // so picking it again tries again
            return;
        }
        finally
        {
            if (_opening.StartsWith("Opening", StringComparison.Ordinal)) _opening = "";
            OnPropertyChanged(nameof(EmptyText));
        }
        if (Selected?.Id != card.Id) return; // the owner picked another one meanwhile
        _session = session;
        _open = record;
        Zoom = 1.0;
        Status = "";
        Pictures.Clear();
        MissingPictures = "";
        var shown = record.Pictures.Select(p => (p, Image: Load(_saved.PicturePath(record, p)))).ToList();
        foreach (var (p, image) in shown.Where(x => x.Image is not null)) Pictures.Add(new SavedPictureViewModel(image, p.Label));
        var missing = shown.Count(x => x.Image is null);
        if (missing > 0 && Pictures.Count == 0)
        {
            // The pictures the app saved can't be shown (deleted, or unreadable): fall back to the receipt's own file,
            // which is kept with it until the receipt is finished or deleted.
            _log.Warn($"Receipt {record.Id}: {missing} of {shown.Count} saved picture(s) can't be shown; trying the original file.");
            foreach (var f in record.Files.Where(f => f.StoredAs.Length > 0 && f.MediaType.StartsWith("image/", StringComparison.Ordinal)))
                if (_saved.OriginalPath(record, f) is { } orig && Load(orig) is { } img)
                    Pictures.Add(new SavedPictureViewModel(img, record.Files.Count > 1 ? f.FileName : ""));
        }
        else if (missing > 0)
        {
            // Some pictures are there: keep their numbers so the row highlights stay on the right picture.
            Pictures.Clear();
            foreach (var (p, image) in shown) Pictures.Add(new SavedPictureViewModel(image, image is null ? $"{p.Label} (picture missing)".Trim() : p.Label));
        }
        // No pictures (a PDF sent to Claude as it is, or the saved pictures are gone): draw the PDF's pages instead.
        var pdf = Pictures.Count == 0 ? record.Files.FirstOrDefault(f => f.StoredAs.Length > 0 && f.MediaType == ReceiptIngest.PdfType
                                                                         && _saved.OriginalPath(record, f) is { } fp && File.Exists(fp)) : null;
        if (Pictures.Count == 0 && pdf is null && (record.Pictures.Count > 0 || record.Files.Any(f => f.StoredAs.Length > 0)))
        {
            MissingPictures = $"This receipt's pictures are missing from {Path.Combine(_saved.PendingFolder, record.Id)}. " +
                              "The rows are all here: work from the paper receipt.";
            _log.Warn($"Receipt {record.Id}: no picture or original file left to show.");
        }
        _drawingPdf = pdf is not null;
        _located = new Dictionary<int, LinePlace>();
        _currentLine = 0;
        SetLastAnswered([]);
        RefreshOpen(advanceFrom: 0);
        OnPropertyChanged(nameof(HasOpen));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(HasPictures));
        OnPropertyChanged(nameof(ShowZoom));
        OnPropertyChanged(nameof(HasPdfOnly));
        OnPropertyChanged(nameof(NoPictures));
        OnPropertyChanged(nameof(DrawingPdf));
        FinishCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        if (pdf is not null && _saved.OriginalPath(record, pdf) is { } path) await ShowPdfAsync(record, path);
        else await LocateRowsAsync(record);
    }

    /// <summary>
    /// Rows Claude didn't say the place of (a receipt sent as a PDF): found on the pictures with Windows' text reader
    /// so the row being asked about is still highlighted. Nothing is sent to Claude.
    /// </summary>
    private async Task LocateRowsAsync(SavedReceipt record)
    {
        if (ReadText is null || Pictures.Count == 0 || _session is null) return;
        var missing = _session.Lines.Where(l => !l.Input.HasPosition && !l.Input.Skipped).Select(l => l.Input).ToList();
        if (missing.Count == 0) return;
        IReadOnlyList<OcrLine> text;
        try { text = await ReadText(Pictures.Select(p => p.Image).ToList()); }
        catch (Exception ex)
        {
            _log.Error("Finding receipt rows on the picture failed", ex);
            return;
        }
        if (_open?.Id != record.Id || text.Count == 0) return;
        _located = ReceiptLocator.Locate(missing, text);
        _log.Info($"Found {_located.Count} of {missing.Count} rows of {record.Title} on its picture with Windows' text reader.");
        RefreshOpen();
    }

    private async Task ShowPdfAsync(SavedReceipt record, string path)
    {
        var pages = await Task.Run(() => PdfPictures.PagesAsync(path, (m, ex) => _log.Error(m, ex)));
        if (_open?.Id != record.Id) return; // another receipt was opened meanwhile
        _drawingPdf = false;
        for (int i = 0; i < pages.Count; i++)
            Pictures.Add(new SavedPictureViewModel(pages[i], pages.Count > 1 ? $"page {i + 1} of {pages.Count}" : ""));
        OnPropertyChanged(nameof(HasPictures));
        OnPropertyChanged(nameof(ShowZoom));
        OnPropertyChanged(nameof(HasPdfOnly));
        OnPropertyChanged(nameof(NoPictures));
        OnPropertyChanged(nameof(DrawingPdf));
        RefreshOpen();
        await LocateRowsAsync(record);
    }

    private void Close()
    {
        _session = null;
        _open = null;
        _drawingPdf = false;
        _located = new Dictionary<int, LinePlace>();
        _questions = [];
        _ticks.Clear();
        Question = null;
        Pictures.Clear();
        Rows.Clear();
        OpenTitle = OpenSummary = DoneText = NameText = "";
        IsRenaming = false;
        OnPropertyChanged(nameof(HasOpen));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(HasPictures));
        OnPropertyChanged(nameof(ShowZoom));
        OnPropertyChanged(nameof(HasPdfOnly));
        OnPropertyChanged(nameof(NoPictures));
        OnPropertyChanged(nameof(ShowAllDone));
        FinishCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        MakeStockSheetCommand.NotifyCanExecuteChanged();
        ExportCsvCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Rebuilds the rows, highlights and questions from the session. <paramref name="advanceFrom"/>: ask the next question after this row.</summary>
    private void RefreshOpen(int? advanceFrom = null)
    {
        if (_session is null || _open is null) return;
        var lines = _session.Lines;
        var onSheet = _session.LinesOnStockSheets;
        _questions = ReceiptQuestions.For(lines, onSheet);

        if (advanceFrom is int from)
            _currentLine = (_questions.FirstOrDefault(q => q.Line > from) ?? _questions.FirstOrDefault())?.Line ?? 0;
        var question = _questions.FirstOrDefault(q => q.Covers(_currentLine));

        Rows.Clear();
        foreach (var l in lines)
        {
            var row = new SavedRowViewModel(l, _questions.FirstOrDefault(q => q.Covers(l.Number)),
                onSheet.TryGetValue(l.Number, out var sheet) ? (true, sheet) : default)
                {
                    IsCurrent = l.Number == _currentLine,
                    NewShelfCode = _session?.ShelfCodeToRecord(l),
                };
            // Ticked by default: ready rows whose cost changed (same cost = nothing to update).
            row.IsChecked = row.CanCheck && (_ticks.TryGetValue(l.Number, out var t) ? t
                : l.Status == ReceiptLineStatus.Ready && l.CostChangePct is { } pct && pct != 0);
            _ticks[l.Number] = row.IsChecked;
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(SavedRowViewModel.IsChecked)) return;
                _ticks[row.Number] = row.IsChecked;
                StageTickedCommand.NotifyCanExecuteChanged();
            };
            Rows.Add(row);
        }

        foreach (var p in Pictures) p.Highlights.Clear();
        foreach (var l in lines)
        {
            var q = _questions.FirstOrDefault(x => x.Covers(l.Number));
            bool exact = !l.Input.HasPosition;
            LinePlace? place = l.Input.HasPosition ? new LinePlace(l.Input.Picture, l.Input.Top, l.Input.Bottom)
                : _located.TryGetValue(l.Number, out var found) ? found : null;
            var issue = onSheet.ContainsKey(l.Number) ? null : IssueBrushes.IssueOf(l, q);
            if ((issue is null && l.Number != _currentLine) || place is not { } at || at.Picture > Pictures.Count) continue;
            var tip = q?.Text ?? (issue == ReceiptIssue.Unreadable ? $"Row {l.Number}: no price read. Check it on the receipt." : $"Row {l.Number}");
            Pictures[at.Picture - 1].Highlights.Add(new HighlightViewModel(l.Number, at.Top, at.Bottom, tip, exact, issue ?? ReceiptIssue.Other)
                { IsCurrent = l.Number == _currentLine });
        }

        OpenTitle = _open.Title;
        if (!IsRenaming) NameText = _open.Title;
        var done = lines.Count(l => onSheet.ContainsKey(l.Number));
        var ready = lines.Count(l => !onSheet.ContainsKey(l.Number) && !l.Input.Skipped && l.Item is not null && l.ReceivedUnits > 0
                                     && _questions.All(q => !q.Covers(l.Number)));
        _openCounts = (ready, _questions.Count);
        OpenSummary = string.Join(" · ", new[]
        {
            $"{lines.Count} rows",
            _questions.Count > 0 ? $"{_questions.Count} to do" : "",
            ready > 0 ? $"{ready} ready" : "",
            done > 0 ? $"{done} on a stock sheet" : "",
        }.Where(s => s.Length > 0));

        var isDone = _counts is not null && _session.IsDoneWith(_counts.Sheets);
        DoneText = isDone ? "All done: every row is on a posted stock sheet (or left out). Press Done to file the receipt in Receipts\\Done."
            : _questions.Count == 0 && ready > 0 ? $"Nothing left to ask. Make the stock sheet for the {ready} ready row{(ready == 1 ? "" : "s")}."
            : _questions.Count == 0 && onSheet.Count > 0 ? "The stock sheet is made. Press Post beside the receipt on the left (the stock changes then), then press Done here."
            : _questions.Count == 0 ? "Nothing left to ask, and no row can go on a stock sheet. Press Done to file the receipt."
            : "";

        BarcodeText = "";
        NumberText = "";
        if (question?.Line != Question?.Line) UnknownBarcode = ""; // a barcode scanned for another row
        Question = null; // re-raise even when it's the same question with new numbers
        Question = question;
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(UndoTip));
        // "This item adds 12 units?": 12 is already in the box, so OK agrees.
        if (question?.Suggested is decimal suggested) NumberText = suggested.ToString("0.##", CultureInfo.InvariantCulture);
        MakeStockSheetCommand.NotifyCanExecuteChanged();
        ExportCsvCommand.NotifyCanExecuteChanged();
        StageTickedCommand.NotifyCanExecuteChanged();
        FinishCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        if (question is not null) FocusAnswerRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A barcode scanned while the Building tab is showing: it answers the current question, else shows the item.</summary>
    public async Task HandleScanAsync(string code)
    {
        if (Question?.WantsBarcode == true)
        {
            BarcodeText = code;
            // A row that also needs a quantity waits for it (the owner types it, then presses Enter).
            if (!(Question.Kind == QuestionKind.ReadLine && NumberText.Trim().Length == 0)) await Answer();
            else
            {
                // Waiting for the count: the item box shows what was scanned meanwhile (hand-off 7: nothing came up).
                if (ShowItemCard is not null) _ = ShowItemCard(code);
                FocusAnswerRequested?.Invoke(this, EventArgs.Empty);
            }
            return;
        }
        // Nothing waiting for a barcode: show the item in the item box.
        if (ShowItem is not null) await ShowItem(code);
        else Status = _open is null ? "Pick a receipt first." : $"Scanned {code}, but no row on this receipt is waiting for a barcode right now.";
    }

    [RelayCommand]
    private async Task Answer()
    {
        if (_session is null || Question is not { } q) return;
        Status = "";
        decimal? number = null;
        if (NumberText.Trim().Length > 0)
        {
            if (!decimal.TryParse(NumberText.Trim(), NumberStyles.Number, CultureInfo.CurrentCulture, out var n)
                && !decimal.TryParse(NumberText.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out n) || n <= 0 || n > 100_000)
            {
                Status = "Type the number as digits, e.g. 2 or 24.";
                return;
            }
            number = n;
        }
        long? upc = null;
        string? itemName = null;
        if (q.WantsBarcode && BarcodeText.Trim().Length > 0)
        {
            var found = await _lookup.LookupUpcAsync(BarcodeText.Trim());
            if (found.Item is null)
            {
                UnknownBarcode = Core.Upc.UpcNormalizer.Normalize(BarcodeText.Trim());
                Status = MakeNewItem is null
                    ? $"No item in eStream has barcode {BarcodeText.Trim()}. Add it in eStream first, then scan it again, or press Leave it out."
                    : $"No item in eStream has barcode {BarcodeText.Trim()}. Press New item… to make it, scan another barcode, or press Leave it out.";
                BarcodeText = "";
                FocusAnswerRequested?.Invoke(this, EventArgs.Empty);
                return;
            }
            upc = found.Item.Upc;
            itemName = found.Item.Description;
            if (ShowItemCard is not null) _ = ShowItemCard(BarcodeText.Trim());
        }

        Func<ReceiptLineInput, ReceiptLineInput>? change = q.Kind switch
        {
            QuestionKind.ScanBarcode or QuestionKind.PickItem when upc is { } u => i => i with { Upc = u.ToString(CultureInfo.InvariantCulture) },
            QuestionKind.ReadLine when upc is { } u && number is { } qty => i => i with
            {
                Upc = u.ToString(CultureInfo.InvariantCulture),
                Qty = qty,
                Readable = true,
                Text = i.Text.Trim().Length > 0 ? i.Text : itemName ?? "",
            },
            QuestionKind.Quantity when number is { } qty => i => i with { Qty = qty },
            QuestionKind.Units or QuestionKind.Confirm when number is { } units => i => i with { Units = units, Confirmed = true },
            _ => null,
        };
        if (change is null)
        {
            Status = q.Kind switch
            {
                QuestionKind.ReadLine when upc is null => "Scan or type the item's barcode too.",
                QuestionKind.ReadLine => "Type how many came in too.",
                QuestionKind.Confirm => "Press \"Yes, it's right\", or type the units that came in.",
                _ when q.WantsBarcode => "Scan the barcode, or type it in the box.",
                _ => "Type the number first.",
            };
            FocusAnswerRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        // One barcode or pick answers every row with the same item.
        await ChangeAsync(q.Kind is QuestionKind.ScanBarcode or QuestionKind.PickItem ? q.Lines : [q.Line], change);
    }

    /// <summary>
    /// New item… for the barcode just scanned: the form is filled in from this row (name, cost, Costco's item number as
    /// the shelf code). Once it's in Pending changes the row (and the rows with the same item) waits for SAVE.
    /// </summary>
    [RelayCommand]
    private async Task NewItem()
    {
        if (_session is null || _open is null || MakeNewItem is null || Question is not { WantsBarcode: true } q || UnknownBarcode.Length == 0) return;
        var line = _session.Lines.FirstOrDefault(l => l.Number == q.Line);
        var input = line?.Input;
        var code = input?.Code?.Trim();
        var barcode = UnknownBarcode;
        var hints = new Core.Changes.NewItemHints
        {
            Upc = barcode,
            Name = input?.Text ?? "",
            CasePrice = input?.CasePrice,
            UnitPrice = input?.CasePrice is null ? input?.UnitPrice : null,
            // Costco's item number is the store's shelf code; a printed code that's the barcode itself isn't one.
            ShelfCode = ReceiptSession.PrintsShelfCodes(_session.Store) && code is { Length: > 0 }
                        && code.TrimStart('0') != barcode.TrimStart('0') ? code : null,
            Reason = $"New, from {_open.Title}",
        };
        if (!await MakeNewItem(hints)) return;
        UnknownBarcode = "";
        Status = "";
        // Every row with the same item (one question can cover several) waits for this new item.
        await ChangeAsync(q.Kind is QuestionKind.ScanBarcode or QuestionKind.PickItem ? q.Lines : [q.Line], i => i with
        {
            Upc = barcode,
            Readable = true,
            Text = i.Text.Trim().Length > 0 ? i.Text : hints.Name,
        });
    }

    [RelayCommand]
    private Task Yes() => Question is { Kind: QuestionKind.Confirm } q ? ChangeAsync(q.Line, i => i with { Confirmed = true }) : Task.CompletedTask;

    /// <summary>The row won't go on a stock sheet (not delivered, not stocked, or not in eStream).</summary>
    [RelayCommand]
    private Task LeaveOut() => Question is { } q ? ChangeAsync(q.Lines, i => i with { Skipped = true }) : Task.CompletedTask;

    [RelayCommand]
    private Task PutBack(SavedRowViewModel? row) =>
        row is { IsLeftOut: true } ? ChangeAsync(row.Number, i => i with { Skipped = false }, advance: false) : Task.CompletedTask;

    /// <summary>"Ask again" on a row: back to how it was read, so its question comes up again (hand-off 8: no way to undo a scan).</summary>
    [RelayCommand]
    private async Task AskAgain(SavedRowViewModel? row)
    {
        if (row is not { CanAskAgain: true }) return;
        await UndoAsync([row.Number]);
    }

    /// <summary>The rows the last answer changed (this session only): "Undo" on the question card asks them again.</summary>
    private IReadOnlyList<int> _lastAnswered = [];

    /// <summary>
    /// What Undo (beside the answer box) takes back: the row being asked, when it already has an answer (e.g. a scanned
    /// item, hand-off 9: row 5), else the rows the last answer changed.
    /// </summary>
    private IReadOnlyList<int> UndoRows()
    {
        if (_session is null) return [];
        var onSheet = _session.LinesOnStockSheets;
        if (Question is { } q && _session.Lines.FirstOrDefault(l => l.Number == q.Line) is { Input.HasAnswers: true } l && !onSheet.ContainsKey(l.Number))
            return [l.Number];
        return _lastAnswered;
    }
    public bool CanUndo => UndoRows().Count > 0;
    public string UndoTip => UndoRows() switch
    {
        [] => "",
        var rows when _session?.Lines.FirstOrDefault(l => l.Number == rows[0])?.Item is { } item && rows.Count == 1
            => $"Take {item.Description.Trim()} off row {rows[0]} and ask it again",
        var rows => $"Undo the answer on row {string.Join(", ", rows)} and ask again",
    };

    [RelayCommand]
    private Task Undo() => UndoAsync(UndoRows());

    private async Task UndoAsync(IReadOnlyList<int> rows)
    {
        if (_session is null || _open is null || rows.Count == 0) return;
        var onSheet = _session.LinesOnStockSheets;
        var undone = new List<int>();
        try
        {
            foreach (var n in rows.Where(n => !onSheet.ContainsKey(n)))
                if (await _session.UndoAnswersAsync(n) is not null) undone.Add(n);
            if (undone.Count > 0) Save();
        }
        catch (Exception ex)
        {
            _log.Error($"Saved receipt {_open.Id}: asking rows {string.Join(",", rows)} again failed", ex);
            Status = "Couldn't undo that: " + ex.Message;
            return;
        }
        SetLastAnswered([]);
        if (undone.Count == 0) { Status = "Nothing to undo on that row."; return; }
        _log.Info($"Saved receipt {_open.Id}: row {string.Join(", ", undone)} asked again (the owner's answers undone).");
        _currentLine = undone.Min();
        BarcodeText = "";
        NumberText = "";
        Status = $"Row {string.Join(", ", undone)} is back to how it was read. Answer it again.";
        RefreshOpen();
    }

    private void SetLastAnswered(IReadOnlyList<int> rows)
    {
        _lastAnswered = rows;
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(UndoTip));
    }

    [RelayCommand]
    private Task Pick(ReceiptCandidateViewModel? c)
    {
        if (c is null) return Task.CompletedTask;
        var upc = c.Candidate.Upc.ToString(CultureInfo.InvariantCulture);
        if (ShowItemCard is not null) _ = ShowItemCard(upc);
        return ChangeAsync(Question is { } q && q.Covers(c.Line) ? q.Lines : [c.Line], i => i with { Upc = upc });
    }

    /// <summary>Later: on to the next question; this one stays.</summary>
    [RelayCommand]
    private void Next() => Move(+1);

    [RelayCommand]
    private void Previous() => Move(-1);

    private void Move(int step)
    {
        if (_questions.Count == 0) return;
        var i = _questions.ToList().FindIndex(q => q.Covers(_currentLine));
        i = i < 0 ? 0 : (i + step + _questions.Count) % _questions.Count;
        _currentLine = _questions[i].Line;
        Status = "";
        RefreshOpen();
    }

    /// <summary>Clicking a row: ask its question, or just show where it is.</summary>
    [RelayCommand]
    private void GoToRow(SavedRowViewModel? row)
    {
        if (row is null) return;
        _currentLine = row.Number;
        Status = row.Question is null ? $"Row {row.Number}: {row.StockText}." : "";
        RefreshOpen();
    }

    private Task ChangeAsync(int line, Func<ReceiptLineInput, ReceiptLineInput> change, bool advance = true) =>
        ChangeAsync([line], change, advance);

    private async Task ChangeAsync(IEnumerable<int> lines, Func<ReceiptLineInput, ReceiptLineInput> change, bool advance = true)
    {
        if (_session is null || _open is null) return;
        var rows = lines.ToList();
        try
        {
            foreach (var line in rows) await _session.UpdateLineAsync(line, change);
            Save();
            // An answer (not Put back) can be undone from the question card.
            if (advance) SetLastAnswered(rows);
        }
        catch (Exception ex)
        {
            _log.Error($"Saved receipt {_open.Id}: updating rows {string.Join(",", rows)} failed", ex);
            Status = "Couldn't update that row: " + ex.Message;
            return;
        }
        RefreshOpen(advance ? rows.Max() : null);
    }

    private void Save()
    {
        if (_session is null || _open is null) return;
        try { _open = _saved.Update(_open.Id, _session.Source, _session.Lines, _session.LinesOnStockSheets, DateTime.Now); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _log.Error($"Saving receipt {_open.Id} failed", ex);
            Status = "Couldn't save the changes: " + ex.Message;
        }
    }

    /// <summary>The rows that can go on a stock sheet now: an item, units, nothing to ask, not on a sheet yet.</summary>
    private List<int> ReadyLines() => _session is null ? []
        : _session.Lines.Where(l => !_session.LinesOnStockSheets.ContainsKey(l.Number) && !l.Input.Skipped
                                    && l.Item is not null && l.ReceivedUnits > 0 && ReceiptQuestions.For(l) is null)
            .Select(l => l.Number).ToList();

    private bool CanMakeStockSheet() => _session is not null && _counts is { IsRunning: false } && ReadyLines().Count > 0;

    /// <summary>Set by the window: where to save a CSV (file name suggested; null = cancelled).</summary>
    public Func<string, string?> PickSaveFile { get; set; } = _ => null;

    private bool CanExportCsv() => _session is not null && ReadyLines().Count > 0;

    /// <summary>
    /// Saves the stock sheet the ready rows would make (UPC,Count: on hand + received) as a CSV, for eStream's import
    /// screens. It doesn't make a sheet or mark the rows.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanExportCsv))]
    private async Task ExportCsv()
    {
        if (_session is null || _open is null) return;
        var session = _session;
        var title = _open.Title;
        var rc = await Task.Run(() => session.ToReceivedCountsAsync(ReadyLines()));
        if (rc.Rows.Count == 0) { Status = "Nothing to export. " + string.Join(" ", rc.Problems.Take(3)); return; }
        var name = string.Concat(title.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) || ch == ':' ? '-' : ch)).Trim();
        var path = PickSaveFile($"{(name.Length > 0 ? name : "Receipt")} stock sheet {DateTime.Now:yyyy-MM-dd HHmm}.csv");
        if (path is null) return;
        try
        {
            // UPC,Count, CRLF, no BOM: the format eStream's import screens read.
            await File.WriteAllTextAsync(path, CountsCsv.Write(rc.Rows), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            _log.Info($"Stock sheet CSV saved: {title} -> {path} ({rc.Rows.Count} items)");
            var twelve = rc.Rows.Count(r => r.Upc.ToString(CultureInfo.InvariantCulture).Length == 12);
            Status = $"Saved {Path.GetFileName(path)} ({rc.Rows.Count} item{(rc.Rows.Count == 1 ? "" : "s")})."
                     + (_questions.Count > 0 ? $" {_questions.Count} row{(_questions.Count == 1 ? " isn't" : "s aren't")} in it yet." : "")
                     + (twelve > 0 ? $" Check the {twelve} 12-digit barcode{(twelve == 1 ? "" : "s")} after importing it in eStream." : "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error($"Saving the stock sheet CSV to {path} failed", ex);
            Status = "Couldn't save the file: " + ex.Message;
        }
    }

    /// <summary>Stage 1 for the ready rows (the owner confirms the counts first). Rows still waiting stay here for later.</summary>
    [RelayCommand(CanExecute = nameof(CanMakeStockSheet))]
    private async Task MakeStockSheet()
    {
        if (_session is null || _counts is null || _open is null) return;
        var ready = ReadyLines();
        if (_questions.Count > 0 && !Confirm("Make stock sheet",
                $"{_questions.Count} row{(_questions.Count == 1 ? " still needs" : "s still need")} you. Make the stock sheet with the " +
                $"{ready.Count} ready row{(ready.Count == 1 ? "" : "s")} now?\n\nThe others stay here, and can go on another sheet later."))
            return;
        var session = _session;
        // Inactive-report (2026-12-19): an item switched off in eStream can't ring up, and the sheet script leaves it out.
        // The owner decides: turn it back on first (New-EsStockSheet -Reactivate), or leave it off the sheet.
        var reactivate = ReceiptReactivation.Ask(session.Lines, ready, Confirm, _log);
        if (!reactivate.Yes) ready = ready.Except(reactivate.Lines).ToList();
        if (ready.Count == 0) { Status = "No stock sheet made: the only ready rows are switched off in eStream."; return; }
        var (run, rc) = await Task.Run(() => session.MakeStockSheetAsync(_counts, ready, reactivate: reactivate.Yes));
        Save();
        Status = run.Ok && run.SheetId is int id
            ? $"Stock sheet {id} made ({rc.Rows.Count - run.NotReactivated.Count} item{(rc.Rows.Count - run.NotReactivated.Count == 1 ? "" : "s")}). The stock isn't added yet: press Post beside the receipt on the left."
              + (run.Reactivated.Count > 0 ? $" Turned {run.Reactivated.Count} item{(run.Reactivated.Count == 1 ? "" : "s")} back on: {(run.Reactivated.Count == 1 ? "it rings" : "they ring")} up in about 3 minutes." : "")
              + (run.NotReactivated.Count > 0 ? $" {run.NotReactivated.Count} couldn't be turned back on and {(run.NotReactivated.Count == 1 ? "was" : "were")} left off." : "")
            : run.Message;
        // Costco item numbers the items don't have yet: the stock sheet only holds UPC and count, so the shelf codes go
        // to Pending changes (the item's Vendor tab) for SAVE.
        if (run.Ok && Changes is not null && session.ShelfCodeRequests(ready) is { Count: > 0 } codes)
        {
            var staged = (await Changes.StageAsync(codes)).Count(o => o.Staged);
            if (staged > 0)
            {
                Status += $" {staged} shelf code{(staged == 1 ? " is" : "s are")} in Pending changes: press SAVE.";
                ChangesStaged?.Invoke(this, EventArgs.Empty);
            }
        }
        RefreshOpen(advanceFrom: 0);
    }

    private List<int> TickedLines() => Rows.Where(r => r.IsChecked && r.CanCheck).Select(r => r.Number).ToList();

    private bool CanStageTicked() => _session is not null && Changes is not null && TickedLines().Count > 0;

    /// <summary>
    /// F5.6 on the Building tab: the ticked rows' new case costs (and a price from the new cost, with the margin in
    /// Settings) go to Pending changes. Nothing is saved in eStream until SAVE there.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanStageTicked))]
    private async Task StageTicked()
    {
        if (_session is null || Changes is null) return;
        var numbers = TickedLines();
        if (StagePrices && RuleFor is not null)
        {
            foreach (var row in Rows.Where(r => numbers.Contains(r.Number) && r.Line.Item is not null))
            {
                var rule = await RuleFor(row.Line.Item!);
                _session.ApplyPriceRule([row.Number], new PriceRule(rule.Mode, rule.Pct, ApplyEndings: true));
            }
        }
        var requests = _session.ToRequests(numbers, includePrice: StagePrices);
        if (requests.Count == 0) { Status = "Nothing to add: the ticked rows have no new cost."; return; }
        var outcomes = await Changes.StageAsync(requests);
        var staged = outcomes.Where(o => o.Staged).ToList();
        var skipped = outcomes.Where(o => !o.Staged).ToList();
        foreach (var n in numbers) _ticks[n] = false;
        Save();
        Status = (staged.Count > 0 ? $"Added {staged.Count} row{(staged.Count == 1 ? "" : "s")} to Pending changes below. Press SAVE to put them in eStream." : "")
            + string.Concat(skipped.Take(3).Select(o => $" Skipped {o.Description}: {o.Message}"));
        RefreshOpen();
        if (staged.Count > 0) ChangesStaged?.Invoke(this, EventArgs.Empty);
    }

    private bool CanFinish() => _open is not null;

    /// <summary>Files the receipt in Receipts\Done and takes it off the Pending tab (its lines stay for price questions).</summary>
    [RelayCommand(CanExecute = nameof(CanFinish))]
    private void Finish()
    {
        if (_open is null || _session is null) return;
        var done = _counts is not null && _session.IsDoneWith(_counts.Sheets);
        var notOnSheet = _session.Lines.Count(l => !_session.LinesOnStockSheets.ContainsKey(l.Number) && !l.Input.Skipped
                                                   && l.Status != ReceiptLineStatus.Inactive);
        var sheetsToPost = _session.LinesOnStockSheets.Values.OfType<int>().Distinct()
            .Where(id => _counts?.Sheets.Any(s => s.SheetId == id && s.Posted) != true).ToList();
        var warning = done ? "" :
            (notOnSheet > 0 ? $"\n\n{notOnSheet} row{(notOnSheet == 1 ? " isn't" : "s aren't")} on a stock sheet, so that stock won't be added." : "") +
            (sheetsToPost.Count > 0 ? $"\n\nStock sheet {string.Join(", ", sheetsToPost)} isn't posted yet: post it on the Stock counts tab." : "");
        if (!Confirm("Receipt done", $"Take {_open.Title} off the Building tab and file it in Receipts\\Done?{warning}"))
            return;
        try
        {
            var filed = _saved.Finish(_open.Id, _folder, DateTime.Now);
            Selected = null;
            Status = filed.Count > 0 ? $"Filed in Receipts\\Done: {string.Join(", ", filed)}." : "Done.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _log.Error($"Finishing saved receipt {_open.Id} failed", ex);
            Status = "Couldn't file the receipt: " + ex.Message;
        }
    }

    /// <summary>
    /// Deletes the receipt from the Pending tab (a mistake, a duplicate, or one that won't be done). Stock sheets
    /// already made from it stay in eStream; the receipt's file goes to Receipts\Done so the scan isn't lost.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanFinish))]
    private void Delete()
    {
        if (_open is null || _session is null) return;
        // Deleting the receipt never touches eStream: say which of its stock sheets are still waiting to be posted,
        // so a sheet nobody wants doesn't get posted by mistake later.
        var onSheets = _session.LinesOnStockSheets.Values.OfType<int>().Distinct().Order().ToList();
        var posted = onSheets.Where(id => _counts?.Sheets.Any(s => s.SheetId == id && s.Posted) == true).ToList();
        var waiting = onSheets.Except(posted).ToList();
        static string Sheets(IReadOnlyList<int> ids) => ids.Count == 1 ? $"Stock sheet {ids[0]} is" : $"Stock sheets {string.Join(", ", ids)} are";
        var note =
            (waiting.Count > 0
                ? $"\n\n{Sheets(waiting)} still waiting in eStream. If you don't want {(waiting.Count == 1 ? "it" : "them")}, delete " +
                  $"{(waiting.Count == 1 ? "it" : "them")} in eStream (Inventory > Stock Sheets) so nobody posts {(waiting.Count == 1 ? "it" : "them")} by mistake."
                : "") +
            (posted.Count > 0 ? $"\n\n{Sheets(posted)} already posted: that stock stays added." : "");
        if (!Confirm("Delete receipt", $"Delete {_open.Title} from the Building tab? Your answers for it are lost and Claude can't look up its prices any more.{note}"))
            return;
        try
        {
            var title = _open.Title;
            var filed = _saved.Discard(_open.Id, _folder, DateTime.Now);
            Selected = null;
            Status = $"Deleted {title}." + (filed.Count > 0 ? $" Its file is in Receipts\\Done: {string.Join(", ", filed)}." : "")
                + (waiting.Count > 0 ? $" {Sheets(waiting)} still in eStream, not posted: delete {(waiting.Count == 1 ? "it" : "them")} there if not wanted." : "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _log.Error($"Deleting saved receipt {_open.Id} failed", ex);
            Status = "Couldn't delete the receipt: " + ex.Message;
        }
    }

    /// <summary>A PDF without pictures: open it in the PC's PDF viewer.</summary>
    [RelayCommand]
    private void OpenOriginal()
    {
        if (_open?.Files.FirstOrDefault(f => f.StoredAs.Length > 0) is not { } f || _saved.OriginalPath(_open, f) is not { } path) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Status = "Couldn't open the file: " + ex.Message; }
    }

    [RelayCommand] private void ZoomIn() => Zoom = Math.Min(5, Zoom + 0.5);
    [RelayCommand] private void ZoomOut() => Zoom = Math.Max(1, Zoom - 0.5);

    private ImageSource? Load(string path)
    {
        if (!File.Exists(path)) { _log.Warn($"Receipt picture {path} isn't there any more."); return null; }
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex)
        {
            _log.Warn($"Couldn't show {path}: {ex.Message}");
            return null;
        }
    }

    private static void OnUi(Action a)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess()) a(); else d.BeginInvoke(a);
    }
}

/// <summary>What the Pending tab's receipt box shows.</summary>
public enum PendingView { Receipt, Sheet, Split }
