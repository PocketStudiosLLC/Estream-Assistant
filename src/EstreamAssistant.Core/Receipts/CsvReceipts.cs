using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace EstreamAssistant.Core.Receipts;

public enum CsvDocumentKind
{
    /// <summary>Receipt or invoice lines: new costs, and stock through a stock sheet.</summary>
    Receipt,
    /// <summary>A supplier's price change list (LDB, Liquify): new costs only, nothing received.</summary>
    PriceList,
}

/// <summary>One receipt (or one price list) found in a CSV file, as receipt lines the app can match.</summary>
public sealed record CsvDocument
{
    public required CsvDocumentKind Kind { get; init; }
    /// <summary>Short store name ("Costco", "Superstore", "BC LDB Wholesale").</summary>
    public required string Store { get; init; }
    /// <summary>The store as written in the file ("Costco Wholesale Courtenay #1092").</summary>
    public string StoreAsWritten { get; init; } = "";
    /// <summary>Receipt date, or the date a price list starts.</summary>
    public DateOnly? Date { get; init; }
    public string Number { get; init; } = "";
    /// <summary>Where it came from: "file.csv: Costco #004731". Saved with the receipt (Pending tab, search_receipts).</summary>
    public required string Source { get; init; }
    public required IReadOnlyList<ReceiptLineInput> Lines { get; init; }
    /// <summary>Rows that aren't items (deposits, fees, taxes, discounts), in words: "line 2 DEPOSIT CL $3.20".</summary>
    public IReadOnlyList<string> LeftOut { get; init; } = [];
    /// <summary>Total of the discount rows left out (a negative number), 0 when none.</summary>
    public decimal Discounts { get; init; }
    public decimal? Total { get; init; }

    public string Title => ReceiptNames.Title(Store, Date, "") is { Length: > 0 } t ? t : Source;

    /// <summary>"#004731 · 170 items · $3,506.74", or "358 items · starts Dec 27, 2026".</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (Number.Length > 0) parts.Add("#" + Number);
            parts.Add($"{Lines.Count} item{(Lines.Count == 1 ? "" : "s")}");
            if (Kind == CsvDocumentKind.PriceList) parts.Add("price list");
            if (Total is { } t) parts.Add(t.ToString("C2", CultureInfo.GetCultureInfo("en-CA")));
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>A CSV read into documents, or why it can't be.</summary>
public sealed record CsvImport(IReadOnlyList<CsvDocument> Documents, string? Problem = null);

/// <summary>
/// CSV receipts and price lists, read by the app itself (no Claude). Columns are found by their header names, so
/// files from other suppliers work when their headers say the same things:
/// <list type="bullet">
/// <item>Receipt lines: description, and quantity / unit price / line total; optional date, vendor, document number,
/// line number, item code, UPC. One file can hold many receipts (one per vendor + date + document number).</item>
/// <item>Price lists: a new price column (new_price / new_cost), with UPC and/or SKU, a name, an effective date and
/// the old price. The price is the store's new cost of one unit as listed (one bottle, one pack).</item>
/// </list>
/// </summary>
public static partial class CsvReceipts
{
    public const long MaxBytes = 20_000_000;

    public static bool IsCsv(string path) => Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] DateCols = ["receipt_date", "invoice_date", "date", "effective_date", "effective"];
    private static readonly string[] VendorCols = ["vendor", "supplier", "store", "vendor_name", "supplier_name"];
    private static readonly string[] DocCols = ["document_number", "document", "invoice_number", "invoice", "receipt_number", "receipt", "order_number", "po_number"];
    private static readonly string[] LineCols = ["line_no", "line_number", "line"];
    private static readonly string[] CodeCols = ["item_code", "item_number", "item_no", "code", "product_code", "sku", "ldb_sku", "article"];
    private static readonly string[] UpcCols = ["upc", "ldb_upc", "barcode", "gtin", "ean"];
    private static readonly string[] TextCols = ["description", "product_name", "brand_name", "item_description", "product", "name", "item"];
    private static readonly string[] SizeCols = ["container_size", "size", "pack_size"];
    private static readonly string[] QtyCols = ["quantity", "qty", "cases", "count"];
    private static readonly string[] PriceCols = ["unit_price", "case_price", "price", "cost", "unit_cost"];
    private static readonly string[] TotalCols = ["line_total", "total", "amount", "extended", "extended_price"];
    private static readonly string[] NewPriceCols = ["new_price", "new_cost", "new_unit_price"];
    private static readonly string[] OldPriceCols = ["old_price", "current_price", "old_cost", "current_cost"];
    private static readonly string[] ChangeCols = ["change_type", "change"];
    private static readonly string[] NotesCols = ["notes", "note", "comment"];
    private static readonly string[] DocTotalCols = ["receipt_total", "invoice_total", "document_total"];

