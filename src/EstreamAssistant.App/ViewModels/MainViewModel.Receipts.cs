using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EstreamAssistant.Core.Claude;
using EstreamAssistant.Core.Receipts;

namespace EstreamAssistant.App.ViewModels;

/// <summary>Receipts and invoices (spec 6.5): attach, send to Claude, the receipt table, Receipts\Done.</summary>
public sealed partial class MainViewModel
{
    private ReceiptSession? _receipt;
    private ReceiptIngest? _ingest;
    private ReceiptFolder? _receiptFolder;
    private Core.Counts.StockCounts? _counts;
    private SavedReceipts? _savedReceipts;

    /// <summary>
    /// Set once at startup by the app. <paramref name="counts"/>: for receipt → stock sheet.
    /// <paramref name="saved"/>: receipts saved for later (the Pending tab) and the lines of finished ones.
    /// </summary>
    public void UseReceipts(ReceiptSession session, ReceiptIngest ingest, ReceiptFolder folder, Core.Counts.StockCounts? counts = null,
        SavedReceipts? saved = null)
    {
        _receipt = session;
        _savedReceipts = saved;
        _counts = counts;
        if (counts is not null) counts.Changed += (_, _) => OnUi(() =>
        {
            ReceiptStockSheetCommand.NotifyCanExecuteChanged();
            TurnBackOnCommand.NotifyCanExecuteChanged();
            DropPicturesIfDone();
        });
        _ingest = ingest;
        _receiptFolder = folder;
        session.Changed += (_, _) => OnUi(() =>
        {
            RefreshReceipt();
            DropPicturesIfDone();
        });
        folder.FileArrived += (_, path) => OnUi(() => _ = AttachPathsAsync([path], ReceiptOrigin.Inbox, announce: true));
        Attachments.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasAttachments));
            OnPropertyChanged(nameof(ChatPlaceholder));
            SendChatCommand.NotifyCanExecuteChanged();
        };
    }

    /// <summary>Receipts that go with the next chat message.</summary>
    public ObservableCollection<AttachmentViewModel> Attachments { get; } = [];
    public bool HasAttachments => Attachments.Count > 0;

    public ObservableCollection<ReceiptLineViewModel> ReceiptLines { get; } = [];
    public bool HasReceipt => _receipt?.IsOpen == true;

    /// <summary>The receipt card replaces the item card while it's shown (Hide brings the item card back).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowItemArea), nameof(ReceiptRowHeight), nameof(HasScanList), nameof(CanShowReceipt))]
    private bool _showReceipt;

    public bool CanShowReceipt => HasReceipt && !ShowReceipt;

    public bool ShowItemArea => !ShowReceipt;
    public GridLength ReceiptRowHeight => ShowReceipt ? new GridLength(1.4, GridUnitType.Star) : new GridLength(0);

    [ObservableProperty] private string _receiptTitle = "";
    [ObservableProperty] private string _receiptSummary = "";

    /// <summary>Set by the window: the 📎 file picker. Returns the chosen paths.</summary>
    public Func<IReadOnlyList<string>> PickReceiptFiles { get; set; } = () => [];

    private void RefreshReceipt()
    {
        if (_receipt is null) return;
        var keep = ReceiptLines.ToDictionary(l => l.Number, l => l.IsChecked);
        var onSheet = _receipt.LinesOnStockSheets;
        ReceiptLines.Clear();
        foreach (var l in _receipt.Lines)
            ReceiptLines.Add(new ReceiptLineViewModel(l, keep.TryGetValue(l.Number, out var c) ? c : l.Status == ReceiptLineStatus.Ready,
                onSheet.TryGetValue(l.Number, out var sheet) ? (true, sheet) : default));
        foreach (var l in ReceiptLines) l.PropertyChanged += (_, _) => StageReceiptCommand.NotifyCanExecuteChanged();

        var files = _receipt.Files;
        ReceiptTitle = "RECEIPT" + (_receipt.Title.Length > 0 ? " · " + _receipt.Title : files.Count > 0 ? " · " + files[0].FileName : "");
        var lines = _receipt.Lines;
        ReceiptSummary = lines.Count == 0
            ? (files.Count > 0 ? "Waiting for Claude to read it…" : "")
            : string.Join(" · ", new[]
            {
                Count(lines, ReceiptLineStatus.Ready, "ready"),
                Count(lines, ReceiptLineStatus.Check, "to check"),
                Count(lines, ReceiptLineStatus.NeedsChoice, "to pick"),
                Count(lines, ReceiptLineStatus.NoMatch, "not found"),
                Count(lines, ReceiptLineStatus.Unreadable, "unreadable"),
                Count(lines, ReceiptLineStatus.Inactive, "inactive"),
            }.Where(s => s.Length > 0));

        if (HasReceipt && !_wasReceiptOpen) ShowReceipt = true;
        if (!HasReceipt) ShowReceipt = false;
        _wasReceiptOpen = HasReceipt;
        OnPropertyChanged(nameof(HasReceipt));
        OnPropertyChanged(nameof(CanShowReceipt));
        StageReceiptCommand.NotifyCanExecuteChanged();
        FinishReceiptCommand.NotifyCanExecuteChanged();
        ReceiptStockSheetCommand.NotifyCanExecuteChanged();
        SaveReceiptForLaterCommand.NotifyCanExecuteChanged();
    }

    private bool _wasReceiptOpen;

    private static string Count(IReadOnlyList<ReceiptLine> lines, ReceiptLineStatus s, string label)
    {
        var n = lines.Count(l => l.Status == s);
        return n == 0 ? "" : $"{n} {label}";
    }

    /// <summary>Drag/drop, 📎 and the Receipts folder. Nothing is sent until the owner presses Send.</summary>
    public async Task AttachPathsAsync(IReadOnlyList<string> paths, ReceiptOrigin origin, bool announce = false)
    {
        if (_ingest is null) return;
        foreach (var path in paths)
        {
            if (CsvReceipts.IsCsv(path))
            {
                var o = origin == ReceiptOrigin.File && _receiptFolder is not null && IsInFolder(path, _receiptFolder.Inbox) ? ReceiptOrigin.Inbox : origin;
                await ImportCsvAsync(path, o);
                continue;
            }
            if (Attachments.Any(a => string.Equals(a.File.SourcePath, path, StringComparison.OrdinalIgnoreCase))) continue;
            if (Attachments.Count >= ClaudeChatService.MaxAttachments)
            {
                Add(FeedKind.Error, $"At most {ClaudeChatService.MaxAttachments} receipt pages can go in one message. Send these first.");
                break;
            }
            try
            {
                // A file dropped from the Receipts folder counts as an Inbox file (it gets moved when done).
                var o = origin == ReceiptOrigin.File && _receiptFolder is not null && IsInFolder(path, _receiptFolder.Inbox) ? ReceiptOrigin.Inbox : origin;
                var f = await Task.Run(() => _ingest.LoadFileAsync(path, o));
                Attachments.Add(new AttachmentViewModel(f));
                if (announce)
                    Add(FeedKind.App, $"New receipt in the Receipts folder: {f.FileName}. Press Send to have Claude read it, or say what to do with it.");
            }
            catch (ReceiptException ex)
            {
                Add(FeedKind.Error, ex.Message);
            }
            catch (Exception ex)
            {
                _log.Error($"Attaching receipt {path} failed", ex);
                Add(FeedKind.Error, $"Couldn't open {Path.GetFileName(path)}. Is it still being copied? Try again in a moment.");
            }
        }
        FocusChatBoxRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// A CSV of receipt lines or a price list: read by the app (no Claude, no pictures). One receipt opens in the
    /// receipt table; a file with several asks which one. A CSV from the Receipts folder moves to Receipts\Done once
    /// read (add it again from there for its other receipts).
    /// </summary>
    private async Task ImportCsvAsync(string path, ReceiptOrigin origin)
    {
        var name = Path.GetFileName(path);
        CsvImport import;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) { Add(FeedKind.Error, $"{name} isn't there any more."); return; }
            if (info.Length > CsvReceipts.MaxBytes) { Add(FeedKind.Error, $"{name} is too big ({info.Length / 1024 / 1024} MB)."); return; }
            var text = await File.ReadAllTextAsync(path);
            import = CsvReceipts.Read(text, name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error($"Reading CSV {path} failed", ex);
            Add(FeedKind.Error, $"Couldn't open {name}. Is it open in Excel? Close it there and try again.");
            return;
        }
        if (import.Problem is { } problem) { Add(FeedKind.Error, problem); return; }
        if (import.Documents.Count == 0) { Add(FeedKind.Error, $"{name} has no receipt lines or prices in it."); return; }

        if (origin == ReceiptOrigin.Inbox && _receiptFolder is not null)
        {
            try { _receiptFolder.MarkHandled(new ReceiptFile(name, "text/csv", [], ReceiptOrigin.Inbox, path), DateTime.Now); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.Error($"Filing CSV {path} failed", ex); }
        }

        if (import.Documents.Count == 1)
        {
            await OpenCsvDocumentAsync(import.Documents[0]);
            return;
        }
        var opened = _savedReceipts?.All.Select(r => r.Source).ToHashSet(StringComparer.Ordinal) ?? [];
        var choices = import.Documents.Select((d, i) => new FeedChoice(i + 1, d.Title,
            d.Summary + (opened.Contains(d.Source) ? " · opened before" : ""), null, Run: () => OpenCsvDocumentAsync(d))).ToList();
        _activeChoices = choices;
        Add(FeedKind.App, $"{name} has {import.Documents.Count} receipts. Which one?", choices);
    }

    /// <summary>One receipt or price list from a CSV into the receipt table.</summary>
    private async Task OpenCsvDocumentAsync(CsvDocument doc)
    {
        if (_receipt is null) return;
        if (_receipt.IsOpen)
        {
            Add(FeedKind.Error, "A receipt is still being read in the chat. Wait for it to move to the Building tab, then add the CSV again.");
            return;
        }
        if (doc.Lines.Count > ReceiptSession.MaxLines)
        {
            Add(FeedKind.Error, $"{doc.Title} has {doc.Lines.Count} lines. At most {ReceiptSession.MaxLines} fit on one receipt.");
            return;
        }
        IsBusy = true;
        try
        {
            _receipt.SetInfo(doc.Store, doc.Date);
            await Task.Run(() => _receipt.SetLinesAsync(doc.Source, doc.Lines));
        }
        catch (Exception ex)
        {
            _log.Error($"Opening {doc.Source} failed", ex);
            _receipt.Finish();
            Add(FeedKind.Error, "Couldn't match the lines to eStream items. Is the database there? Try again in a moment.");
            return;
        }
        finally
        {
            IsBusy = false;
        }
        var lines = _receipt.Lines;
        var text = doc.Kind == CsvDocumentKind.PriceList
            ? $"Opened the {doc.Title} price list: {lines.Count} items. New costs only, nothing is received."
              + (doc.Date is { } d && d > DateOnly.FromDateTime(DateTime.Today) ? $" The new costs start {d.ToString("MMM d, yyyy", Ca)}: stage them on that day." : "")
            : $"Opened {doc.Title} from the CSV: {lines.Count} items.";
        if (doc.LeftOut.Count > 0 && doc.Kind == CsvDocumentKind.Receipt)
            text += $" Left out {doc.LeftOut.Count} deposit, fee, tax and discount rows.";
        else if (doc.LeftOut.Count > 0)
            text += $" Left out {doc.LeftOut.Count} rows with no new price.";
        if (doc.Discounts < 0)
            text += $" Discounts ({doc.Discounts.ToString("C2", Ca)}) aren't taken off the costs.";
        if (lines.Any(l => l.Input.SharedQty is not null))
            text += " Some rows share one count (\"23 @ 4.29\" for several flavours): type how many of each came in.";
        Add(FeedKind.App, text);
        _chat.AddContextNote($"[owner opened a CSV receipt] {doc.Source}: {doc.Title}, {lines.Count} lines read by the app " +
            $"(no pictures). {(doc.Kind == CsvDocumentKind.PriceList ? "A price list: new unit costs only, no stock. " : "")}" +
            (doc.LeftOut.Count > 0 ? "Left out: " + string.Join("; ", doc.LeftOut.Take(40)) + (doc.LeftOut.Count > 40 ? "; …" : "") : ""));
        MoveReceiptToBuilding();
    }

    /// <summary>The window shows the Building tab with this receipt open (its id).</summary>
    public event EventHandler<string>? BuildingRequested;

    /// <summary>
    /// A receipt Claude (or the CSV reader) has read goes straight to the Building tab, where the owner scans the
    /// barcodes, checks the rows, updates costs and makes the stock sheet. The chat stays for questions. Its pictures
    /// leave the chat; search_receipts keeps its lines for Claude.
    /// </summary>
    private void MoveReceiptToBuilding()
    {
        if (!CanSaveReceiptForLater() || _receipt is null || _savedReceipts is null) return;
        var files = _receipt.Files;
        SavedReceipt saved;
        try
        {
            saved = _savedReceipts.SaveForLater(_receipt.Source, _receipt.Lines, _receipt.LinesOnStockSheets, files, _receipt.PictureOf, DateTime.Now,
                _receipt.Store, _receipt.Date);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("Moving the receipt to the Building tab failed", ex);
            Add(FeedKind.Error, $"Couldn't move the receipt to the Building tab: {ex.Message}");
            return;
        }
        _receipt.Finish();
        _chat.DropReceiptPictures(files);
        var todo = saved.NeedsOwner;
        Add(FeedKind.App, $"{saved.Title} is on the Building tab" + (todo > 0 ? $" ({todo} to do)." : "."));
        _chat.AddContextNote($"[the app moved the receipt to the Building tab] {saved.Title} ({saved.Lines.Count} lines, {todo} need the owner). " +
                             "The owner scans barcodes, updates costs and makes the stock sheet there, without Claude. Its pictures are out of the chat; " +
                             "search_receipts has its lines.");
        BuildingRequested?.Invoke(this, saved.Id);
    }

    private static readonly System.Globalization.CultureInfo Ca = System.Globalization.CultureInfo.GetCultureInfo("en-CA");

    /// <summary>Ctrl+V with a picture on the clipboard (PNG bytes).</summary>
    public void AttachPasted(byte[] png)
    {
        if (_ingest is null) return;
        if (Attachments.Count >= ClaudeChatService.MaxAttachments)
        {
            Add(FeedKind.Error, $"At most {ClaudeChatService.MaxAttachments} receipt pages can go in one message.");
            return;
        }
        try
        {
            var f = _ingest.FromBytes($"pasted-receipt-{DateTime.Now:yyyyMMdd-HHmmss}.png", png, ReceiptOrigin.Paste);
            Attachments.Add(new AttachmentViewModel(f));
        }
        catch (ReceiptException ex)
        {
            Add(FeedKind.Error, ex.Message);
        }
        FocusChatBoxRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>At startup: receipts already waiting in the Receipts folder go in the tray (not sent).</summary>
    public async Task AttachWaitingReceiptsAsync()
    {
        if (_receiptFolder is null) return;
        var waiting = _receiptFolder.Waiting();
        if (waiting.Count == 0) return;
        await AttachPathsAsync(waiting.Take(ClaudeChatService.MaxAttachments).ToList(), ReceiptOrigin.Inbox);
        Add(FeedKind.App, waiting.Count == 1
            ? "There's a receipt waiting in the Receipts folder. It's ready to send: press Send to have Claude read it, or × to leave it."
            : $"There are {waiting.Count} receipts waiting in the Receipts folder{(waiting.Count > ClaudeChatService.MaxAttachments ? $" (the first {ClaudeChatService.MaxAttachments} are ready to send)" : "")}. " +
              "Press × on the ones that aren't for this receipt, then Send.");
    }

    [RelayCommand]
    private async Task PickReceipt()
    {
        var paths = PickReceiptFiles();
        if (paths.Count > 0) await AttachPathsAsync(paths, ReceiptOrigin.File);
    }

    [RelayCommand]
    private void RemoveAttachment(AttachmentViewModel? a)
    {
        if (a is not null) Attachments.Remove(a);
    }

    [RelayCommand]
    private void ToggleReceipt() => ShowReceipt = !ShowReceipt && HasReceipt;

    [RelayCommand]
    private async Task ChooseReceiptCandidate(ReceiptCandidateViewModel? c)
    {
        if (c is null || _receipt is null) return;
        var line = await _receipt.ChooseAsync(c.Line, c.Candidate.Upc);
        if (line?.Item is null) return;
        _chat.AddContextNote($"[owner matched receipt line {c.Line}] → {line.Item.Description}, UPC {line.Item.Upc}");
        Add(FeedKind.App, $"Receipt line {c.Line} is {line.Item.Description}.");
    }

    private bool CanStageReceipt() => !IsWorking && ReceiptLines.Any(l => l.IsChecked && l.CanCheck);

    /// <summary>F5.6: the owner chooses to update case costs (and the proposed prices, where there are any).</summary>
    [RelayCommand(CanExecute = nameof(CanStageReceipt))]
    private async Task StageReceipt()
    {
        if (_receipt is null) return;
        var numbers = ReceiptLines.Where(l => l.IsChecked && l.CanCheck).Select(l => l.Number).ToList();
        var requests = _receipt.ToRequests(numbers, includePrice: true);
        if (requests.Count == 0) return;
        var outcomes = await _pending.StageAsync(requests);
        var staged = outcomes.Where(o => o.Staged).ToList();
        var skipped = outcomes.Where(o => !o.Staged).ToList();
        var text = $"Added {staged.Count} receipt line{(staged.Count == 1 ? "" : "s")} to pending changes."
            + string.Concat(staged.Select(o => $"\n{o.Description}: {o.ChangesText}"))
            + string.Concat(skipped.Select(o => $"\nSkipped {o.Description}: {o.Message}"));
        if (staged.Count > 0)
            text += "\nIt needs a dry run before SAVE. This only changes prices and costs: the stock isn't added."
                    + " To add the stock, press \"Add stock (stock sheet)…\" on the receipt, then post the sheet on the Stock counts tab.";
        text += string.Concat(staged.SelectMany(o => o.Warnings).Distinct().Select(w => "\n⚠ " + w));
        Add(skipped.Count > 0 && staged.Count == 0 ? FeedKind.Error : FeedKind.App, text);
        _chat.AddContextNote("[owner staged from the receipt] " + string.Join("; ", staged.Select(o => $"{o.Description}: {o.ChangesText}")));
        foreach (var l in ReceiptLines.Where(l => numbers.Contains(l.Number))) l.IsChecked = false;
    }

    private bool CanReceiptStockSheet() => _counts is { IsRunning: false } && !IsWorking && _receipt is not null
        && ReceiptLines.Any(l => l.Line.Item is not null && l.Line.ReceivedUnits > 0 && !l.StockText.StartsWith("Stock: on stock sheet", StringComparison.Ordinal));

    /// <summary>
    /// Phase C (owner's decision): received stock goes in through a stock sheet, Count = on hand + received
    /// (a negative on hand counts as 0). Stage 1 only, after the owner confirms the counts; posting is on the Stock counts tab.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanReceiptStockSheet))]
    private async Task ReceiptStockSheet()
    {
        if (_receipt is null || _counts is null) return;
        var receipt = _receipt;
        var onSheet = receipt.LinesOnStockSheets;
        var candidates = receipt.Lines.Where(l => !onSheet.ContainsKey(l.Number) && !l.Input.Skipped && l.Item is not null && l.ReceivedUnits > 0)
            .Select(l => l.Number).ToList();
        var reactivate = ReceiptReactivation.Plan(receipt.Lines, candidates, _log);
        var (run, rc) = await Task.Run(() => receipt.MakeStockSheetAsync(_counts, [], reactivate: reactivate.Yes));
        var text = run.Message;
        if (run.Ok && run.SheetId is int id)
            text = $"Stock sheet {id} made from the receipt ({rc.Rows.Count - run.NotReactivated.Count} item{(rc.Rows.Count - run.NotReactivated.Count == 1 ? "" : "s")}). The stock isn't added yet: " +
                   "post the sheet on the Stock counts tab (post check, then type the number)." +
                   (run.Reactivated.Count > 0 ? $"\nTurned {run.Reactivated.Count} switched-off item{(run.Reactivated.Count == 1 ? "" : "s")} back on in eStream: the register has them in about 3 minutes." : "") +
                   (run.NotReactivated.Count > 0 ? $"\n{run.NotReactivated.Count} switched-off item{(run.NotReactivated.Count == 1 ? "" : "s")} couldn't be turned back on and {(run.NotReactivated.Count == 1 ? "was" : "were")} left off the sheet." : "") +
                   (rc.Problems.Count > 0 ? "\nLeft out: " + string.Join("\n", rc.Problems) : "");
        Add(run.Ok ? FeedKind.App : FeedKind.Error, text);
        _chat.AddContextNote($"[owner made a stock sheet from the receipt] {run.Message}");
    }

    /// <summary>
    /// Once every line of the receipt is on a POSTED stock sheet (no questions left, stock added), its pictures
    /// leave the chat so they stop costing tokens on every message. Not before: while a line still needs the
    /// owner, Claude may need to look at the receipt again.
    /// </summary>
    private void DropPicturesIfDone()
    {
        if (_receipt is null || _counts is null || !_receipt.IsDoneWith(_counts.Sheets)) return;
        if (_chat.DropReceiptPictures(_receipt.Files))
            Add(FeedKind.App, "Every line of this receipt is on a posted stock sheet, so its pictures leave the chat " +
                              "with your next message (saves tokens).");
    }

    private bool CanFinishReceipt() => HasReceipt && !IsWorking;

    /// <summary>F5.8: closes the receipt and files it in Receipts\Done.</summary>
    [RelayCommand(CanExecute = nameof(CanFinishReceipt))]
    private void FinishReceipt()
    {
        if (_receipt is null || _receiptFolder is null) return;
        var where = _receipt.Files.Count > 0 ? " and move it to Receipts\\Done" : "";
        if (!Confirm("Finish receipt", $"Close this receipt{where}?\n\nPending changes stay in the list."))
            return;
        var moved = new List<string>();
        // Its lines are kept (a few KB, no pictures) so Claude can answer price questions later (search_receipts).
        try { _savedReceipts?.RecordFinished(_receipt.Source, _receipt.Lines, _receipt.LinesOnStockSheets, _receipt.Files, DateTime.Now, _receipt.Store, _receipt.Date); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.Error("Keeping the finished receipt's lines failed", ex); }
        var files = _receipt.Finish();
        // Finished by the owner: no more uses, so its pictures leave the chat too.
        _chat.DropReceiptPictures(files);
        foreach (var f in files)
        {
            try { moved.Add(Path.GetFileName(_receiptFolder.MarkHandled(f, DateTime.Now))); }
            catch (Exception ex)
            {
                _log.Error($"Filing receipt {f.FileName} failed", ex);
                Add(FeedKind.Error, $"Couldn't move {f.FileName} to Receipts\\Done: {ex.Message}");
            }
        }
        if (moved.Count > 0) Add(FeedKind.App, $"Receipt finished and filed in Receipts\\Done: {string.Join(", ", moved)}.");
        else if (files.Count == 0) Add(FeedKind.App, "Receipt finished.");
        _chat.AddContextNote("[receipt finished by the owner] The receipt table is closed.");
    }

    private bool CanSaveReceiptForLater() => _savedReceipts is not null && _receipt is { IsOpen: true } && _receipt.Lines.Count > 0
        && !IsWorking && !IsChatBusy;

    /// <summary>
    /// The receipt goes to the Pending tab with its pictures and lines, so the owner can answer its questions there
    /// later (scan barcodes, type quantities, make the stock sheet) without Claude. Its pictures leave the chat.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSaveReceiptForLater))]
    private void SaveReceiptForLater()
    {
        if (_receipt is null || _savedReceipts is null) return;
        var files = _receipt.Files;
        SavedReceipt saved;
        try
        {
            saved = _savedReceipts.SaveForLater(_receipt.Source, _receipt.Lines, _receipt.LinesOnStockSheets, files, _receipt.PictureOf, DateTime.Now,
                _receipt.Store, _receipt.Date);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error("Saving the receipt for later failed", ex);
            Add(FeedKind.Error, $"Couldn't save the receipt for later: {ex.Message}");
            return;
        }
        _receipt.Finish();
        _chat.DropReceiptPictures(files);
        var todo = saved.NeedsOwner;
        Add(FeedKind.App, $"Saved for later: {saved.Title}. It's on the Building tab" +
            (todo > 0 ? $", where the app takes you through what's left ({todo} to do)." : ".") +
            " Its pictures leave the chat with your next message (saves tokens).");
        _chat.AddContextNote($"[receipt saved for later by the owner] {saved.Title} ({saved.Lines.Count} lines, {todo} need the owner) is on the Building tab. " +
                             "The receipt table is closed and its pictures are out of the chat; search_receipts has its lines.");
    }

    private static bool IsInFolder(string path, string folder) =>
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(path))?.TrimEnd('\\', '/'),
            Path.GetFullPath(folder).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The item box's Turn back on: only for a switched-off item, and only when eStream is free.</summary>
    public bool CanTurnBackOn => CurrentItem?.IsInactive == true && _counts is { IsRunning: false } && !IsWorking;

    /// <summary>
    /// Turn back on (inactive-report APP FIX PLAN 3, hand-off 10): a scanned item that is switched off in eStream can't
    /// ring up at the register. After the owner's yes, Set-EsItemActive.ps1 turns it back on (~15-25 s; the register
    /// has it ~3-5 minutes later). Never without the yes.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanTurnBackOn))]
    private async Task TurnBackOn()
    {
        if (_counts is null || CurrentItem?.Item is not { Inactive: true } item) return;
        var name = item.Description.Trim();
        if (!Confirm("Turn back on in eStream",
                $"{name} (UPC {item.Upc}) is switched off (inactive) in eStream, so it can't ring up at the register.\n\n" +
                "Turn it back on?\n\nThe app clicks eStream's Item List > Inactive Items > Reactivate for this one item (about 20 seconds). " +
                "Don't touch the mouse or keyboard while it runs. The register has it about 3 to 5 minutes later."))
        {
            _log.Info($"Owner answered NO to turning {item.Upc} back on.");
            return;
        }
        _log.Info($"Owner answered YES to turning {item.Upc} back on.");
        Add(FeedKind.App, $"Turning {name} back on in eStream… Don't touch the mouse or keyboard.");
        var run = await Task.Run(() => _counts.ReactivateAsync(item.Upc, item.Description));
        if (run.Reactivated.Contains(item.Upc))
        {
            Add(FeedKind.App, $"{name} is turned back on in eStream. The register has it in about 3 to 5 minutes.");
            ShowResult?.Invoke("Turned back on", $"TURNED BACK ON: {name}\n\nIt rings up at the register in about 3 to 5 minutes.", StatusLevel.Ok);
            await ShowItemCardAsync(item.Upc.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        else
        {
            Add(FeedKind.Error, $"{name} was NOT turned back on. {run.Message}");
            ShowResult?.Invoke("NOT turned back on",
                $"NOT turned back on: {name}\n\n{run.Message}\n\nTurn it on by hand: eStream Item List > Inactive Items tab, search the UPC, click its row, " +
                "press Reactivate (NOT Delete ALL next to it).", StatusLevel.Bad);
        }
        BringToFrontRequested?.Invoke(this, EventArgs.Empty);
    }
}
