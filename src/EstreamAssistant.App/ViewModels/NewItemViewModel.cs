using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EstreamAssistant.Core.Changes;
using EstreamAssistant.Core.Models;
using EstreamAssistant.Core.Pricing;

namespace EstreamAssistant.App.ViewModels;

public sealed record CodeOption(int Code, string Label);

/// <summary>A category in the New item form's list. The text is what the box shows once it's picked.</summary>
public sealed record CategoryOption(CategoryInfo Info)
{
    public string Label { get; } = $"{Info.Name.Trim()} · {Info.Id.ToString(CultureInfo.InvariantCulture)}";
    public string Dept { get; } = Info.DeptName.Trim().Length > 0 ? Info.DeptName.Trim() : "";
    public override string ToString() => Label;
}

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
        _allCategories = categories.GroupBy(c => c.Id).Select(g => new CategoryOption(g.First())).ToList();
        _byId = _allCategories.ToDictionary(c => c.Info.Id);
        Deposits = [new CodeOption(0, "0 · none"), .. codes.Deposits.Select(d => new CodeOption(d.Code, $"{d.Code} · {d.Description.Trim()} ({d.Amount.ToString("C2", Ca)})"))];
        Levies = [new CodeOption(0, "0 · none"), .. codes.Levies.Select(l => new CodeOption(l.Code, $"{l.Code} · {l.Description.Trim()} ({l.Amount.ToString("C2", Ca)})"))];
        _description = spec.Description;
        _posName = spec.PosName;
        _size = spec.Size;
        _category = _byId.GetValueOrDefault(spec.CategoryId);
        _categoryText = _category?.Label ?? "";
        CategoryChoices = new(Options(""));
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
    private readonly List<CategoryOption> _allCategories;
    private readonly Dictionary<int, CategoryOption> _byId;
    /// <summary>The categories that fit what's typed in the Category box (number or part of the name).</summary>
    public System.Collections.ObjectModel.ObservableCollection<CategoryOption> CategoryChoices { get; }
    public IReadOnlyList<CodeOption> Deposits { get; }
    public IReadOnlyList<CodeOption> Levies { get; }
    public IReadOnlyList<string> Notes { get; }
    public string LookAlikes { get; }

    [ObservableProperty] private string _description;
    [ObservableProperty] private string _posName;
    [ObservableProperty] private string _size;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RuleLabel))] private CategoryOption? _category;
    [ObservableProperty] private string _categoryText;
    [ObservableProperty] private bool _categoryListOpen;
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

    public string RuleLabel => "Price from cost (" + _ruleFor(PickedCategory()?.Info).Label + ")";

    private IEnumerable<CategoryOption> Options(string text) =>
        NewItemValidator.MatchCategories(_allCategories.Select(c => c.Info).ToList(), text).Select(c => _byId[c.Id]);

    /// <summary>Typing in the Category box: the list shows only what fits; a whole category number picks it.</summary>
    partial void OnCategoryTextChanged(string value)
    {
        if (Category is not null && value == Category.Label) return;
        var fits = Options(value).ToList();
        CategoryChoices.Clear();
        foreach (var c in fits) CategoryChoices.Add(c);
        var exact = fits.FirstOrDefault(c => c.Info.Id.ToString(CultureInfo.InvariantCulture) == value.Trim());
        if (exact is not null) Category = exact;
        CategoryListOpen = value.Trim().Length > 0 && fits.Count > 0;
        OnPropertyChanged(nameof(RuleLabel));
    }

    /// <summary>Leaving the Category box: it shows the picked category's full name (or stays as typed if none fits).</summary>
    public void CommitCategoryText()
    {
        CategoryListOpen = false;
        if (PickedCategory() is not { } c) return;
        Category = c;
        CategoryText = c.Label;
    }

    /// <summary>The picked category, or the one the typed text names (a number, or a name only one category has).</summary>
    private CategoryOption? PickedCategory()
    {
        if (Category is not null && (CategoryText.Trim().Length == 0 || CategoryText == Category.Label)) return Category;
        var fits = Options(CategoryText).ToList();
        return fits.FirstOrDefault(c => c.Info.Id.ToString(CultureInfo.InvariantCulture) == CategoryText.Trim()
                                        || string.Equals(c.Info.Name.Trim(), CategoryText.Trim(), StringComparison.OrdinalIgnoreCase))
               ?? (fits.Count == 1 ? fits[0] : null);
    }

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
        var rule = _ruleFor(PickedCategory()?.Info);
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
        // Everything that's missing in one line, so the owner fills the form in one go instead of one message at a
        // time (the owner got "Type the price" on a form that only had a category).
        var missing = new List<string>();
        if (Description.Trim().Length == 0) missing.Add("Description");
        var category = PickedCategory();
        if (category is null && CategoryText.Trim().Length == 0) missing.Add("Category");
        if (CaseCost.Trim().Length == 0 || Dec(CaseCost, out var cc0) && cc0 == 0) missing.Add("Case cost");
        if (Packs.Trim().Length == 0 || Dec(Packs, out var p0) && p0 == 0) missing.Add("Packs");
        if (Units.Trim().Length == 0 || Dec(Units, out var u0) && u0 == 0) missing.Add("Units");
        if (Price.Trim().Length == 0 || Dec(Price, out var pr0) && pr0 == 0) missing.Add("Price");
        if (For.Trim().Length == 0) missing.Add("For");
        if (missing.Count > 0) return (null, "Missing: " + string.Join(", ", missing) + ".");

        // Then values that are there but wrong.
        if (category is null) return (null, "Pick one category from the list.");
        if (!Dec(CaseCost, out var caseCost) || caseCost < 0) return (null, "Case cost must be a number above 0, like 12.00.");
        if (!Dec(Packs, out var packs) || packs < 1 || packs != decimal.Truncate(packs)) return (null, "Packs must be a whole number, like 1.");
        if (!Dec(Units, out var units) || units < 1 || units != decimal.Truncate(units)) return (null, "Units must be a whole number, like 12.");
        if (!Dec(Price, out var price) || price < 0) return (null, "Price must be a number above 0, like 4.79.");
        if (!int.TryParse(For.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var forQty) || forQty < 1) return (null, "For must be a whole number, like 1 or 2.");
        int? vendor = null;
        if (Vendor.Trim().Length > 0)
        {
            if (!int.TryParse(Vendor.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var v)) return (null, "Vendor must be the vendor's number, e.g. 23.");
            vendor = v;
        }
        decimal? min = null, max = null;
        if (Min.Trim().Length > 0) { if (!Dec(Min, out var m)) return (null, "Min must be a number."); min = m; }
        if (Max.Trim().Length > 0) { if (!Dec(Max, out var m)) return (null, "Max must be a number."); max = m; }
        if (min is decimal lo && max is decimal hi && lo > hi) return (null, $"Min ({lo:0.##}) is above Max ({hi:0.##}).");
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
                CategoryId = category.Info.Id,
                PacksPerCase = packs,
                UnitsPerPack = units,
            },
        }, null);
    }

    private static bool Dec(string s, out decimal d) =>
        decimal.TryParse(s.Replace("$", "").Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out d);
}
