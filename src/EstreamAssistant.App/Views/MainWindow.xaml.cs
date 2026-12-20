using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Media.Imaging;
using EstreamAssistant.App.Services;
using EstreamAssistant.App.ViewModels;
using EstreamAssistant.Core.Receipts;
using EstreamAssistant.Core.Scanning;
using EstreamAssistant.Core.Settings;

namespace EstreamAssistant.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly ScanDetector _scanner;
    private readonly DispatcherTimer _eStreamTimer;
    // Tab order: Assistant, Building, Stock counts, Reports, History, Settings.
    private const int PendingTab = 1; // "Building" (its Pending changes box holds Run and SAVE)
    private const int CountsTab = 2;
    private const int HistoryTab = 4;

    public MainWindow(MainViewModel vm, AppSettings settings)
    {
        InitializeComponent();
        Title = $"eStream Assistant {AppVersion.Display}";
        _vm = vm;
        DataContext = vm;

        _scanner = new ScanDetector
        {
            MaxInterKeyMs = settings.ScanMaxInterKeyMs,
            MinDigits = settings.ScanMinDigits,
            MaxDigits = settings.ScanMaxDigits,
        };

        // Scanner detection for the whole window, wherever focus is (spec F2.1).
        PreviewTextInput += OnPreviewTextInput;
        PreviewKeyDown += OnPreviewKeyDown;

        vm.FocusScanBoxRequested += (_, _) => FocusScanBoxWhenIdle();
        vm.ConfirmSave = rows => { WindowFocus.BringToFront(this); return new ConfirmSaveWindow(rows, vm.ExecutorDrivesEStream) { Owner = this }.ShowDialog() == true; };
        vm.ShowNewItem = item => { WindowFocus.BringToFront(this); return new NewItemWindow(item) { Owner = this }.ShowDialog() == true; };
        // eStream is left in front after a script: come back once the work is done (and nothing else started).
        vm.BringToFrontRequested += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!vm.IsWorking) WindowFocus.BringToFront(this);
        });
        vm.RunFinished += async (_, _) => { if (vm.History is not null) await vm.History.Refresh(); };
        Tabs.SelectionChanged += async (_, e) =>
        {
            if (e.Source == Tabs && Tabs.SelectedIndex == HistoryTab && vm.History is not null) await vm.History.Refresh();
            // A sheet the owner deleted in eStream shows "deleted in eStream" (and Delete…) without restarting the app.
            // Hand-off 10: also on the Building tab, so a receipt whose sheet was posted in eStream itself loses its Post button.
            if (e.Source == Tabs && Tabs.SelectedIndex is CountsTab or PendingTab && vm.Counts is not null) await vm.Counts.RecheckSheetsAsync();
        };
        vm.ShowResult = (title, text, level) => Box(text, title, MessageBoxButton.OK,
            level switch { StatusLevel.Ok => MessageBoxImage.Information, StatusLevel.Bad => MessageBoxImage.Error, _ => MessageBoxImage.Warning },
            MessageBoxResult.OK);
        if (vm.Counts is { } counts)
        {
            counts.ConfirmAction = (title, intro, lines, ok, mustType) => ConfirmActionWindow.Ask(this, title, intro, lines, ok, mustType);
            counts.AskNumber = (title, intro) =>
                int.TryParse(ConfirmActionWindow.Ask(this, title, intro, [], "OK", ConfirmActionWindow.AnyNumber), out var n) ? n : null;
            counts.PickCsvFile = () =>
            {
                var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Counts CSV (*.csv;*.txt)|*.csv;*.txt|All files|*.*", Title = "Import counts (UPC,Count)" };
                return dlg.ShowDialog(this) == true ? dlg.FileName : null;
            };
            counts.ShowResult = (title, text, level) => Box(text, title, MessageBoxButton.OK,
                level switch { StatusLevel.Ok => MessageBoxImage.Information, StatusLevel.Bad => MessageBoxImage.Error, _ => MessageBoxImage.Warning },
                MessageBoxResult.OK);
            counts.FocusCountRequested += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { CountBox.Focus(); CountBox.SelectAll(); });
        }
        if (vm.PendingReceipts is { } later)
        {
            later.Confirm = (title, text) =>
                Box(text, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
            // A new question: the barcode box when it wants a barcode, else the number box.
            later.FocusAnswerRequested += (_, _) => FocusPendingAnswer();
            // Opening the Building tab with a question waiting: scans go to its answer box, not the top box
            // (a scan into the top box looks the item up instead).
            Tabs.SelectionChanged += (_, e) => { if (e.Source == Tabs && Tabs.SelectedIndex == PendingTab) FocusPendingAnswer(); };
        }
        if (vm.PendingReceipts is { } zooming) HookReceiptZoom(zooming);
        // A receipt Claude has read, or an item the owner looked up: the Building tab. Costs added there: its Pending changes box.
        vm.BuildingRequested += (_, id) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Tabs.SelectedIndex = PendingTab;
            vm.PendingReceipts?.Show(id);
        });
        vm.ItemShownRequested += (_, _) => { if (Tabs.SelectedIndex != CountsTab) Tabs.SelectedIndex = PendingTab; };
        if (vm.PendingReceipts is { } exporting) exporting.PickSaveFile = name => PickCsvSaveFile(vm, name, "Export stock sheet");
        if (vm.PendingReceipts is { } renaming)
            renaming.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PendingReceiptsViewModel.IsRenaming) && renaming.IsRenaming)
                    Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { PendingNameBox.Focus(); PendingNameBox.SelectAll(); });
            };
        if (vm.Reports is { } reports)
        {
            reports.PickSaveFile = name => PickCsvSaveFile(vm, name, "Export report");
            reports.PrintReport = r => ReportPrinter.Print(this, r);
            reports.Confirm = text => Box(text, "eStream Assistant", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
            reports.ConfirmAction = (title, intro, lines, ok, mustType) => ConfirmActionWindow.Ask(this, title, intro, lines, ok, mustType);
            ReportGrid.AutoGeneratingColumn += OnReportColumn;
            ReportGrid.MouseDoubleClick += async (_, e) =>
            {
                // Double-click a sheet in the sheet list: show that sheet's items.
                if (!(reports.IsSheetList || reports.IsVendorList) || ReportGrid.SelectedItem is not System.Data.DataRowView row) return;
                if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(ReportGrid, d) is null) return;
                if (row["c0"] is not long id) return;
                if (reports.IsVendorList) await reports.OpenVendorOrderAsync((int)id);
                else await reports.OpenSheetAsync((int)id);
            };
        }
        // Receipts (spec F5.1): drag/drop anywhere on the window, Ctrl+V, and the 📎 button.
        vm.PickReceiptFiles = () =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Receipts (photos, PDF, CSV)|*.jpg;*.jpeg;*.png;*.webp;*.gif;*.pdf;*.csv|All files|*.*",
                Title = "Add a receipt or invoice",
                Multiselect = true,
            };
            return dlg.ShowDialog(this) == true ? dlg.FileNames : [];
        };
        DragEnter += OnDragOver;
        DragOver += OnDragOver;
        DragLeave += (_, _) => DropOverlay.Visibility = Visibility.Collapsed;
        Drop += OnDrop;
        vm.Confirm = (title, text) =>
            Box(text, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        vm.Feed.CollectionChanged += OnFeedChanged;
        vm.ChatStreamed += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, FeedScroll.ScrollToEnd);
        vm.FocusChatBoxRequested += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (IsActive && Tabs.SelectedIndex == 0) ChatBox.Focus();
        });
        Activated += (_, _) => FocusScanBoxWhenIdle();
        Loaded += (_, _) => FocusScanBoxWhenIdle();
        Tabs.SelectionChanged += (_, e) => { if (e.Source == Tabs) FocusScanBoxWhenIdle(); };

        _eStreamTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _eStreamTimer.Tick += (_, _) => vm.CheckEStream();
        _eStreamTimer.Start();
        Closed += (_, _) => _eStreamTimer.Stop();
    }

    /// <summary>Report grid columns: the header is the DataColumn caption; numbers right-aligned and formatted.</summary>
    private void OnReportColumn(object? sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        if (ReportGrid.ItemsSource is not System.Data.DataView view || !view.Table!.Columns.Contains(e.PropertyName)) return;
        var col = view.Table.Columns[e.PropertyName]!;
        e.Column.Header = col.Caption;
        var kind = col.ExtendedProperties[ReportsViewModel.KindKey] is Core.Reports.ReportColumnKind k ? k : Core.Reports.ReportColumnKind.Text;
        if (e.Column is not DataGridTextColumn tc || tc.Binding is not System.Windows.Data.Binding b) return;
        b.ConverterCulture = System.Globalization.CultureInfo.GetCultureInfo("en-CA");
        b.StringFormat = kind switch
        {
            Core.Reports.ReportColumnKind.Money => "C2",
            Core.Reports.ReportColumnKind.Number => "0.##",
            _ when col.DataType == typeof(DateTime) => "MMM d, yyyy",
            _ => null,
        };
        if (kind is Core.Reports.ReportColumnKind.Number or Core.Reports.ReportColumnKind.Money)
        {
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
            tc.ElementStyle = style;
        }
        if (col.Caption is "Description" or "Comment" or "Note")
            tc.Width = new DataGridLength(1, DataGridLengthUnitType.Star);
        if (kind == Core.Reports.ReportColumnKind.Number && Core.Reports.StockColors.IsCountColumn(col.Caption))
            tc.CellStyle = StockCountCellStyle(e.PropertyName);
    }

    /// <summary>Reports > Colors: the cell background follows the count (red / yellow / green) while Colors is on.</summary>
    private Style StockCountCellStyle(string column)
    {
        var colors = new System.Windows.Data.MultiBinding { Converter = new Converters.StockCountBrushConverter() };
        colors.Bindings.Add(new System.Windows.Data.Binding(column));
        colors.Bindings.Add(new System.Windows.Data.Binding("DataContext.ShowColors")
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(DataGrid), 1),
        });
        var style = new Style(typeof(DataGridCell), ReportGrid.CellStyle);
        style.Setters.Add(new Setter(Control.BackgroundProperty, colors));
        return style;
    }


    private static string[] DroppedReceipts(IDataObject data) =>
        data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] files
            ? files.Where(ReceiptIngest.IsReceiptFile).ToArray()
            : [];

    private void OnDragOver(object sender, DragEventArgs e)
    {
        bool ok = !_vm.IsWorking && DroppedReceipts(e.Data).Length > 0;
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        DropText.Text = "Let go to add the receipt (it's sent when you press Send)";
        DropOverlay.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        e.Handled = true;
        if (_vm.IsWorking) return;
        var files = DroppedReceipts(e.Data);
        if (files.Length == 0) return;
        Tabs.SelectedIndex = 0;
        await _vm.AttachPathsAsync(files, ReceiptOrigin.File);
    }

    /// <summary>Ctrl+V with a picture or a copied receipt file. Text pastes into a text box as usual.</summary>
    private bool TryPasteReceipt()
    {
        try
        {
            if (Clipboard.ContainsText() && Keyboard.FocusedElement is TextBox) return false;
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList().Cast<string>().Where(ReceiptIngest.IsReceiptFile).ToArray();
                if (files.Length == 0) return false;
                _ = _vm.AttachPathsAsync(files, ReceiptOrigin.File);
                return true;
            }
            if (Clipboard.ContainsImage() && Clipboard.GetImage() is BitmapSource img)
            {
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(img));
                using var ms = new MemoryStream();
                enc.Save(ms);
                _vm.AttachPasted(ms.ToArray());
                return true;
            }
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // The clipboard is busy (another app has it open): let the normal paste happen.
        }
        return false;
    }

    private void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_vm.IsWorking) { e.Handled = true; return; } // S8: ignore our own input while the engine works
        if (Keyboard.FocusedElement is PasswordBox) return; // never inspect the API key box
        _scanner.OnText(e.Text, e.Timestamp);
    }

    private async void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm.IsWorking) { e.Handled = true; _scanner.Reset(); return; }
        if (e.Key == Key.Escape && _vm.IsChatBusy) { _vm.StopChatCommand.Execute(null); e.Handled = true; return; }
        if (e.Key == Key.Escape && Tabs.SelectedIndex == PendingTab && _vm.ShowItemPopup) { _vm.CloseItemPopupCommand.Execute(null); e.Handled = true; return; }
        if (e.Key == Key.F1) { ShowHelp(); e.Handled = true; return; }
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && Tabs.SelectedIndex == 0
            && Keyboard.FocusedElement is not PasswordBox && TryPasteReceipt())
        {
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter && e.Key != Key.Return) return;
        if (Keyboard.FocusedElement is PasswordBox) { _scanner.Reset(); return; }

        var code = _scanner.OnEnter(e.Timestamp);
        if (code is not null)
        {
            // It was the scanner: take the digits back out of whatever box they landed in.
            e.Handled = true;
            if (Keyboard.FocusedElement is TextBox tb && tb != ScanBox && tb.Text.EndsWith(code, StringComparison.Ordinal))
            {
                tb.Text = tb.Text[..^code.Length];
                tb.CaretIndex = tb.Text.Length;
            }
            // A scan into the top box always looks the item up: the owner picked that box (hand-off 7: with a receipt
            // open, a scan there answered the receipt's question instead and the item never came up).
            var intoScanBox = Keyboard.FocusedElement == ScanBox;
            _vm.ScanText = "";
            if (intoScanBox && Tabs.SelectedIndex != CountsTab)
            {
                await _vm.HandleScanAsync(code);
                return;
            }
            if (Tabs.SelectedIndex == PendingTab && _vm.PendingReceipts is not null)
            {
                // Building tab: the scan answers the question being asked (e.g. the barcode for row 4), else shows the item.
                await _vm.PendingReceipts.HandleScanAsync(code);
                return;
            }
            if (Tabs.SelectedIndex == CountsTab && _vm.Counts is not null)
            {
                // Scan-and-count mode: the scan picks the item, then the owner types the count.
                await _vm.Counts.HandleScanAsync(code);
                return;
            }
            // Anywhere else: the item box on the Building tab (LookupUpc switches to it).
            await _vm.HandleScanAsync(code);
            return;
        }

        if (_vm.PendingReceipts is { } named && Keyboard.FocusedElement == PendingNameBox)
        {
            e.Handled = true;
            named.SaveNameCommand.Execute(null);
            return;
        }
        if (_vm.PendingReceipts is { } pr && (Keyboard.FocusedElement == PendingBarcodeBox || Keyboard.FocusedElement == PendingNumberBox))
        {
            e.Handled = true;
            // Enter in the barcode box moves on to the number when the row needs both.
            if (Keyboard.FocusedElement == PendingBarcodeBox && pr.ShowNumber && pr.NumberText.Trim().Length == 0) { PendingNumberBox.Focus(); return; }
            await pr.AnswerCommand.ExecuteAsync(null);
            return;
        }
        if (_vm.Counts is not null && Keyboard.FocusedElement == CountUpcBox)
        {
            e.Handled = true;
            await _vm.Counts.ShowItemCommand.ExecuteAsync(null);
            return;
        }
        if (_vm.Counts is not null && Keyboard.FocusedElement == CountBox)
        {
            e.Handled = true;
            await _vm.Counts.AddCountCommand.ExecuteAsync(null);
            if (_vm.Counts.UpcText.Length == 0) CountUpcBox.Focus();
            return;
        }

        if (Keyboard.FocusedElement == ChatBox)
        {
            e.Handled = true;
            if (_vm.SendChatCommand.CanExecute(null))
                await _vm.SendChatCommand.ExecuteAsync(null);
            return;
        }

        if (Keyboard.FocusedElement == ScanBox)
        {
            e.Handled = true;
            if (_vm.SubmitScanBoxCommand.CanExecute(null))
                await _vm.SubmitScanBoxCommand.ExecuteAsync(null);
        }
    }

    /// <summary>
    /// The colour key above the receipt shows only when all of it fits beside the view buttons and the zoom; at half a
    /// screen it was squeezed and cut off (owner), so it hides instead.
    /// </summary>
    private void ReceiptHeader_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Measured piece by piece: a collapsed panel measures as 0 wide, so it would never come back.
        var needed = ColorLegend.Margin.Left;
        foreach (UIElement child in ColorLegend.Children)
        {
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            needed += child.DesiredSize.Width;
        }
        var zoom = ReceiptZoom.Visibility == Visibility.Visible ? ReceiptZoom.ActualWidth : 0;
        var free = ReceiptHeader.ActualWidth - ReceiptViews.ActualWidth - zoom - 8;
        var show = needed > 0 && free >= needed;
        var want = show ? Visibility.Visible : Visibility.Collapsed;
        if (ColorLegend.Visibility != want) ColorLegend.Visibility = want;
    }

    /// <summary>The Building tab's answer box takes the focus when its question wants a barcode or a number.</summary>
    private void FocusPendingAnswer() => Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
    {
        if (_vm.PendingReceipts is not { } later || !IsActive || Tabs.SelectedIndex != PendingTab || !later.HasQuestion) return;
        var box = later.ShowBarcode && later.BarcodeText.Length == 0 ? PendingBarcodeBox : later.ShowNumber ? PendingNumberBox : null;
        if (box is null) return;
        box.Focus();
        box.SelectAll();
    });

    /// <summary>
    /// Keeps the scan box focused when idle (spec U2) so scans don't end up in
    /// another app. Leaves focus alone while the owner is typing in another field.
    /// </summary>
    private void FocusScanBoxWhenIdle()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            if (IsActive && Tabs.SelectedIndex == CountsTab && !_vm.IsWorking && Keyboard.FocusedElement is not TextBox)
            {
                CountUpcBox.Focus();
                return;
            }
            if (!IsActive || Tabs.SelectedIndex != 0 || _vm.IsWorking) return;
            var focused = Keyboard.FocusedElement;
            if (focused is TextBox tb && tb != ScanBox && tb.IsEnabled) return;
            if (focused is PasswordBox or ComboBox or Selector) return;
            ScanBox.Focus();
            Keyboard.Focus(ScanBox);
        });
    }

    private void OnFeedChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add)
            Dispatcher.BeginInvoke(DispatcherPriority.Background, FeedScroll.ScrollToEnd);
    }

    private void Help_Click(object sender, RoutedEventArgs e) => ShowHelp();

    /// <summary>The "Bugs" window: problems the app ran into, from issues.txt.</summary>
    private void Bugs_Click(object sender, RoutedEventArgs e) => ShowBugs();

    public void ShowBugs()
    {
        if (_vm.Issues is not { } issues)
        {
            Box("The bug list isn't available.", "eStream Assistant", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        new BugsWindow(issues) { Owner = this }.ShowDialog();
    }

    /// <summary>The "?" guide. Clicking an example puts it in the chat box on the Assistant tab (not sent).</summary>
    private void ShowHelp()
    {
        new HelpWindow(text =>
        {
            Tabs.SelectedIndex = 0;
            _vm.ChatText = text;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                ChatBox.Focus();
                ChatBox.CaretIndex = ChatBox.Text.Length;
            });
        }) { Owner = this }.ShowDialog();
    }

    private void SaveApiKey_Click(object sender, RoutedEventArgs e)
    {
        _vm.Settings.SaveApiKey(ApiKeyBox.Password);
        ApiKeyBox.Clear();
    }

    private async void RefreshNames_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.RefreshCacheCommand.CanExecute(null))
            await _vm.RefreshCacheCommand.ExecuteAsync(null);
    }

    // ---- Pending tab receipt picture: wheel zooms at the mouse, double-click zooms in/out, drag moves it ----

    private const double MinZoom = 1.0, MaxZoom = 5.0;
    private Point? _dragFrom;
    private Point _dragOffset;

    /// <summary>A Save dialog for a CSV that opens in the folder the last CSV went to (else Downloads), and remembers the new one.</summary>
    private string? PickCsvSaveFile(MainViewModel vm, string name, string title)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV file (*.csv)|*.csv",
            DefaultExt = ".csv",
            FileName = name,
            Title = title,
            InitialDirectory = vm.Settings.CsvFolder,
        };
        if (dlg.ShowDialog(this) != true) return null;
        vm.Settings.RememberCsvFolder(dlg.FileName);
        return dlg.FileName;
    }

    private void HookReceiptZoom(PendingReceiptsViewModel pending)
    {
        var scroll = PendingPictureScroll;
        // The wheel scrolls the receipt up and down (the ScrollViewer does that); Ctrl + wheel zooms.
        scroll.PreviewMouseWheel += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            e.Handled = true;
            ZoomReceiptAt(pending, pending.Zoom * (e.Delta > 0 ? 1.2 : 1 / 1.2), e.GetPosition(scroll));
        };
        scroll.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && FindParent<ScrollBar>(d) is not null) return; // the scroll bars work as usual
            if (e.ClickCount == 2)
            {
                ZoomReceiptAt(pending, pending.Zoom < 1.9 ? 2.5 : MinZoom, e.GetPosition(scroll));
                e.Handled = true;
                return;
            }
            if (scroll.ScrollableHeight <= 0 && scroll.ScrollableWidth <= 0) return;
            _dragFrom = e.GetPosition(scroll);
            _dragOffset = new Point(scroll.HorizontalOffset, scroll.VerticalOffset);
            scroll.CaptureMouse();
            scroll.Cursor = Cursors.SizeAll;
            e.Handled = true;
        };
        scroll.PreviewMouseMove += (_, e) =>
        {
            if (_dragFrom is not { } from) return;
            var now = e.GetPosition(scroll);
            scroll.ScrollToHorizontalOffset(_dragOffset.X - (now.X - from.X));
            scroll.ScrollToVerticalOffset(_dragOffset.Y - (now.Y - from.Y));
        };
        void EndDrag()
        {
            if (_dragFrom is null) return;
            _dragFrom = null;
            scroll.ReleaseMouseCapture();
            scroll.Cursor = null;
        }
        scroll.PreviewMouseLeftButtonUp += (_, _) => EndDrag();
        scroll.LostMouseCapture += (_, _) => EndDrag();
    }

    /// <summary>Dev testing: the same as turning the mouse wheel over the receipt picture.</summary>
    internal void DemoWheelZoom(Point at, int notches)
    {
        if (_vm.PendingReceipts is not { } pending) return;
        for (int i = 0; i < Math.Abs(notches); i++) ZoomReceiptAt(pending, pending.Zoom * (notches > 0 ? 1.2 : 1 / 1.2), at);
    }

    /// <summary>Zooms the receipt picture keeping the spot under the mouse where it is.</summary>
    private void ZoomReceiptAt(PendingReceiptsViewModel pending, double zoom, Point mouse)
    {
        var scroll = PendingPictureScroll;
        zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        var old = pending.Zoom;
        if (Math.Abs(zoom - old) < 0.001) return;
        var x = scroll.HorizontalOffset + mouse.X;
        var y = scroll.VerticalOffset + mouse.Y;
        pending.Zoom = Math.Abs(zoom - 1) < 0.05 ? 1 : zoom;
        scroll.UpdateLayout();
        var k = pending.Zoom / old;
        scroll.ScrollToHorizontalOffset(x * k - mouse.X);
        scroll.ScrollToVerticalOffset(y * k - mouse.Y);
        scroll.UpdateLayout(); // so a quick run of wheel turns each starts from where the last one left it
    }

    private static T? FindParent<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null && d is not T) d = d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }

    /// <summary>
    /// A message box in front of eStream (the scripts leave eStream in front). Hand-off 10: when Windows refused the
    /// focus, the Yes/No sat BEHIND eStream; while the window is Topmost its owned message box is on top too.
    /// </summary>
    private MessageBoxResult Box(string text, string title, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult result = MessageBoxResult.None)
    {
        WindowFocus.BringToFront(this);
        var wasTopmost = Topmost;
        Topmost = true;
        try { return MessageBox.Show(this, text, title, buttons, image, result); }
        finally { Topmost = wasTopmost; }
    }
}