    public static CsvImport Read(string text, string fileName)
    {
        var rows = Parse(text);
        if (rows.Count < 2) return new([], $"{fileName} has no rows.");
        var header = rows[0].Select(Norm).ToArray();
        int Col(string[] names) { foreach (var n in names) { var i = Array.IndexOf(header, n); if (i >= 0) return i; } return -1; }
        var cols = new Cols(Col(DateCols), Col(VendorCols), Col(DocCols), Col(LineCols), Col(CodeCols), Col(UpcCols), Col(TextCols),
            Col(SizeCols), Col(QtyCols), Col(PriceCols), Col(TotalCols), Col(NewPriceCols), Col(OldPriceCols), Col(ChangeCols),
            Col(NotesCols), Col(DocTotalCols));
        var body = rows.Skip(1).Where(r => r.Any(c => c.Trim().Length > 0)).ToList();

        if (cols.NewPrice >= 0 && (cols.Upc >= 0 || cols.Code >= 0 || cols.Text >= 0))
            return new(PriceLists(body, cols, fileName));
        if (cols.Text >= 0 && (cols.Qty >= 0 || cols.Price >= 0 || cols.Total >= 0))
            return new(Receipts(body, cols, fileName));
        return new([], $"{fileName}: the columns aren't ones the app knows. A receipt CSV needs a description column and a " +
                       "quantity, price or total column. A price list needs a new_price column and a UPC, SKU or name column.");
    }

    private sealed record Cols(int Date, int Vendor, int Doc, int Line, int Code, int Upc, int Text, int Size, int Qty, int Price,
        int Total, int NewPrice, int OldPrice, int Change, int Notes, int DocTotal);

    // ---- receipts ----------------------------------------------------------------------------------------------

