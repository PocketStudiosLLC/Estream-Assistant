using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EstreamAssistant.Core.Changes;
using EstreamAssistant.Core.Models;
using EstreamAssistant.Core.Pricing;

namespace EstreamAssistant.App.ViewModels;

public sealed record CodeOption(int Code, string Label);

/// <summary>
/// The New item form: every value filled in from what the app knows (the receipt line, similar items, the pricing
/// rule). "Add to changes" puts it in Pending changes; nothing changes in eStream until SAVE.
/// </summary>
public sealed partial class NewItemViewModel : ObservableObject
{
    private static readonly CultureInfo Ca = CultureInfo.GetCultureInfo("en-CA");
    private readonly Func<CategoryInfo?, DefaultRule> _ruleFor;
    private readonly IReadOnlyCollection<int> _endings;
    private readonly Func<ChangeRequest, Task<StageOutcome>> _stage;

    public NewItemViewModel(NewItemDraft draft, IReadOnlyList<CategoryInfo> categories, CodeTables codes,
        Func<CategoryInfo?, DefaultRule> ruleFor, IReadOnlyCollection<int> endings, Func<ChangeRequest, Task<StageOutcome>> stage)
    {
        _ruleFor = ruleFor;
        _endings = endings;
        _stage = stage;
        var r = draft.Request;
        var spec = draft.Spec;
        Barcode = EstreamAssistant.Core.Upc.UpcNormalizer.Normalize(r.Upc).TrimStart('0');
        BarcodeProblem = NewItemValidator.BarcodeProblem(EstreamAssistant.Core.Upc.UpcNormalizer.Normalize(r.Upc)) ?? "";
        Categories = [new CategoryInfo(0, "(pick a category)", 0, "", 0), .. categories.OrderBy(c => c.Name.Trim(), StringComparer.OrdinalIgnoreCase)];
        Deposits = [new CodeOption(0, "0 · none"), .. codes.Deposits.Select(d => new CodeOption(d.Code, $"{d.Code} · {d.Description.Trim()} ({d.Amount.ToString("C2", Ca)})"))];
        Levies = [new CodeOption(0, "0 · none"), .. codes.Levies.Select(l => new CodeOption(l.Code, $"{l.Code} · {l.Description.Trim()} ({l.Amount.ToString("C2", Ca)})"))];
        _description = spec.Description;
        _posName = spec.PosName;
        _size = spec.Size;
        _category = Categories.FirstOrDefault(c => c.Id == spec.CategoryId) ?? Categories[0];
        _price = r.Price is decimal p ? p.ToString("0.00", CultureInfo.InvariantCulture) : "";
        _for = (r.For ?? 1).ToString("0", CultureInfo.InvariantCulture);
        _caseCost = (r.CaseCost ?? 0).ToString("0.00", CultureInfo.InvariantCulture);
        _packs = spec.PacksPerCase.ToString("0", CultureInfo.InvariantCulture);
        _units = spec.UnitsPerPack.ToString("0", CultureInfo.InvariantCulture);
        _deposit = Deposits.FirstOrDefault(d => d.Code == (r.Deposit ?? 0)) ?? Deposits[0];
        _levy = Levies.FirstOrDefault(l => l.Code == (r.Levy ?? 0)) ?? Levies[0];
        _shelfCode = r.ShelfCode ?? "";
        _vendor = r.VendorId is int v ? v.ToString(CultureInfo.InvariantCulture) : "";
        _min = r.Min is decimal mn ? mn.ToString("0.##", CultureInfo.InvariantCulture) : "";
        _max = r.Max is decimal mx ? mx.ToString("0.##", CultureInfo.InvariantCulture) : "";
        _reason = r.Reason;
        Notes = draft.Notes;
        LookAlikes = draft.LookAlikes.Count == 0 ? "" : "Similar items: " + string.Join(", ", draft.LookAlikes);
    }

    public string Barcode { get; }
    public string BarcodeProblem { get; }
    public IReadOnlyList<CategoryInfo> Categories { get; }
    public IReadOnlyList<CodeOption> Deposits { get; }
    public IReadOnlyList<CodeOption> Levies { get; }
    public IReadOnlyList<string> Notes { get; }
    public string LookAlikes { get; }

