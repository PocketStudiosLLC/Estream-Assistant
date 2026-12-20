using System.Globalization;
using System.Text;
using EstreamAssistant.Core.Data;
using EstreamAssistant.Core.Logging;
using EstreamAssistant.Core.Models;
using EstreamAssistant.Core.Upc;

namespace EstreamAssistant.Core.Changes;

/// <summary>
/// Safety rules for a NEW item (mirror of New-EsItem.ps1; eStream-map.md, New Item editor). Skipped when the barcode is
/// already in eStream (also with or without its check digit), the barcode isn't a real one, a text has characters the
/// scripts can't type, the category doesn't exist, the price or pack size isn't valid, or stock is set (stock goes in on
/// a stock sheet afterwards).
/// </summary>
public static class NewItemValidator
{
    public const int MaxDescription = 50;
    public const int MaxPosName = 20;
    public const int MaxSize = 20;
    public const decimal MaxPackSize = 10_000m;

    /// <summary>
    /// <paramref name="lookup"/> is the UPC lookup of the new barcode (exact, then without / with a check digit):
    /// anything found means the item is already in eStream.
    /// </summary>
    public static ValidationResult Validate(UpcLookupResult lookup, ChangeRequest req, CodeTables codes, IReadOnlyList<CategoryInfo> categories)
    {
        var spec = req.NewItem ?? throw new ArgumentException("Not a new item.", nameof(req));
        if (lookup.Item is { } there)
            return Skip(lookup.MatchedBy is { Kind: not UpcCandidateKind.Exact }
                ? $"eStream already has {there.Description.Trim()} under {there.Upc} (the same barcode {(lookup.MatchedBy.Kind == UpcCandidateKind.WithoutLastDigit ? "without" : "with")} its check digit). Use that item."
                : $"Already in eStream: {there.Description.Trim()}{(there.Inactive ? " (switched off in eStream: scan it and press Turn back on)" : "")}. Change it instead of making it.");

        if (BarcodeProblem(UpcNormalizer.Normalize(req.Upc)) is { } bad) return Skip(bad);

        var fields = new List<FieldChange>();
        void Text(ChangeField f, string value) => fields.Add(new(f, "new", value, 0, 0));
        void Num(ChangeField f, string text, decimal value) => fields.Add(new(f, "new", text, 0, value));

        var desc = spec.Description.Trim();
        if (desc.Length == 0) return Skip("The new item needs a description.");
        if (desc.Length > MaxDescription) return Skip($"The description is {desc.Length} characters; eStream takes {MaxDescription}.");
        if (TextProblem(desc) is { } dp) return Skip($"Description: {dp}");
        Text(ChangeField.Description, desc);

        var pos = spec.PosName.Trim();
        if (pos.Length > MaxPosName) return Skip($"The POS name is {pos.Length} characters; eStream takes {MaxPosName}.");
        if (TextProblem(pos) is { } pp) return Skip($"POS name: {pp}");
        if (pos.Length > 0) Text(ChangeField.PosName, pos);

        var size = spec.Size.Trim();
        if (size.Length > MaxSize) return Skip($"The size is {size.Length} characters; eStream takes {MaxSize}.");
        if (TextProblem(size) is { } sp) return Skip($"Size: {sp}");
        if (size.Length > 0) Text(ChangeField.Size, size);

        if (categories.Count == 0) return Skip("The categories couldn't be read from eStream, so the category can't be checked. Try again.");
        if (categories.FirstOrDefault(c => c.Id == spec.CategoryId) is not { } cat)
            return Skip(spec.CategoryId == 0 ? "Pick a category for the new item." : $"Category {spec.CategoryId} doesn't exist in eStream.");
        Num(ChangeField.Category, $"{cat.Id} {cat.Name.Trim()}", cat.Id);

        if (req.Price is not decimal price) return Skip("The new item needs a price.");
        if (price <= 0 || price > ChangeValidator.MaxPrice) return Skip($"Price {M(price)} isn't valid.");
        if (decimal.Round(price, 2) != price) return Skip($"Price {price} has more than 2 decimals.");
        var forQty = req.For ?? 1;
        if (forQty < 1 || forQty != decimal.Truncate(forQty)) return Skip($"For must be a whole number of at least 1 (got {forQty}).");
        if (ChangeValidator.ForPriceProblem(price, (int)forQty) is { } fp) return Skip(fp);
        Num(ChangeField.Price, M(price), price);
        if (forQty > 1) Num(ChangeField.For, N(forQty), forQty);

        var caseCost = req.CaseCost ?? 0;
        // New-EsItem.ps1 refuses a case cost of 0 (hand-off 7: the form sent $0.00 and SAVE stopped at the check).
        if (caseCost <= 0) return Skip("Type the case cost: a new item needs one above $0.");
        if (caseCost > 100_000) return Skip($"Case cost {M(caseCost)} isn't valid.");
        if (decimal.Round(caseCost, 2) != caseCost) return Skip($"Case cost {caseCost} has more than 2 decimals.");
        Num(ChangeField.CaseCost, M(caseCost), caseCost);

        foreach (var (f, v) in new[] { (ChangeField.PacksPerCase, spec.PacksPerCase), (ChangeField.UnitsPerPack, spec.UnitsPerPack) })
        {
            if (v < 1 || v > MaxPackSize || v != decimal.Truncate(v))
                return Skip($"{(f == ChangeField.PacksPerCase ? "Packs per case" : "Units per pack")} must be a whole number from 1 to {MaxPackSize:0} (got {N(v)}).");
            Num(f, N(v), v);
        }

        var dep = req.Deposit ?? 0;
        if (dep != 0 && codes.Deposits.All(d => d.Code != dep)) return Skip($"Deposit code {dep} doesn't exist.");
        if (dep != 0) Num(ChangeField.Deposit, dep.ToString(CultureInfo.InvariantCulture), dep);
        var levy = req.Levy ?? 0;
        if (levy != 0 && codes.Levies.All(l => l.Code != levy)) return Skip($"Fee/levy code {levy} doesn't exist.");
        if (levy != 0) Num(ChangeField.Levy, levy.ToString(CultureInfo.InvariantCulture), levy);

        if (req.OnHand is not null)
            return Skip("Stock isn't set when making an item. Make it first, then add the stock on a stock sheet.");
        if (req.Min is decimal min && (min < 0 || min > 1_000_000)) return Skip($"Min {min} isn't valid.");
        if (req.Max is decimal max && (max < 0 || max > 1_000_000)) return Skip($"Max {max} isn't valid.");
        if (req.Min is decimal mn && req.Max is decimal mx && mn > mx) return Skip($"Min ({N(mn)}) would be more than Max ({N(mx)}).");
        if (req.Min is decimal m1 && m1 > 0) Num(ChangeField.Min, N(m1), m1);
        if (req.Max is decimal m2 && m2 > 0) Num(ChangeField.Max, N(m2), m2);

        if (req.ShelfCode?.Trim() is { Length: > 0 } sc)
        {
            if (sc.Length > ChangeValidator.MaxShelfCode || sc.IndexOfAny([',', '"', '\'', '\r', '\n']) >= 0)
                return Skip($"Shelf code '{sc}' isn't valid.");
            Text(ChangeField.ShelfCode, sc);
        }
        if (req.VendorId is int vendor)
        {
            if (vendor is <= 0 or > 99999) return Skip($"Vendor {vendor} isn't valid.");
            Num(ChangeField.Vendor, vendor.ToString(CultureInfo.InvariantCulture), vendor);
        }

        return new(fields, null, false);
    }

