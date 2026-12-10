using System.Globalization;
using System.Text.Json;
using EstreamAssistant.Core.Changes;
using EstreamAssistant.Core.Data;
using EstreamAssistant.Core.Models;
using EstreamAssistant.Core.Pricing;
using EstreamAssistant.Core.Search;
using EstreamAssistant.Core.Settings;
using EstreamAssistant.Core.Upc;

namespace EstreamAssistant.Core.Claude;

/// <summary>Outcome of one tool call. <see cref="Json"/> goes back to Claude as the tool_result.</summary>
public sealed record ToolOutcome(string Json, bool IsError, UpcLookupResult? ShownItem = null)
{
    public static ToolOutcome Error(string message) =>
        new(JsonSerializer.Serialize(new { error = message }), true);
}

/// <summary>
/// Runs Claude's tool calls against the app (the "ToolRouter" in the spec).
/// Re-validates every input on the app side, whatever the schema said.
/// Independent of the Anthropic SDK so it can be unit-tested without API calls.
/// </summary>
public sealed class ToolExecutor
{
    private readonly ItemLookupService _lookup;
    private readonly AppSettings _settings;
    private readonly PendingChanges? _pending;
    private readonly Counts.StockCounts? _counts;
    private readonly Receipts.ReceiptSession? _receipt;
    private readonly Reports.ReportService? _reports;
    private readonly Labels.LabelQueue? _labels;
    private readonly Labels.EStreamLabels? _eStreamLabels;
    /// <summary>Receipts saved for later or finished (search_receipts). Set at startup.</summary>
    public Receipts.SavedReceipts? Saved { get; init; }
    private CodeTables? _codes;

    /// <summary>How many report rows go back to Claude (the full list is on the Reports tab).</summary>
    public const int ReportRowsForClaude = 40;

    /// <summary>How many list_items rows go back to Claude (the total count is always exact).</summary>
    public const int ListRowsForClaude = 150;

    /// <summary>
    /// Set by the app: a second change list used only by change_item_now (one item at a time), so the owner's own
    /// Pending changes list is never touched.
    /// </summary>
    public PendingChanges? Direct { get; set; }

    /// <summary>
    /// Set by the app: asks the owner Yes/No in the app's own window (never through Claude). True = Yes.
    /// change_item_now runs only after a Yes.
    /// </summary>
    public Func<string, Task<bool>>? AskOwner { get; set; }

    /// <summary>Set by the app: fills in new items (new_item_draft).</summary>
    public NewItemDrafter? Drafter { get; set; }