    [ObservableProperty] private string _description;
    [ObservableProperty] private string _posName;
    [ObservableProperty] private string _size;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RuleLabel))] private CategoryInfo _category;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CostText))] private string _price;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CostText))] private string _for;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CostText))] private string _caseCost;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CostText))] private string _packs;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CostText))] private string _units;
    [ObservableProperty] private CodeOption _deposit;
    [ObservableProperty] private CodeOption _levy;
    [ObservableProperty] private string _shelfCode;
    [ObservableProperty] private string _vendor;
    [ObservableProperty] private string _min;
    [ObservableProperty] private string _max;
    [ObservableProperty] private string _reason;
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private bool _isBusy;

    /// <summary>Set when the item went into Pending changes: the window closes.</summary>
    public bool Staged { get; private set; }
    public event EventHandler? Done;

    public string Title => $"New item · barcode {Barcode}";

    public string RuleLabel => "Price from cost (" + _ruleFor(Category.Id == 0 ? null : Category).Label + ")";

    /// <summary>Cost of one item as sold and the margin at the typed price.</summary>
    public string CostText
    {
        get
        {
            if (!Dec(CaseCost, out var cc) || cc <= 0 || !Dec(Packs, out var p) || p < 1 || !Dec(Units, out var u) || u < 1) return "";
            var unit = PricingCalculator.SellCost(cc, p, u, 0);
            var text = $"Cost of one: {unit.ToString("C2", Ca)}";
            if (Dec(Price, out var price) && price > 0 && Dec(For, out var f) && f >= 1)
                text += $"  ·  GM {PricingCalculator.GrossMarginPct(price / f, unit):0.#}%";
            return text;
        }
    }

    [RelayCommand]
    private void PriceFromCost()
    {
        if (!Dec(CaseCost, out var cc) || cc <= 0) { Message = "Type the case cost first."; return; }
        if (!Dec(Packs, out var p) || p < 1 || !Dec(Units, out var u) || u < 1) { Message = "Type the packs per case and units per pack first."; return; }
        int qty = int.TryParse(For, out var f) && f >= 1 ? f : 1;
        var unit = PricingCalculator.SellCost(cc, p, u, 0);
        var rule = _ruleFor(Category.Id == 0 ? null : Category);
        var r = rule.Calculate(unit * qty, _endings);
        Price = r.Price.ToString("0.00", CultureInfo.InvariantCulture);
        Message = "";
    }

    [RelayCommand]
    private async Task Add()
    {
        var (req, error) = ToRequest();
        if (req is null) { Message = error ?? ""; return; }
        IsBusy = true;
        try
        {
            var outcome = await _stage(req);
            if (!outcome.Staged) { Message = outcome.Message.StartsWith("Skipped: ", StringComparison.Ordinal) ? outcome.Message[9..] : outcome.Message; return; }
            Staged = true;
            Done?.Invoke(this, EventArgs.Empty);
        }
        finally { IsBusy = false; }
    }

    public (ChangeRequest? Request, string? Error) ToRequest()
    {
        if (Category.Id == 0) return (null, "Pick a category.");
        if (!Dec(Price, out var price) || price <= 0) return (null, "Type the price, like 4.79.");
        if (!int.TryParse(For.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var forQty) || forQty < 1) return (null, "For must be a whole number, like 1 or 2.");
        if (!Dec(CaseCost, out var caseCost) || caseCost < 0) return (null, "Case cost must be a number (0 if you don't know it).");
        if (!Dec(Packs, out var packs)) return (null, "Packs per case must be a whole number.");
        if (!Dec(Units, out var units)) return (null, "Units per pack must be a whole number.");
        int? vendor = null;
        if (Vendor.Trim().Length > 0)
        {
            if (!int.TryParse(Vendor.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var v)) return (null, "Vendor must be the vendor's number, e.g. 23.");
            vendor = v;
        }
        decimal? min = null, max = null;
        if (Min.Trim().Length > 0) { if (!Dec(Min, out var m)) return (null, "Min must be a number."); min = m; }
        if (Max.Trim().Length > 0) { if (!Dec(Max, out var m)) return (null, "Max must be a number."); max = m; }
        return (new ChangeRequest
        {
            Upc = Barcode,
            Price = price,
            For = forQty,
            CaseCost = caseCost,
            Deposit = Deposit.Code,
            Levy = Levy.Code,
            Min = min,
            Max = max,
            ShelfCode = ShelfCode.Trim().Length > 0 ? ShelfCode.Trim() : null,
            VendorId = vendor,
            Reason = Reason.Trim().Length > 0 ? Reason.Trim() : "New item",
            NewItem = new NewItemSpec
            {
                Description = Description.Trim().ToUpperInvariant(),
                PosName = PosName.Trim().ToUpperInvariant(),
                Size = Size.Trim().ToUpperInvariant(),
                CategoryId = Category.Id,
                PacksPerCase = packs,
                UnitsPerPack = units,
            },
        }, null);
    }

    private static bool Dec(string s, out decimal d) =>
        decimal.TryParse(s.Replace("$", "").Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out d);
}