    /// <summary>
    /// The categories that fit what the owner typed: a number matches the start of the category number
    /// ("205" finds 20510), words match anywhere in the name ("chip"); "chips 205" needs both. Exact number first,
    /// then names that start with the text, then the rest by name. Empty text = all of them.
    /// A picked label like "CHIPS · 20510" finds that category.
    /// </summary>
    public static IReadOnlyList<CategoryInfo> MatchCategories(IReadOnlyList<CategoryInfo> categories, string? text)
    {
        var q = (text ?? "").Trim();
        if (q.Length == 0) return categories.OrderBy(c => c.Name.Trim(), StringComparer.OrdinalIgnoreCase).ToList();
        int dot = q.LastIndexOf('·');
        if (dot >= 0 && int.TryParse(q[(dot + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var picked)
            && categories.FirstOrDefault(c => c.Id == picked) is { } one)
            return [one];
        var words = q.Split([' ', '·', '-', ','], StringSplitOptions.RemoveEmptyEntries);
        bool Fits(CategoryInfo c, string w)
        {
            var name = c.Name.Trim();
            if (w.All(char.IsAsciiDigit) && c.Id.ToString(CultureInfo.InvariantCulture).StartsWith(w, StringComparison.Ordinal)) return true;
            return name.Contains(w, StringComparison.OrdinalIgnoreCase);
        }
        return categories.Where(c => words.All(w => Fits(c, w)))
            .OrderBy(c => c.Id.ToString(CultureInfo.InvariantCulture) == q ? 0 : c.Name.Trim().StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .ThenBy(c => c.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Null when <paramref name="digits"/> can be a new item's barcode: a 4-7 digit PLU, or an 8, 12, 13 or 14 digit
    /// barcode with the right check digit (a typo is caught here, not after the item is made).
    /// </summary>
    public static string? BarcodeProblem(string digits)
    {
        var d = digits.TrimStart('0');
        if (d.Length == 0 || digits.Any(c => c is < '0' or > '9')) return "The barcode must be digits only.";
        if (digits.Length is >= 4 and <= 7 && d.Length >= 4) return null;
        if (digits.Length is 8 or 12 or 13 or 14)
            return UpcNormalizer.HasValidCheckDigit(digits) ? null : $"{digits} isn't a valid barcode (its last digit is wrong). Scan it instead of typing it.";
        if (digits.Length is 11 && UpcNormalizer.HasValidCheckDigit("0" + digits)) return null; // a UPC-A with its leading 0 dropped
        return $"{digits} isn't a barcode eStream can use ({digits.Length} digits). Scan the item's barcode.";
    }

    /// <summary>The store's scripts type text with SendKeys and refuse quotes; commas would break the CSV.</summary>
    public static string? TextProblem(string s)
    {
        if (s.IndexOfAny(['"', '\'', ',', '\r', '\n', '\t']) >= 0) return "no quotes, commas or line breaks.";
        if (s.IndexOfAny(['{', '}', '[', ']', '(', ')', '+', '^', '%', '~']) >= 0) return "no { } [ ] ( ) + ^ % ~ (eStream's keyboard typing uses them).";
        if (s.Any(c => c > 126 || c < 32)) return "plain letters, numbers and punctuation only (no accents or symbols).";
        return null;
    }

    /// <summary>Makes free text (a receipt line, a chat name) fit eStream: capitals, no characters the scripts refuse.</summary>
    public static string Clean(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new StringBuilder();
        foreach (var raw in s.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(raw) == UnicodeCategory.NonSpacingMark) continue;
            var c = raw switch { ',' or '\t' or '\r' or '\n' => ' ', '(' or '[' or '{' => ' ', ')' or ']' or '}' => ' ', '+' => '&', '%' => ' ', _ => raw };
            if (c is '"' or '\'' or '^' or '~' || c > 126 || c < 32) continue;
            sb.Append(char.ToUpperInvariant(c));
        }
        var text = string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= max ? text : text[..max].TrimEnd();
    }

    private static ValidationResult Skip(string reason) => new([], reason, false);
    private static string M(decimal v) => ChangeValidator.M(v);
    private static string N(decimal v) => ChangeValidator.N(v);
}

/// <summary>
/// newitems.csv for New-EsItem.ps1 (eStream-map.md, Scripts):
/// UPC,Description,PosName,Size,CategoryID,Price,For,CaseCost,PacksPerCase,UnitsPerPack,Deposit,Levy,ShelfCode,VendorID,Min,Max
/// Blank = leave eStream's default. Texts never hold commas or quotes (NewItemValidator), so nothing is quoted.
/// UTF-8 without BOM, CRLF.
/// </summary>
public static class NewItemsCsv
{
    public const string Header = "UPC,Description,PosName,Size,CategoryID,Price,For,CaseCost,PacksPerCase,UnitsPerPack,Deposit,Levy,ShelfCode,VendorID,Min,Max";

    public static string Write(IEnumerable<ChangeRow> rows)
    {
        var sb = new StringBuilder(Header).Append("\r\n");
        foreach (var r in rows)
        {
            string T(ChangeField f) => r.Fields.FirstOrDefault(x => x.Field == f)?.New ?? "";
            string F(ChangeField f, string format) =>
                r.Fields.FirstOrDefault(x => x.Field == f) is { } fc ? fc.NewValue.ToString(format, CultureInfo.InvariantCulture) : "";
            sb.AppendJoin(',',
                r.Upc.ToString(CultureInfo.InvariantCulture),
                T(ChangeField.Description), T(ChangeField.PosName), T(ChangeField.Size),
                F(ChangeField.Category, "0"),
                F(ChangeField.Price, "0.00"),
                r.Fields.Any(f => f.Field == ChangeField.For) ? F(ChangeField.For, "0") : "1",
                F(ChangeField.CaseCost, "0.00"),
                F(ChangeField.PacksPerCase, "0"), F(ChangeField.UnitsPerPack, "0"),
                r.Fields.Any(f => f.Field == ChangeField.Deposit) ? F(ChangeField.Deposit, "0") : "0",
                r.Fields.Any(f => f.Field == ChangeField.Levy) ? F(ChangeField.Levy, "0") : "0",
                T(ChangeField.ShelfCode), F(ChangeField.Vendor, "0"),
                F(ChangeField.Min, "0.##"), F(ChangeField.Max, "0.##"))
              .Append("\r\n");
        }
        return sb.ToString();
    }
}

/// <summary>Makes new items in eStream. Apply is only ever called from the owner's SAVE (or the Yes in change_item_now's window).</summary>
public interface INewItemExecutor
{
    string Name { get; }
    /// <summary>False when New-EsItem.ps1 isn't in the engine folder: new-item rows are then skipped with what to do.</summary>
    bool IsAvailable { get; }
    /// <summary>Opens New Item, types every value, reads them back, then Exit WITHOUT saving. Results: DryRun per row.</summary>
    Task<ExecutorRun> DryRunAsync(string csv, int items, CancellationToken ct);
    /// <summary>Makes the items and reads every value back from the database. Results: Saved / Unverified / Failed / Skipped.</summary>
    Task<ExecutorRun> ApplyAsync(string csv, int items, CancellationToken ct);
}

/// <summary>Dev stand-in: a mock save adds the item to the MOCK data only.</summary>
public sealed class MockNewItemExecutor(IItemRepository repo, string? resultsFolder = null) : INewItemExecutor
{
    public string Name => "Mock new items";
    public bool IsAvailable { get; init; } = true;
    public TimeSpan Delay { get; init; } = TimeSpan.FromSeconds(1);
    public HashSet<long> FailUpcs { get; init; } = [];
    public HashSet<long> UnverifiedUpcs { get; init; } = [];
    public int ApplyCalls { get; private set; }

    public Task<ExecutorRun> DryRunAsync(string csv, int items, CancellationToken ct) => RunAsync(csv, apply: false, ct);
    public Task<ExecutorRun> ApplyAsync(string csv, int items, CancellationToken ct) { ApplyCalls++; return RunAsync(csv, apply: true, ct); }

    private async Task<ExecutorRun> RunAsync(string csv, bool apply, CancellationToken ct)
    {
        await Task.Delay(Delay, ct).ConfigureAwait(false);
        var records = ResultsCsv.ParseRecords(csv);
        var header = records[0];
        var results = new List<EngineResult>();
        foreach (var r in records.Skip(1).Where(r => r.Count >= 1 && r[0].Length > 0))
        {
            var c = header.Zip(r).ToDictionary(p => p.First, p => p.Second);
            var upc = long.Parse(c["UPC"], CultureInfo.InvariantCulture);
            var u = c["UPC"];
            var desc = c.GetValueOrDefault("Description", "");
            if (await repo.GetByBarcodeAsync(upc, ct).ConfigureAwait(false) is not null) { results.Add(new(u, desc, "", "Skipped", "UPC already in Inventory")); continue; }
            if (FailUpcs.Contains(upc)) { results.Add(new(u, desc, "", "Failed", "New Item editor did not open (simulated)")); continue; }
            if (!apply) { results.Add(new(u, desc, "", "DryRun", "Values typed in a New Item, then Exit without saving (simulated)")); continue; }
            decimal D(string k) => c.TryGetValue(k, out var v) && v.Length > 0 ? decimal.Parse(v, CultureInfo.InvariantCulture) : 0;
            var packs = Math.Max(1, D("PacksPerCase"));
            var units = Math.Max(1, D("UnitsPerPack"));
            var item = new Item
            {
                Upc = upc,
                Description = desc,
                Price = UnverifiedUpcs.Contains(upc) ? 0 : D("Price"),
                For = (int)Math.Max(1, D("For")),
                CaseCost = D("CaseCost"),
                PacksPerCase = packs,
                UnitsPerPack = units,
                UnitCost = Math.Round(D("CaseCost") / (packs * units), 4),
                Deposit = (int)D("Deposit"),
                Levy = (int)D("Levy"),
                Min = D("Min"),
                Max = D("Max"),
                CategoryId = (int)D("CategoryID"),
                ShelfCode = c.GetValueOrDefault("ShelfCode", ""),
                VendorIds = D("VendorID") > 0 ? [(int)D("VendorID")] : [],
                LastUpdated = DateTime.Now,
            };
            if (repo is MockItemRepository mock) mock.SimulateEngineSave(item);
            results.Add(UnverifiedUpcs.Contains(upc)
                ? new(u, desc, "", "Unverified", "Item made, but the price read back as 0 (simulated)")
                : new(u, desc, "", "Saved", "Item made and every value read back OK (simulated)"));
        }
        string? file = null;
        if (resultsFolder is not null)
        {
            Directory.CreateDirectory(resultsFolder);
            file = Path.Combine(resultsFolder, $"newitems_{DateTime.Now:yyyyMMdd-HHmmss}{(apply ? "" : "_DRYRUN")}_results.csv");
            await File.WriteAllTextAsync(file, ResultsCsv.Write(results), ct).ConfigureAwait(false);
        }
        return new ExecutorRun(results, null, $"Mock new items ({(apply ? "save" : "dry run")}).", file) { Exit = 0 };
    }
}

/// <summary>
/// The real script on the store PC: New-EsItem.ps1 -Path newitems.csv [-DryRun] (eStream-map.md, Scripts).
/// Ends with a RESULT line naming its results CSV (UPC,Description,Changes,Status,Message). The CSV goes to the app's
/// runs folder, never Inbox\.
/// </summary>
public sealed class PowerShellNewItemExecutor(string engineFolder, string runsFolder, AppLog? log = null) : INewItemExecutor
{
    public const string Script = "New-EsItem.ps1";

    public string Name => "PowerShell new items";
    public bool IsAvailable => File.Exists(Path.Combine(engineFolder, Script));
    public TimeSpan BaseTimeout { get; init; } = TimeSpan.FromSeconds(120);
    /// <summary>Making an item = the New Item editor, a save, then the normal editor for the other tabs, then a read-back.</summary>
    public TimeSpan PerItemTimeout { get; init; } = TimeSpan.FromSeconds(150);

    public Task<ExecutorRun> DryRunAsync(string csv, int items, CancellationToken ct) => RunAsync(csv, items, dryRun: true, ct);
    public Task<ExecutorRun> ApplyAsync(string csv, int items, CancellationToken ct) => RunAsync(csv, items, dryRun: false, CancellationToken.None);

    private async Task<ExecutorRun> RunAsync(string csv, int items, bool dryRun, CancellationToken ct)
    {
        Directory.CreateDirectory(runsFolder);
        var path = Path.Combine(runsFolder, $"newitems_{DateTime.Now:yyyyMMdd-HHmmss}{(dryRun ? "_dry" : "")}.csv");
        await File.WriteAllBytesAsync(path, ChangesCsv.Encode(csv), CancellationToken.None).ConfigureAwait(false);
        List<string> args = ["-Path", path];
        if (dryRun) args.Add("-DryRun");
        // A real run is never cancelled half-way: a half-made item is worse than waiting.
        var run = await EngineScripts.RunAsync(engineFolder, Script, args, BaseTimeout + PerItemTimeout * items, ct, log).ConfigureAwait(false);
        return run.ToExecutorRun(dryRun ? "new item dry run" : "new item save");
    }
}