    public ToolExecutor(ItemLookupService lookup, AppSettings settings, PendingChanges? pending = null, Counts.StockCounts? counts = null,
        Receipts.ReceiptSession? receipt = null, Reports.ReportService? reports = null, Labels.LabelQueue? labels = null,
        Labels.EStreamLabels? eStreamLabels = null)
    {
        _eStreamLabels = eStreamLabels;
        _labels = labels;
        _reports = reports;
        _lookup = lookup;
        _settings = settings;
        _pending = pending;
        _counts = counts;
        _receipt = receipt;
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task<ToolOutcome> ExecuteAsync(string name, IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct = default)
    {
        try
        {
            return name switch
            {
                ChatTools.LookupItem => await LookupItemAsync(input, ct).ConfigureAwait(false),
                ChatTools.FindItems => await FindItemsAsync(input, ct).ConfigureAwait(false),
                ChatTools.ListItems => await ListItemsAsync(input, ct).ConfigureAwait(false),
                ChatTools.GetCodes => await GetCodesAsync(ct).ConfigureAwait(false),
                ChatTools.CalcPrice => CalcPrice(input),
                ChatTools.StageChanges => await StageChangesAsync(input, ct).ConfigureAwait(false),
                ChatTools.StageShelfCodes => await StageShelfCodesAsync(input, ct).ConfigureAwait(false),
                ChatTools.ChangeItemNow => await ChangeItemNowAsync(input, ct).ConfigureAwait(false),
                ChatTools.NewItemDraft => await NewItemDraftAsync(input, ct).ConfigureAwait(false),
                ChatTools.MakeNewItem => await MakeNewItemAsync(input, ct).ConfigureAwait(false),
                ChatTools.RunDryRun => await RunDryRunAsync(ct).ConfigureAwait(false),
                ChatTools.StockCountPreview => await StockCountPreviewAsync(input, ct).ConfigureAwait(false),
                ChatTools.CreateStockSheet => await CreateStockSheetAsync(input, ct).ConfigureAwait(false),
                ChatTools.ShowReceiptLines => await ShowReceiptLinesAsync(input, ct).ConfigureAwait(false),
                ChatTools.PriceReceiptLines => PriceReceiptLines(input),
                ChatTools.StockReport => await StockReportAsync(input, ct).ConfigureAwait(false),
                ChatTools.StockSheets => await StockSheetsAsync(input, ct).ConfigureAwait(false),
                ChatTools.StoreReport => await StoreReportAsync(input, ct).ConfigureAwait(false),
                ChatTools.ItemSales => await ItemSalesAsync(input, ct).ConfigureAwait(false),
                ChatTools.ReceiptStockSheet => await ReceiptStockSheetAsync(input, ct).ConfigureAwait(false),
                ChatTools.QueueShelfLabels => await QueueShelfLabelsAsync(ct).ConfigureAwait(false),
                ChatTools.SavedReceipts => SavedReceiptLines(input),
                _ => ToolOutcome.Error($"Unknown tool '{name}'. Only {string.Join(", ", ChatTools.All.Select(t => t.Name))} exist."),
            };
        }
        catch (ToolInputException ex)
        {
            return ToolOutcome.Error(ex.Message);
        }
        catch (StockSheetSetupException ex)
        {
            return ToolOutcome.Error(ex.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolOutcome.Error("The lookup failed inside the app: " + ex.Message);
        }
    }

    private async Task<ToolOutcome> LookupItemAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        var upc = GetString(input, "upc", maxLength: 40);
        if (!UpcNormalizer.LooksLikeUpc(upc))
            throw new ToolInputException("upc must be digits only (spaces and dashes are allowed). For names use find_items.");

        var r = await _lookup.LookupUpcAsync(upc, ct).ConfigureAwait(false);
        if (r.Item is null)
            return new(JsonSerializer.Serialize(new
            {
                found = false,
                upc = r.Normalized,
                message = "Not in eStream. To add it, use new_item_draft, show the owner the values, then make_new_item.",
            }, Json), false);

        var i = r.Item;
        var ctx = await _lookup.GetContextAsync(i, ct).ConfigureAwait(false);
        return new(JsonSerializer.Serialize(new
        {
            found = true,
            upc = i.Upc.ToString(CultureInfo.InvariantCulture),
            description = i.Description,
            price = i.Price,
            @for = i.For,
            case_cost = i.CaseCost,
            shelf_code = i.ShelfCode.Trim(),
            packs_per_case = i.PacksPerCase,
            units_per_pack = i.UnitsPerPack,
            unit_cost = i.UnitCost,
            sell_cost = i.SellCost,
            deposit_code = i.Deposit,
            deposit_amount = i.DepositAmount,
            levy_code = i.Levy,
            on_hand = i.OnHand,
            min = i.Min,
            max = i.Max,
            sold = i.Sold,
            gm_pct = i.GmPct,
            inactive = i.Inactive,
            note = r.Note,
            sold_last_4_weeks = i.WeekSales.Count > 0 ? i.FourWeekSales : (decimal?)null,
            last_received = i.LastReceived?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            mix_match_group = ctx.Group is { } g ? new { id = g.Id, name = g.Description, other_items = g.Others.Count, more = g.MoreOthers } : null,
            specials = ctx.Specials.Select(s => new
            {
                title = s.Title, price = s.Price, @for = s.For, on_now = s.IsOn(DateTime.Now),
                start = s.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), end = s.End.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            }),
            pending_price_batches = ctx.Batches.Select(b => new
            {
                batch = b.BatchId, new_price = b.NewPrice, new_for = b.NewFor, new_case_cost = b.NewCaseCost,
                apply_on = b.ApplyOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), applies_automatically = b.AppliesAutomatically(DateTime.Now),
            }),
            pricing_notes = PriceWarnings.ForCard(ctx, DateTime.Now),
        }, Json), false, r);
    }

    private async Task<ToolOutcome> FindItemsAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        var text = GetString(input, "text", maxLength: 100);
        if (text.Trim().Length == 0) throw new ToolInputException("text is empty.");
        var max = GetInt(input, "max");
        if (max is < 1 or > 8) throw new ToolInputException("max must be between 1 and 8.");

        var r = await _lookup.FindAsync(text, max, ct).ConfigureAwait(false);
        return new(JsonSerializer.Serialize(new
        {
            query = text,
            needs_choice = !r.IsConfident,
            matches = r.Matches.Select(m => new
            {
                upc = m.Item.Upc.ToString(CultureInfo.InvariantCulture),
                description = m.Item.Description,
                match_pct = m.MatchPercent,
                sold = m.Item.Sold,
            }),
            hint = r.Matches.Count == 0
                ? "Nothing matched. Ask the owner for another word or to scan the barcode."
                : r.IsConfident ? "Best match is clear." : "Not sure which item: show the owner a numbered list and let them pick.",
        }, Json), false);
    }

    private async Task<ToolOutcome> ListItemsAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        var text = GetString(input, "text", maxLength: 100);
        if (text.Trim().Length == 0) throw new ToolInputException("text is empty.");
        var r = await _lookup.ListAsync(text, GetBool(input, "include_inactive"), ct).ConfigureAwait(false);
        var shown = Math.Min(r.Items.Count, ListRowsForClaude);
        return new(JsonSerializer.Serialize(new
        {
            query = text,
            total_items = r.Items.Count,
            rows_here = shown,
            items = r.Items.Take(shown).Select(i => new
            {
                upc = i.Upc.ToString(CultureInfo.InvariantCulture),
                description = i.Description,
                sold = i.Sold,
                inactive = i.Inactive ? true : (bool?)null,
            }),
            next = r.Items.Count == 0
                ? "Nothing has that word in its name (any capitals or spacing were already tried). Ask the owner for another word."
                : (r.Items.Count > shown ? $"Only the first {shown} are here; tell the owner the total and ask for a narrower word. " : "") +
                  "This is the complete list (capitals, apostrophes and spacing are already ignored); don't search again with other spellings. " +
                  "Prices and stock aren't included: use lookup_item for the items the owner asks about.",
        }, Json), false);
    }

    private async Task<ToolOutcome> GetCodesAsync(CancellationToken ct)
    {
        _codes ??= await _lookup.Repository.GetCodesAsync(ct).ConfigureAwait(false);
        return new(JsonSerializer.Serialize(new
        {
            deposits = _codes.Deposits.Select(d => new { code = d.Code, description = d.Description, amount = d.Amount }),
            levies = _codes.Levies.Select(l => new { code = l.Code, description = l.Description, amount = l.Amount }),
        }, Json), false);
    }

    private ToolOutcome CalcPrice(IReadOnlyDictionary<string, JsonElement> input)
    {
        var cost = GetDecimal(input, "cost");
        if (cost is < 0 or > 100_000) throw new ToolInputException("cost must be between 0 and 100000.");
        var pct = GetDecimal(input, "pct");
        var modeText = GetString(input, "mode", maxLength: 10);
        var mode = modeText switch
        {
            "markup" => PricingMode.Markup,
            "margin" => PricingMode.Margin,
            _ => throw new ToolInputException("mode must be 'markup' or 'margin'."),
        };
        if (mode == PricingMode.Margin && pct is < 0 or >= 100) throw new ToolInputException("margin pct must be 0 to 99.99.");
        if (mode == PricingMode.Markup && pct is <= -100 or > 1000) throw new ToolInputException("markup pct must be above -100 and at most 1000.");
        bool applyEndings = GetBool(input, "apply_endings");

        var endings = applyEndings ? _settings.PriceEndings : null;
        var r = PricingCalculator.Calculate(cost, mode, pct, endings);
        return new(JsonSerializer.Serialize(new
        {
            cost,
            mode = modeText,
            pct,
            exact_price = Math.Round(r.RawPrice, 4),
            rounded_price = r.RoundedPrice,
            final_price = r.Price,
            gm_pct = r.GmPct,
            endings_applied = applyEndings && _settings.PriceEndings.Count > 0,
            store_endings = _settings.PriceEndings,
        }, Json), false);
    }

    private async Task<ToolOutcome> StageChangesAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (_pending is null) throw new ToolInputException("Pending changes aren't available.");
        var rows = Get(input, "rows");
        if (rows.ValueKind != JsonValueKind.Array) throw new ToolInputException("'rows' must be a list.");
        if (rows.GetArrayLength() is 0 or > PendingChanges.MaxRows) throw new ToolInputException($"Send 1 to {PendingChanges.MaxRows} rows.");

        var requests = new List<ChangeRequest>();
        foreach (var r in rows.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.Object) throw new ToolInputException("Each row must be an object.");
            var d = r.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            var upc = GetString(d, "upc", 40);
            if (!UpcNormalizer.LooksLikeUpc(upc)) throw new ToolInputException($"'{upc}' isn't a UPC.");
            requests.Add(new ChangeRequest
            {
                Upc = upc,
                Price = NullableDecimal(d, "price"),
                For = NullableDecimal(d, "for"),
                CaseCost = NullableDecimal(d, "case_cost"),
                Deposit = NullableInt(d, "deposit"),
                Levy = NullableInt(d, "levy"),
                OnHand = NullableDecimal(d, "on_hand"),
                Min = NullableDecimal(d, "min"),
                Max = NullableDecimal(d, "max"),
                Reason = d.TryGetValue("reason", out var reason) && reason.ValueKind == JsonValueKind.String ? Clip(reason.GetString() ?? "", 200) : "",
            });
        }

        return await StageAsync(requests, ct).ConfigureAwait(false);
    }

    private async Task<ToolOutcome> StageShelfCodesAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (_pending is null) throw new ToolInputException("Pending changes aren't available.");
        var rows = Get(input, "rows");
        if (rows.ValueKind != JsonValueKind.Array) throw new ToolInputException("'rows' must be a list.");
        if (rows.GetArrayLength() is 0 or > PendingChanges.MaxRows) throw new ToolInputException($"Send 1 to {PendingChanges.MaxRows} rows.");

        var requests = new List<ChangeRequest>();
        foreach (var r in rows.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.Object) throw new ToolInputException("Each row must be an object.");
            var d = r.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            var upc = GetString(d, "upc", 40);
            if (!UpcNormalizer.LooksLikeUpc(upc)) throw new ToolInputException($"'{upc}' isn't a UPC.");
            var code = d.TryGetValue("shelf_code", out var c) && c.ValueKind is JsonValueKind.String or JsonValueKind.Number
                ? (c.ValueKind == JsonValueKind.Number ? c.GetRawText() : c.GetString() ?? "").Trim() : "";
            if (code.Length == 0) throw new ToolInputException($"Row {upc}: 'shelf_code' is missing.");
            requests.Add(new ChangeRequest
            {
                Upc = upc,
                ShelfCode = code,
                VendorId = NullableInt(d, "vendor_id"),
                Reason = d.TryGetValue("reason", out var reason) && reason.ValueKind == JsonValueKind.String ? Clip(reason.GetString() ?? "", 200) : "",
            });
        }
        return await StageAsync(requests, ct).ConfigureAwait(false);
    }

    private async Task<ToolOutcome> ChangeItemNowAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (Direct is null || AskOwner is null || _pending is null) throw new ToolInputException("Changing an item right away isn't available. Use stage_changes.");
        if (Direct.IsRunning || _pending.IsRunning) throw new ToolInputException("A dry run or save is running. Wait for it to finish.");
        var d = input.ToDictionary(p => p.Key, p => p.Value);
        var upc = GetString(d, "upc", 40);
        if (!UpcNormalizer.LooksLikeUpc(upc)) throw new ToolInputException($"'{upc}' isn't a UPC.");
        string? shelf = d.TryGetValue("shelf_code", out var sc) && sc.ValueKind == JsonValueKind.String ? sc.GetString()?.Trim() : null;
        var req = new ChangeRequest
        {
            Upc = upc,
            Price = NullableDecimal(d, "price"),
            For = NullableDecimal(d, "for"),
            CaseCost = NullableDecimal(d, "case_cost"),
            Deposit = NullableInt(d, "deposit"),
            Levy = NullableInt(d, "levy"),
            OnHand = NullableDecimal(d, "on_hand"),
            Min = NullableDecimal(d, "min"),
            Max = NullableDecimal(d, "max"),
            ShelfCode = string.IsNullOrEmpty(shelf) ? null : shelf,
            VendorId = NullableInt(d, "vendor_id"),
            Reason = d.TryGetValue("reason", out var reason) && reason.ValueKind == JsonValueKind.String ? Clip(reason.GetString() ?? "", 200) : "",
        };

        object Result(string result, string message, string changes = "", string next = "") => new { result, upc, changes, message, next };
        Direct.Clear();
        try
        {
            var staged = (await Direct.StageAsync([req], ct).ConfigureAwait(false)).Single();
            if (!staged.Staged)
                return new(JsonSerializer.Serialize(Result("not changed", staged.Message, staged.ChangesText,
                    "Tell the owner in a few words. Nothing was changed. A large change can be staged with stage_changes for the owner to allow."), Json), false);

            var row = Direct.Rows[0];
            var question = $"May I use the mouse and keyboard to change this in eStream?\n\n{row.Description}\n{row.ChangesText.Replace("; ", "\n")}" +
                           "\n\nDon't touch the mouse or keyboard until it's done (about a minute).";
            if (!await AskOwner(question).ConfigureAwait(false))
                return new(JsonSerializer.Serialize(Result("cancelled", "The owner said No. Nothing was changed.", row.ChangesText,
                    "Say it wasn't changed, in one line."), Json), false);

            var dry = await Direct.DryRunAsync(ct).ConfigureAwait(false);
            if (!dry.Passed)
            {
                var why = Direct.Rows.FirstOrDefault()?.Message is { Length: > 0 } m ? m : dry.Summary;
                return new(JsonSerializer.Serialize(Result("failed at the check", why, row.ChangesText,
                    "Nothing was saved. Tell the owner why in plain words."), Json), false);
            }
            var save = await Direct.SaveAsync(dry.Hash, CancellationToken.None).ConfigureAwait(false);
            var left = Direct.Rows.FirstOrDefault(); // applied rows are removed; anything left didn't work
            return new(JsonSerializer.Serialize(Result(save.Applied == 1 ? "changed" : "problem",
                left?.Message is { Length: > 0 } lm ? lm : save.Summary, row.ChangesText,
                save.Applied == 1 ? "Tell the owner it's changed (Now -> New), in one line." : "Tell the owner what went wrong and to check the item in eStream."), Json), false);
        }
        finally
        {
            if (!Direct.IsRunning) Direct.Clear();
        }
    }

    private async Task<ToolOutcome> NewItemDraftAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (Drafter is null) throw new ToolInputException("New items aren't available.");
        var d = input.ToDictionary(p => p.Key, p => p.Value);
        var upc = GetString(d, "upc", 40);
        if (!UpcNormalizer.LooksLikeUpc(upc)) throw new ToolInputException($"'{upc}' isn't a UPC.");
        var found = await _lookup.LookupUpcAsync(upc, ct).ConfigureAwait(false);
        if (found.Item is { } there)
            return new(JsonSerializer.Serialize(new
            {
                already_in_estream = true,
                upc = there.Upc.ToString(CultureInfo.InvariantCulture),
                description = there.Description,
                next = "It's already in eStream: change it with change_item_now or stage_changes instead.",
            }, Json), false, found);
        var draft = await Drafter.DraftAsync(new NewItemHints
        {
            Upc = upc,
            Name = GetString(d, "name", 200),
            Size = NullableString(d, "size", 60) ?? "",
            CasePrice = NullableDecimal(d, "case_cost"),
            PacksPerCase = NullableInt(d, "packs_per_case"),
            UnitsPerPack = NullableInt(d, "units_per_pack"),
            Price = NullableDecimal(d, "price"),
            For = NullableInt(d, "for"),
            CategoryId = NullableInt(d, "category_id"),
            Deposit = NullableInt(d, "deposit"),
            Levy = NullableInt(d, "levy"),
            ShelfCode = NullableString(d, "shelf_code", 40),
            VendorId = NullableInt(d, "vendor_id"),
        }, ct).ConfigureAwait(false);
        var codes = _codes ??= await _lookup.Repository.GetCodesAsync(ct).ConfigureAwait(false);
        IReadOnlyList<CategoryInfo> categories = [];
        try { categories = await _lookup.Repository.GetCategoriesAsync(ct).ConfigureAwait(false); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        var check = NewItemValidator.Validate(found, draft.Request, codes, categories);
        var r = draft.Request;
        var spec = draft.Spec;
        return new(JsonSerializer.Serialize(new
        {
            already_in_estream = false,
            upc = UpcNormalizer.Normalize(upc).TrimStart('0'),
            description = spec.Description,
            pos_name = spec.PosName,
            size = spec.Size,
            category_id = spec.CategoryId,
            category = draft.Category?.Name.Trim(),
            price = r.Price,
            @for = r.For,
            case_cost = r.CaseCost,
            packs_per_case = spec.PacksPerCase,
            units_per_pack = spec.UnitsPerPack,
            deposit = r.Deposit,
            levy = r.Levy,
            shelf_code = r.ShelfCode,
            vendor_id = r.VendorId,
            where_guesses_came_from = draft.Notes,
            similar_items = draft.LookAlikes,
            passes_safety_rules = check.IsValid,
            problem = check.SkipReason,
            next = check.IsValid
                ? "Show the owner these values in short lines and ask if they're right. When they agree (with any changes), call make_new_item."
                : "Tell the owner what's missing or wrong in plain words and ask for it.",
        }, Json), false);
    }

    private async Task<ToolOutcome> MakeNewItemAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (Direct is null || AskOwner is null || _pending is null) throw new ToolInputException("Making new items from the chat isn't available.");
        if (Direct.IsRunning || _pending.IsRunning) throw new ToolInputException("A dry run or save is running. Wait for it to finish.");
        var d = input.ToDictionary(p => p.Key, p => p.Value);
        var upc = GetString(d, "upc", 40);
        if (!UpcNormalizer.LooksLikeUpc(upc)) throw new ToolInputException($"'{upc}' isn't a UPC.");
        var req = new ChangeRequest
        {
            Upc = upc,
            Price = GetDecimal(d, "price"),
            For = GetInt(d, "for"),
            CaseCost = GetDecimal(d, "case_cost"),
            Deposit = GetInt(d, "deposit"),
            Levy = GetInt(d, "levy"),
            Min = NullableDecimal(d, "min"),
            Max = NullableDecimal(d, "max"),
            ShelfCode = NullableString(d, "shelf_code", 40) is { Length: > 0 } sc ? sc.Trim() : null,
            VendorId = NullableInt(d, "vendor_id"),
            Reason = d.TryGetValue("reason", out var reason) && reason.ValueKind == JsonValueKind.String ? Clip(reason.GetString() ?? "", 200) : "",
            NewItem = new NewItemSpec
            {
                Description = GetString(d, "description", 200).Trim(),
                PosName = GetString(d, "pos_name", 100).Trim(),
                Size = GetString(d, "size", 100).Trim(),
                CategoryId = GetInt(d, "category_id"),
                PacksPerCase = GetInt(d, "packs_per_case"),
                UnitsPerPack = GetInt(d, "units_per_pack"),
            },
        };

        object Result(string result, string message, string values = "", string next = "") => new { result, upc, values, message, next };
        Direct.Clear();
        try
        {
            var staged = (await Direct.StageAsync([req], ct).ConfigureAwait(false)).Single();
            if (!staged.Staged)
                return new(JsonSerializer.Serialize(Result("not made", staged.Message, staged.ChangesText,
                    "Tell the owner why in a few words. Nothing was made."), Json), false);

            var row = Direct.Rows[0];
            var lines = string.Join("\n", row.Fields.Select(f => $"{f.Label}: {f.New}"));
            var warn = row.Warnings.Count > 0 ? "\n\n" + string.Join("\n", row.Warnings) : "";
            var question = $"May I use the mouse and keyboard to make this NEW item in eStream?\n\nBarcode: {row.Upc}\n{lines}{warn}" +
                           "\n\nStock stays 0: add it on a stock sheet after.\nDon't touch the mouse or keyboard until it's done (a few minutes).";
            if (!await AskOwner(question).ConfigureAwait(false))
                return new(JsonSerializer.Serialize(Result("cancelled", "The owner said No. Nothing was made.", row.ChangesText,
                    "Say it wasn't made, in one line."), Json), false);

            var dry = await Direct.DryRunAsync(ct).ConfigureAwait(false);
            if (!dry.Passed)
            {
                var why = Direct.Rows.FirstOrDefault()?.Message is { Length: > 0 } m ? m : dry.Summary;
                return new(JsonSerializer.Serialize(Result("failed at the check", why, row.ChangesText,
                    "Nothing was made. Tell the owner why in plain words."), Json), false);
            }
            var save = await Direct.SaveAsync(dry.Hash, CancellationToken.None).ConfigureAwait(false);
            var left = Direct.Rows.FirstOrDefault();
            return new(JsonSerializer.Serialize(Result(save.Applied == 1 ? "made" : "problem",
                left?.Message is { Length: > 0 } lm ? lm : save.Summary, row.ChangesText,
                save.Applied == 1
                    ? "Tell the owner it's made, in one line. Its stock is 0: received stock goes in on a stock sheet (scan it on the Building tab or count it)."
                    : "Tell the owner what went wrong and to check the barcode in eStream (Inventory Items List) before trying again."), Json), false);
        }
        finally
        {
            if (!Direct.IsRunning) Direct.Clear();
        }
    }

    private async Task<ToolOutcome> StageAsync(List<ChangeRequest> requests, CancellationToken ct)
    {
        var outcomes = await _pending!.StageAsync(requests, ct).ConfigureAwait(false);
        return new(JsonSerializer.Serialize(new
        {
            rows = outcomes.Select(o => new
            {
                upc = o.Upc,
                description = o.Description,
                result = o.Staged ? "staged" : "skipped",
                changes = o.ChangesText,
                message = o.Message,
                warnings = o.Warnings,
            }),
            next = "Tell the owner what is in the list (Now -> New), and any warnings in plain words. A dry run is needed before the owner can press SAVE.",
        }, Json), false);
    }

    private async Task<ToolOutcome> RunDryRunAsync(CancellationToken ct)
    {
        if (_pending is null) throw new ToolInputException("Pending changes aren't available.");
        var record = await _pending.DryRunAsync(ct).ConfigureAwait(false);
        return new(JsonSerializer.Serialize(new
        {
            passed = record.Passed,
            summary = record.Summary,
            rows = _pending.Rows.Select(r => new
            {
                upc = r.Upc.ToString(CultureInfo.InvariantCulture),
                description = r.Description,
                status = r.Status.ToString(),
                changes = r.ChangesText,
                message = r.Message,
            }),
            next = record.Passed
                ? "The owner can now check the list and press SAVE. You cannot save."
                : "Explain in plain words what failed and what the owner can do.",
        }, Json), false);
    }

    private async Task<ToolOutcome> StockCountPreviewAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (_counts is null) throw new ToolInputException("Stock counts aren't available.");
        var rows = Get(input, "rows");
        if (rows.ValueKind != JsonValueKind.Array) throw new ToolInputException("'rows' must be a list.");
        if (rows.GetArrayLength() is 0 or > Counts.StockCounts.MaxRows) throw new ToolInputException($"Send 1 to {Counts.StockCounts.MaxRows} rows.");
        var inputs = new List<Counts.CountInput>();
        foreach (var r in rows.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.Object) throw new ToolInputException("Each row must be an object.");
            var d = r.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            var upc = GetString(d, "upc", 40);
            if (!UpcNormalizer.LooksLikeUpc(upc)) throw new ToolInputException($"'{upc}' isn't a UPC.");
            var count = GetDecimal(d, "count");
            if (count < 0 || count > 100_000) throw new ToolInputException($"Count {count} for {upc} isn't valid.");
            inputs.Add(new(upc, count));
        }
        var add = GetBool(input, "add_to_list");
        var outcomes = add
            ? await _counts.AddAsync(inputs, addToExisting: false, ct).ConfigureAwait(false)
            : await _counts.PreviewAsync(inputs, ct).ConfigureAwait(false);
        return new(JsonSerializer.Serialize(new
        {
            rows = outcomes.Select(o => new
            {
                upc = o.Upc,
                description = o.Description,
                ok = o.Added,
                system_on_hand = o.Row?.SystemOnHand,
                counted = o.Row?.Count,
                over_short = o.Row?.OverShort,
                message = o.Message,
            }),
            added_to_list = add,
            list_size = _counts.Rows.Count,
            next = "Nothing changed in eStream. The owner can make a stock sheet from the count list; posting it is their button only.",
        }, Json), false);
    }

    private async Task<ToolOutcome> CreateStockSheetAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (_counts is null) throw new ToolInputException("Stock counts aren't available.");
        var comment = GetString(input, "comment", 200);
        var run = await _counts.CreateSheetAsync(null, Clip(comment, 60), ct).ConfigureAwait(false);
        return new(JsonSerializer.Serialize(new
        {
            ok = run.Ok,
            sheet = run.SheetId,
            message = run.Message,
            next = run.Ok
                ? "Tell the owner the sheet number. To post it (no undo) they use the Stock counts tab: post check, then type the sheet number. You cannot post."
                : "Explain what happened in plain words.",
        }, Json), false);
    }

    private async Task<ToolOutcome> ReceiptStockSheetAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (_receipt is null || _counts is null) throw new ToolInputException("Receipts or stock sheets aren't available.");
        if (!_receipt.IsOpen || _receipt.Lines.Count == 0) throw new ToolInputException("No receipt lines yet. Use show_receipt_lines first.");
        var arr = Get(input, "lines");
        if (arr.ValueKind != JsonValueKind.Array) throw new ToolInputException("'lines' must be a list of line numbers.");
        var numbers = arr.EnumerateArray()
            .Select(e => e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var i) ? i : throw new ToolInputException("Line numbers must be whole numbers."))
            .ToHashSet();
        var (run, rc) = await _receipt.MakeStockSheetAsync(_counts, numbers, ct).ConfigureAwait(false);
        return new(JsonSerializer.Serialize(new
        {
            ok = run.Ok,
            sheet = run.SheetId,
            message = run.Message,
            counts = rc.Rows.Select(r => new { upc = r.Upc.ToString(CultureInfo.InvariantCulture), description = r.Description, count = r.Count, how = r.Note }),
            left_out = rc.Problems,
            next = run.Ok
                ? "Tell the owner the sheet number and what it adds. The stock only changes when they POST it on the Stock counts tab (post check, then type the number; no undo). You cannot post."
                : "Explain what happened in plain words.",
        }, Json), false);
    }

    private async Task<ToolOutcome> QueueShelfLabelsAsync(CancellationToken ct)
    {
        if (_eStreamLabels is null) throw new ToolInputException("Queuing labels in eStream isn't available.");
        var run = await _eStreamLabels.QueueAsync(null, ct).ConfigureAwait(false);
        return new(JsonSerializer.Serialize(new
        {
            ok = run.Ok,
            queued = run.Queued,
            message = run.Message,
            next = "Tell the owner in plain words. They print the queued labels from Labels Print in eStream.",
        }, Json), false);
    }

    private async Task<ToolOutcome> ShowReceiptLinesAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (_receipt is null) throw new ToolInputException("Receipts aren't available.");
        var source = Clip(GetString(input, "source", 200).Trim(), 60);
        // Store and date name the receipt ("Superstore · Nov 25, 2026"). Optional: older calls leave them out.
        var store = input.ContainsKey("store") ? Clip(GetString(input, "store", 200).Trim(), 40) : "";
        var date = input.TryGetValue("date", out var dv) && dv.ValueKind == JsonValueKind.String
            ? Receipts.ReceiptNames.ParseDate(dv.GetString(), DateOnly.FromDateTime(DateTime.Today)) : null;
        var rows = Get(input, "lines");
        if (rows.ValueKind != JsonValueKind.Array) throw new ToolInputException("'lines' must be a list.");
        if (rows.GetArrayLength() is 0 or > Receipts.ReceiptSession.MaxLinesPerCall)
            throw new ToolInputException($"Send 1 to {Receipts.ReceiptSession.MaxLinesPerCall} lines.");
        var inputs = new List<Receipts.ReceiptLineInput>();
        var seen = new HashSet<int>();
        foreach (var r in rows.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.Object) throw new ToolInputException("Each line must be an object.");
            var d = r.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            var line = GetInt(d, "line");
            if (line is < 1 or > 999) throw new ToolInputException("line must be 1 to 999.");
            if (!seen.Add(line)) throw new ToolInputException($"Line {line} is in the list twice.");
            var upc = NullableString(d, "upc", 40);
            if (upc is not null && !UpcNormalizer.LooksLikeUpc(upc)) throw new ToolInputException($"upc '{upc}' on line {line} isn't a UPC.");
            decimal? Money(string key)
            {
                var v = NullableDecimal(d, key);
                if (v is < 0 or > 100_000) throw new ToolInputException($"{key} on line {line} isn't a sensible amount.");
                return v;
            }
            // Where the line is on the picture (for the highlight on the Pending tab). Optional: older calls leave it out.
            int Pos(string key) => d.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;
            int picture = Pos("picture"), top = Math.Clamp(Pos("top"), 0, 100), bottom = Math.Clamp(Pos("bottom"), 0, 100);
            if (picture < 0 || bottom <= top) picture = top = bottom = 0;
            var qty = NullableDecimal(d, "qty");
            if (qty is < 0 or > 100_000) throw new ToolInputException($"qty on line {line} isn't valid.");
            inputs.Add(new Receipts.ReceiptLineInput
            {
                Line = line,
                Text = Clip(GetString(d, "text", 300).Trim(), 120),
                Code = NullableString(d, "code", 40)?.Trim(),
                Qty = qty,
                CasePrice = Money("case_price"),
                UnitPrice = Money("unit_price"),
                LineTotal = Money("line_total"),
                Readable = GetBool(d, "readable"),
                Upc = upc,
                Note = NullableString(d, "note", 300) is { } n ? Clip(n, 160) : null,
                Picture = picture,
                Top = top,
                Bottom = bottom,
            });
        }

        _receipt.SetInfo(store, date);
        var lines = await _receipt.SetLinesAsync(source, inputs, ct).ConfigureAwait(false);
        return new(JsonSerializer.Serialize(new
        {
            lines = lines.Select(ReceiptLineJson),
            next = "The table is on the owner's screen. Reply \"N of M lines ready.\" then one short line per line that needs them, " +
                   "saying only what to do (e.g. \"Line 4: scan the POPCORN 220 g barcode.\"). No reasons. Items to pick as a numbered list. " +
                   "Don't stage anything until they say what to do.",
        }, Json), false);
    }

    public const int SavedLinesForClaude = 30;

    private ToolOutcome SavedReceiptLines(IReadOnlyDictionary<string, JsonElement> input)
    {
        if (Saved is null) throw new ToolInputException("Saved receipts aren't available.");
        var text = GetString(input, "text", 100).Trim();
        if (text.Length == 0)
        {
            var all = Saved.All.OrderByDescending(r => r.Saved).Take(SavedLinesForClaude).ToList();
            return new(JsonSerializer.Serialize(new
            {
                receipts = all.Select(r => new
                {
                    receipt = r.Title,
                    date = r.Saved.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    state = r.Finished is null ? $"on the Building tab, {r.NeedsOwner} line(s) need the owner" : "finished",
                    lines = r.Lines.Count,
                }),
                next = all.Count == 0 ? "No receipts are saved yet." : "Search with item words, a code or a UPC to see the lines.",
            }, Json), false);
        }
        var hits = Saved.Search(text, SavedLinesForClaude);
        return new(JsonSerializer.Serialize(new
        {
            lines = hits.Select(h => new
            {
                receipt = h.Receipt.Title,
                date = h.Receipt.Saved.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                state = h.Receipt.Finished is null ? "saved for later" : "finished",
                line = h.Line.Input.Line,
                text = h.Line.Input.Text,
                code = h.Line.Input.Code,
                qty = Receipts.ReceiptSession.QtyOf(h.Line.Input).Qty,
                case_price = h.Line.Input.CasePrice,
                unit_price = h.Line.Input.UnitPrice,
                line_total = h.Line.Input.LineTotal,
                readable = h.Line.Input.Readable,
                upc = h.Line.Upc?.ToString(CultureInfo.InvariantCulture),
                item = h.Line.Item,
            }),
            next = hits.Count == 0
                ? "Nothing on the saved receipts matches. Say so; the owner can attach the receipt if they have it."
                : "Answer from these lines. Prices are as printed on the receipt (before deposits and tax).",
        }, Json), false);
    }

    private ToolOutcome PriceReceiptLines(IReadOnlyDictionary<string, JsonElement> input)
    {
        if (_receipt is null) throw new ToolInputException("Receipts aren't available.");
        if (!_receipt.IsOpen) throw new ToolInputException("No receipt is open. Use show_receipt_lines first.");
        var arr = Get(input, "lines");
        if (arr.ValueKind != JsonValueKind.Array) throw new ToolInputException("'lines' must be a list of line numbers.");
        var numbers = arr.EnumerateArray()
            .Select(e => e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var i) ? i : throw new ToolInputException("Line numbers must be whole numbers."))
            .ToHashSet();
        var pct = GetDecimal(input, "pct");
        var mode = GetString(input, "mode", 10) switch
        {
            "markup" => PricingMode.Markup,
            "margin" => PricingMode.Margin,
            _ => throw new ToolInputException("mode must be 'markup' or 'margin'."),
        };
        if (mode == PricingMode.Margin && pct is < 0 or >= 100) throw new ToolInputException("margin pct must be 0 to 99.99.");
        if (mode == PricingMode.Markup && pct is <= -100 or > 1000) throw new ToolInputException("markup pct must be above -100 and at most 1000.");
        var rule = new Receipts.PriceRule(mode, pct, GetBool(input, "apply_endings"));
        var priced = _receipt.ApplyPriceRule(numbers, rule);
        var missing = numbers.Except(priced.Select(p => p.Number)).Order().ToList();
        return new(JsonSerializer.Serialize(new
        {
            rule = rule.Text,
            lines = priced.Select(ReceiptLineJson),
            not_priced = missing,
            not_priced_reason = missing.Count > 0 ? "Those lines have no matched item or no cost yet." : null,
            next = "Tell the owner each price as Now -> New. Stage with stage_changes (price, and case_cost from new_case_cost) only when they agree.",
        }, Json), false);
    }

    private static object ReportJson(Reports.Report r, string next) => new
    {
        report = r.Title,
        summary = r.Summary,
        notes = r.Notes,
        total_rows = r.Rows.Count,
        rows_here = Math.Min(r.Rows.Count, ReportRowsForClaude),
        columns = r.Columns.Select(c => c.Header),
        rows = r.Rows.Take(ReportRowsForClaude).Select(row => row.Select((v, i) => i < r.Columns.Count ? Reports.Report.Display(v, r.Columns[i].Kind) : "")),
        next,
    };

    private const string ReportsTabNext =
        "Give the owner the totals and the few rows that matter most, in plain words. The full list is on the Reports tab " +
        "(export to CSV or print); mention that instead of reading out a long list.";

    private async Task<ToolOutcome> StoreReportAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (_reports is null) throw new ToolInputException("Reports aren't available.");
        var kind = GetString(input, "report", 30);
        Reports.Report r;
        string next = ReportsTabNext;
        switch (kind)
        {
            case "suggested_order":
            {
                var text = GetString(input, "vendor", 60).Trim();
                if (text.Length == 0) throw new ToolInputException("vendor is needed for suggested_order (a vendor number or part of its name). Use report=vendors to list them.");
                var (vendor, matches) = await _reports.FindVendorAsync(text, ct).ConfigureAwait(false);
                if (vendor is null)
                    return new(JsonSerializer.Serialize(new
                    {
                        found = false,
                        vendor = text,
                        candidates = matches.Take(10).Select(v => new { number = v.Id, name = v.Name, inactive = v.Inactive }),
                        next = matches.Count == 0 ? "No vendor matches. Ask the owner, or list them with report=vendors."
                            : "Several vendors match. Show the owner a short numbered list and ask which one.",
                    }, Json), false);
                var method = GetString(input, "method", 20) switch
                {
                    "reorder_quantity" => Reports.OrderMethod.ReorderQuantity,
                    "sales_history" => Reports.OrderMethod.SalesHistory,
                    "top_up_to_max" or "" => Reports.OrderMethod.TopUpToMax,
                    _ => throw new ToolInputException("method must be reorder_quantity, top_up_to_max or sales_history."),
                };
                int history = GetInt(input, "history_days") is int h and > 0 ? Math.Min(h, 366) : 28;
                int needed = GetInt(input, "days_needed") is int d and > 0 ? Math.Min(d, 120) : 7;
                var o = await _reports.OrderAsync(vendor, new Reports.OrderSettings(method, history, needed), ct).ConfigureAwait(false);
                r = o.Report;
                next = "Tell the owner how many items and the estimated cost, and the few biggest lines. It's only a suggestion: nothing is ordered. " +
                       "On the Reports tab they can save a UPC,Count file to import on eStream's Purchase Order screen, or print the list.";
                break;
            }
            case "vendors": r = await _reports.VendorListAsync(ct).ConfigureAwait(false); break;
            case "margins": r = (await _reports.MarginsAsync(false, ct).ConfigureAwait(false)).Report; break;
            case "margins_with_targets": r = (await _reports.MarginsAsync(true, ct).ConfigureAwait(false)).Report; break;
            case "stock_value": r = await _reports.StockValueAsync(ct).ConfigureAwait(false); break;
            case "mix_match_groups": r = await _reports.MixMatchListAsync(ct).ConfigureAwait(false); break;
            case "specials": r = await _reports.SpecialsListAsync(ct).ConfigureAwait(false); break;
            case "price_batches": r = await _reports.BatchListAsync(ct).ConfigureAwait(false); break;
            case "estream_label_flags": r = await _reports.EStreamLabelFlagsAsync(ct).ConfigureAwait(false); break;
            case "shelf_labels":
                r = _labels?.ToReport() ?? Labels.LabelQueue.Empty;
                _reports.ShowReport(r);
                next = "Tell the owner how many labels are waiting. They can print the list on the Reports tab and press Clear list once the labels are out.";
                break;
            default:
                throw new ToolInputException("Unknown report.");
        }
        if (kind.StartsWith("margins", StringComparison.Ordinal))
            next += " If the owner wants to fix prices, look up the item and stage the change as usual; never stage from this list without asking.";
        return new(JsonSerializer.Serialize(ReportJson(r, next), Json), false);
    }

    private async Task<ToolOutcome> ItemSalesAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (_reports is null) throw new ToolInputException("Reports aren't available.");
        var upc = GetString(input, "upc", 40);
        if (!UpcNormalizer.LooksLikeUpc(upc)) throw new ToolInputException("upc must be digits only.");
        int days = GetInt(input, "days");
        if (days is < 1 or > 366) throw new ToolInputException("days must be between 1 and 366.");
        var found = await _lookup.LookupUpcAsync(upc, ct).ConfigureAwait(false);
        if (found.Item is null) return ToolOutcome.Error("Not in eStream.");
        var (report, list) = await _reports.SalesHistoryAsync(found.Item, days, ct).ConfigureAwait(false);
        decimal qty = list.Sum(d => d.Quantity);
        return new(JsonSerializer.Serialize(new
        {
            upc = found.Item.Upc.ToString(CultureInfo.InvariantCulture),
            description = found.Item.Description,
            days,
            units_sold = qty,
            sales_dollars = list.Sum(d => d.Amount),
            units_per_day = Math.Round(qty / days, 2),
            on_hand = found.Item.OnHand,
            days_of_stock = qty > 0 && found.Item.OnHand > 0 ? Math.Floor(found.Item.OnHand / (qty / days)) : (decimal?)null,
            busiest_days = list.OrderByDescending(d => d.Quantity).Take(3).Select(d => new { day = d.Day.ToString("yyyy-MM-dd ddd", CultureInfo.InvariantCulture), units = d.Quantity }),
            summary = report.Summary,
            next = "Answer in a sentence or two. The day-by-day list is on the Reports tab.",
        }, Json), false, found);
    }

    private async Task<ToolOutcome> StockReportAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (_reports is null) throw new ToolInputException("Reports aren't available.");
        var filter = GetString(input, "filter", 20) switch
        {
            "negative" => StockFilter.Negative,
            "zero" => StockFilter.Zero,
            "below_min" => StockFilter.BelowMin,
            "above_max" => StockFilter.AboveMax,
            _ => throw new ToolInputException("filter must be negative, zero, below_min or above_max."),
        };
        var r = await _reports.StockAsync(filter, GetBool(input, "include_inactive"), ct).ConfigureAwait(false);
        return new(JsonSerializer.Serialize(new
        {
            report = r.Report.Title,
            summary = r.Report.Summary,
            total_items = r.Rows.Count,
            more_than_shown_in_app = r.Truncated,
            total_on_hand = filter is StockFilter.Negative or StockFilter.Zero ? r.TotalUnits : (decimal?)null,
            units_needed_to_reach_min = filter == StockFilter.BelowMin ? r.TotalUnits : (decimal?)null,
            units_over_max = filter == StockFilter.AboveMax ? r.TotalUnits : (decimal?)null,
            value_at_cost = filter == StockFilter.Negative ? r.TotalValue : (decimal?)null,
            rows_here = Math.Min(r.Rows.Count, ReportRowsForClaude),
            items = r.Rows.Take(ReportRowsForClaude).Select(i => new
            {
                upc = i.Upc.ToString(CultureInfo.InvariantCulture),
                description = i.Description,
                on_hand = i.OnHand,
                min = i.Min,
                max = i.Max,
                sold = i.Sold,
                inactive = i.Inactive ? true : (bool?)null,
            }),
            next = r.Rows.Count == 0
                ? "Nothing matched. Tell the owner."
                : "Give the owner the totals and the worst few items. The full list is on the Reports tab, where they can export it " +
                  "to CSV or print it; mention that instead of reading out a long list. Don't stage changes from this unless the owner asks.",
        }, Json), false);
    }

    private async Task<ToolOutcome> StockSheetsAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (_reports is null) throw new ToolInputException("Reports aren't available.");
        var sheet = GetInt(input, "sheet");
        if (sheet == 0)
        {
            var list = await _reports.SheetListAsync(GetBool(input, "include_closed"), ct).ConfigureAwait(false);
            return new(JsonSerializer.Serialize(new
            {
                summary = list.Report.Summary,
                sheets = list.Sheets.Take(ReportRowsForClaude).Select(s => new
                {
                    sheet = s.Info.Id,
                    cut_off = s.Info.CloseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    comment = s.Info.Comment,
                    supervisor = s.Info.Supervisor,
                    status = s.Info.Closed ? "closed" : "open",
                    items = s.Info.Lines,
                    note = s.Note.Length > 0 ? s.Note : null,
                }),
                next = "The list is also on the Reports tab. To see a sheet's items and checks, call stock_sheets with its number.",
            }, Json), false);
        }

        if (sheet < 0) throw new ToolInputException("sheet must be a sheet number, or 0 to list the sheets.");
        var r = await _reports.SheetAsync(sheet, ct).ConfigureAwait(false);
        if (r is null)
            return new(JsonSerializer.Serialize(new
            {
                found = false,
                sheet,
                message = "There's no stock sheet with that number in eStream.",
            }, Json), false);

        return new(JsonSerializer.Serialize(new
        {
            found = true,
            sheet = r.Sheet.Info.Id,
            comment = r.Sheet.Info.Comment,
            cut_off = r.Sheet.Info.CloseDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            status = r.Sheet.Info.Closed ? "closed" : "open",
            note = r.Sheet.Note.Length > 0 ? r.Sheet.Note : null,
            items = r.Lines.Count,
            over = r.Over,
            @short = r.Short,
            unchanged = r.Unchanged,
            net_units = r.NetUnits,
            net_value_at_cost = r.NetValue,
            checks = r.Checks,
            biggest_differences = r.Lines
                .Where(l => l.OverShort != 0)
                .OrderByDescending(l => Math.Abs(l.OverShort * l.UnitCost)).ThenByDescending(l => Math.Abs(l.OverShort))
                .Take(ReportRowsForClaude)
                .Select(l => new
                {
                    upc = l.Upc.ToString(CultureInfo.InvariantCulture),
                    description = l.Description,
                    system = l.System,
                    counted = l.Counted,
                    over_short = l.OverShort,
                }),
            next = "Tell the owner the totals and the checks in plain words. The full sheet is on the Reports tab. " +
                   "You can't post a sheet: posting (no undo) is only on the Stock counts tab, for sheets this app made.",
        }, Json), false);
    }

    private static object ReceiptLineJson(Receipts.ReceiptLine l) => new
    {
        line = l.Number,
        text = l.Input.Text,
        status = l.Status.ToString(),
        upc = l.Item?.Upc.ToString(CultureInfo.InvariantCulture),
        description = l.Item?.Description,
        matched_by = l.MatchedBy.Length > 0 ? l.MatchedBy : null,
        candidates = l.Candidates.Count > 0 && l.Status == Receipts.ReceiptLineStatus.NeedsChoice
            ? l.Candidates.Select(c => new
            {
                upc = c.Upc.ToString(CultureInfo.InvariantCulture), description = c.Description, match_pct = c.MatchPct,
                facts = c.Facts.Length > 0 ? c.Facts : null, closest_to_receipt_price = c.ClosestPrice ? true : (bool?)null,
            })
            : null,
        current_price = l.Item?.Price,
        @for = l.Item?.For,
        current_case_cost = l.Item?.CaseCost,
        current_unit_cost = l.Item?.UnitCost,
        new_unit_cost = l.UnitCost,
        new_case_cost = l.NewCaseCost,
        cost_math = l.CostMath.Length > 0 ? l.CostMath : null,
        cost_change_pct = l.CostChangePct,
        gm_pct_at_current_price = l.GmAtCurrentPrice,
        proposed_price = l.ProposedPrice,
        proposed_gm_pct = l.ProposedGm,
        received_units = l.ReceivedUnits,
        received_math = l.ReceivedMath.Length > 0 ? l.ReceivedMath : null,
        warnings = l.Warnings.Count > 0 ? l.Warnings : null,
    };

    private static string? NullableString(IReadOnlyDictionary<string, JsonElement> d, string key, int maxLength) =>
        d.TryGetValue(key, out var v) && v.ValueKind != JsonValueKind.Null ? GetString(d, key, maxLength) : null;

    private static decimal? NullableDecimal(IReadOnlyDictionary<string, JsonElement> d, string key) =>
        d.TryGetValue(key, out var v) && v.ValueKind != JsonValueKind.Null ? GetDecimal(d, key) : null;

    private static int? NullableInt(IReadOnlyDictionary<string, JsonElement> d, string key) =>
        d.TryGetValue(key, out var v) && v.ValueKind != JsonValueKind.Null ? GetInt(d, key) : null;

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max];

    // --- input helpers -------------------------------------------------------

    private static JsonElement Get(IReadOnlyDictionary<string, JsonElement> input, string key) =>
        input.TryGetValue(key, out var v) ? v : throw new ToolInputException($"Missing '{key}'.");

    private static string GetString(IReadOnlyDictionary<string, JsonElement> input, string key, int maxLength)
    {
        var v = Get(input, key);
        if (v.ValueKind != JsonValueKind.String) throw new ToolInputException($"'{key}' must be text.");
        var s = v.GetString() ?? "";
        if (s.Length > maxLength) throw new ToolInputException($"'{key}' is too long.");
        return s;
    }

    private static int GetInt(IReadOnlyDictionary<string, JsonElement> input, string key)
    {
        var v = Get(input, key);
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : throw new ToolInputException($"'{key}' must be a whole number.");
    }

    private static decimal GetDecimal(IReadOnlyDictionary<string, JsonElement> input, string key)
    {
        var v = Get(input, key);
        return v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : throw new ToolInputException($"'{key}' must be a number.");
    }

    private static bool GetBool(IReadOnlyDictionary<string, JsonElement> input, string key)
    {
        var v = Get(input, key);
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ToolInputException($"'{key}' must be true or false."),
        };
    }

    private sealed class ToolInputException(string message) : Exception(message);
}