    private static List<CsvDocument> Receipts(List<string[]> body, Cols c, string fileName)
    {
        var docs = new List<CsvDocument>();
        foreach (var g in body.GroupBy(r => (Cell(r, c.Vendor), Cell(r, c.Date), Cell(r, c.Doc))))
        {
            var (vendor, dateText, number) = g.Key;
            var lines = new List<ReceiptLineInput>();
            var leftOut = new List<string>();
            decimal discounts = 0;
            int next = 1;
            var rows = g.ToList();
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                var lineNo = Int(Cell(r, c.Line)) is int n && n > 0 && lines.All(l => l.Line != n) ? n : next;
                next = Math.Max(next, lineNo) + 1;
                var text = Cell(r, c.Text);
                var code = Cell(r, c.Upc) is { Length: > 0 } u ? u : Cell(r, c.Code);
                var qty = Dec(Cell(r, c.Qty));
                var price = Dec(Cell(r, c.Price));
                var total = Dec(Cell(r, c.Total));
                if (IsNotAnItem(text, Cell(r, c.Upc).Length > 0 ? "x" : Cell(r, c.Code), total))
                {
                    if (total is < 0) discounts += total.Value;
                    leftOut.Add($"line {lineNo} {text}{(total is { } t ? " " + Money(t) : "")}");
                    continue;
                }
                var notes = new List<string>();
                // BDL style: "UPC 082488141000 - BECKS 500ML 500C CAN (piece count 1)", the supplier's own number as the code.
                if (BdlUpc().Match(text) is { Success: true } m)
                {
                    if (code.Length > 0 && code != m.Groups[1].Value) notes.Add($"{ShortStore(vendor)} code {code}");
                    code = m.Groups[1].Value;
                    text = m.Groups[2].Value.Trim();
                }
                if (PieceCount().Match(text) is { Success: true } pc)
                {
                    notes.Add($"piece count {pc.Groups[1].Value}");
                    text = text[..pc.Index].TrimEnd();
                }
                if (Cell(r, c.Notes) is { Length: > 0 } note) notes.Add(note);

                // Price of one of the quantity: as written, else total ÷ qty, else the total (one scan at the till).
                decimal? each = price ?? (qty is > 0 && total is { } t2 ? Math.Round(t2 / qty.Value, 4) : total);
                lines.Add(new ReceiptLineInput
                {
                    Line = lineNo,
                    Text = text,
                    Code = code.Length > 0 ? code : null,
                    Qty = qty,
                    CasePrice = each,
                    LineTotal = total,
                    Note = notes.Count > 0 ? string.Join("; ", notes) : null,
                });
            }
            SplitSharedCounts(lines);
            if (lines.Count == 0 && leftOut.Count == 0) continue;
            var store = ShortStore(vendor);
            docs.Add(new CsvDocument
            {
                Kind = CsvDocumentKind.Receipt,
                Store = store,
                StoreAsWritten = vendor,
                Date = Date(dateText),
                Number = number,
                Source = $"{fileName}: {(store.Length > 0 ? store : "receipt")}{(number.Length > 0 ? " #" + number : "")}",
                Lines = lines,
                LeftOut = leftOut,
                Discounts = discounts,
                Total = Dec(rows.Select(r => Cell(r, c.DocTotal)).FirstOrDefault(s => s.Length > 0)),
            });
        }
        return docs;
    }

    /// <summary>
    /// Superstore prints "11 @ 4.50" once for several flavours rung up together: the first row has the count and price,
    /// the rows after it have neither. How many of each came in isn't known, so every row of the group asks.
    /// </summary>
    private static void SplitSharedCounts(List<ReceiptLineInput> lines)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            var head = lines[i];
            if (head.Qty is not > 1 || head.CasePrice is null) continue;
            int end = i;
            while (end + 1 < lines.Count && lines[end + 1] is { Qty: null, CasePrice: null, LineTotal: null }) end++;
            if (end == i) continue;
            var count = head.Qty.Value;
            var range = $"lines {head.Line}–{lines[end].Line}";
            var note = $"{N(count)} at {Money(head.CasePrice.Value)} for {range} together: type how many of this one came in";
            for (int k = i; k <= end; k++)
                lines[k] = lines[k] with
                {
                    Qty = null,
                    CasePrice = head.CasePrice,
                    LineTotal = null,
                    SharedQty = count,
                    Note = lines[k].Note is { Length: > 0 } n ? n + "; " + note : note,
                };
            i = end;
        }
    }

    /// <summary>Deposits, eco fees, taxes, discounts, rounding and surcharges: not items, left off the receipt.</summary>
    internal static bool IsNotAnItem(string text, string code, decimal? total)
    {
        var t = text.Trim().ToUpperInvariant();
        if (t.Length == 0) return true;
        if (total is < 0) return true;
        if (NonItem().IsMatch(t)) return code.Length == 0 || t.StartsWith("DISCOUNT", StringComparison.Ordinal) || t.StartsWith("DEPOSIT", StringComparison.Ordinal);
        return false;
    }

    [GeneratedRegex(@"^(DEPOSIT|ENVIRO|ECO ?FEE|RECYCL|LITTER|BOTTLE DEP|CONTAINER DEP|GST|PST|HST|TAX|PROV\.? ?FUEL TAX|FUEL TAX|ROUNDING|DISCOUNT|INSTANT SAV|COUPON|TPD|CREDIT CARD SURCHARGE|SURCHARGE|SUBTOTAL|TOTAL|CHANGE|CASH|VISA|MASTERCARD|DEBIT)\b")]
    private static partial Regex NonItem();

    [GeneratedRegex(@"^UPC\s+(\d{6,14})\s*-\s*(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex BdlUpc();

    [GeneratedRegex(@"\(\s*piece count\s+(\d+)\s*\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PieceCount();

    // ---- price lists -------------------------------------------------------------------------------------------

    private static List<CsvDocument> PriceLists(List<string[]> body, Cols c, string fileName)
    {
        var docs = new List<CsvDocument>();
        foreach (var g in body.GroupBy(r => (Cell(r, c.Vendor), Cell(r, c.Date))))
        {
            var (vendor, dateText) = g.Key;
            var effective = Date(dateText);
            var lines = new List<ReceiptLineInput>();
            var leftOut = new List<string>();
            int n = 0;
            foreach (var r in g)
            {
                n++;
                var name = Cell(r, c.Text);
                var size = Size(Cell(r, c.Size));
                var text = string.Join(' ', new[] { name, size }.Where(s => s.Length > 0));
                var upc = Cell(r, c.Upc);
                var sku = Cell(r, c.Code);
                var newPrice = Dec(Cell(r, c.NewPrice));
                if (newPrice is not > 0)
                {
                    leftOut.Add($"line {n} {text}: no new price");
                    continue;
                }
                var notes = new List<string>();
                var change = Cell(r, c.Change);
                var old = Dec(Cell(r, c.OldPrice));
                if (old is { } o) notes.Add($"{(change.Length > 0 ? change + ": " : "")}{Money(o)} → {Money(newPrice.Value)}");
                else if (change.Length > 0) notes.Add(change);
                if (upc.Length > 0 && sku.Length > 0) notes.Add($"SKU {sku}");
                if (Cell(r, c.Notes) is { Length: > 0 } note) notes.Add(note);
                lines.Add(new ReceiptLineInput
                {
                    Line = n,
                    Text = text.Length > 0 ? text : upc.Length > 0 ? upc : sku,
                    // The UPC finds the item; without one the SKU may be the item's shelf code.
                    Code = upc.Length > 0 ? upc : sku.Length > 0 ? sku : null,
                    UnitPrice = newPrice,
                    PriceOnly = true,
                    Effective = effective,
                    ListedWas = old,
                    Note = notes.Count > 0 ? string.Join("; ", notes) : null,
                });
            }
            if (lines.Count == 0 && leftOut.Count == 0) continue;
            var store = ShortStore(vendor);
            docs.Add(new CsvDocument
            {
                Kind = CsvDocumentKind.PriceList,
                Store = store.Length > 0 ? store : Path.GetFileNameWithoutExtension(fileName),
                StoreAsWritten = vendor,
                Date = effective,
                Source = $"{fileName}: price list{(store.Length > 0 ? " " + store : "")}",
                Lines = lines,
                LeftOut = leftOut,
            });
        }
        return docs;
    }

    /// <summary>LDB sizes are litres: ".750" → "750ML", "1.140" → "1.14L", "8 x .355" → "8X355ML".</summary>
    internal static string Size(string s)
    {
        s = s.Trim();
        if (s.Length == 0) return "";
        var m = Regex.Match(s, @"^(?:(\d+)\s*[xX]\s*)?(\d*\.\d+|\d+)$");
        if (!m.Success || !decimal.TryParse(m.Groups[2].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var litres)) return s;
        var each = litres < 1 ? N(litres * 1000) + "ML" : N(litres) + "L";
        return m.Groups[1].Success ? $"{m.Groups[1].Value}X{each}" : each;
    }

    // ---- shared ------------------------------------------------------------------------------------------------

    /// <summary>
    /// The store name receipts are known by, so a CSV receipt and a photo of one share remembered picks:
    /// "Costco Wholesale Courtenay #1092" → "Costco", "Real Canadian Superstore" → "Superstore".
    /// </summary>
    public static string ShortStore(string vendor)
    {
        var v = vendor.Trim();
        var u = v.ToUpperInvariant();
        if (u.Contains("COSTCO", StringComparison.Ordinal)) return "Costco";
        if (u.Contains("SUPERSTORE", StringComparison.Ordinal)) return "Superstore";
        // "BDL (Brewers Distributor Ltd)" → "BDL"; "Store #12" → "Store".
        v = Regex.Replace(v, @"\s*\(.*\)\s*$", "");
        v = Regex.Replace(v, @"\s*#\s*\d+\s*$", "");
        return v.Trim();
    }

    private static DateOnly? Date(string s)
    {
        string[] formats = ["yyyy-MM-dd", "yyyy/MM/dd", "M/d/yyyy", "d/M/yyyy", "MMM d yyyy", "MMM d, yyyy", "yyyyMMdd"];
        return DateOnly.TryParseExact(s.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }

    private static string Cell(string[] row, int i) => i >= 0 && i < row.Length ? row[i].Trim() : "";

    private static decimal? Dec(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = s.Trim().Replace("$", "", StringComparison.Ordinal).Replace(",", "", StringComparison.Ordinal);
        if (t.StartsWith('(') && t.EndsWith(')')) t = "-" + t[1..^1];
        return decimal.TryParse(t, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    private static int? Int(string s) => int.TryParse(s.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static string Norm(string h) =>
        string.Join('_', h.Trim().Trim('﻿').ToLowerInvariant().Split([' ', '-', '.', '#'], StringSplitOptions.RemoveEmptyEntries));

    private static string Money(decimal v) => v.ToString("C2", CultureInfo.GetCultureInfo("en-CA"));
    private static string N(decimal v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>RFC 4180: quoted cells may hold commas, quotes ("") and line breaks.</summary>
    internal static List<string[]> Parse(string text)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var cell = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else cell.Append(ch);
                continue;
            }
            switch (ch)
            {
                case '"' when cell.Length == 0: quoted = true; break;
                case ',': row.Add(cell.ToString()); cell.Clear(); break;
                case '\r': break;
                case '\n':
                    row.Add(cell.ToString()); cell.Clear();
                    rows.Add(row.ToArray()); row.Clear();
                    break;
                default: cell.Append(ch); break;
            }
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row.ToArray()); }
        return rows;
    }
}
