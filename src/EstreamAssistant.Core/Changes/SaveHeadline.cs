namespace EstreamAssistant.Core.Changes;

public enum ResultLevel { Good, Warn, Bad }

/// <summary>
/// The plain answer after SAVE: SAVED, NOT SAVED or NOT ALL SAVED, first, in capitals. Hand-off 6: the owner read a
/// failed check ("SAVE stopped at the check") as saved.
/// </summary>
public sealed record SaveHeadline(string Title, string Text, ResultLevel Level)
{
    private const int MaxRows = 6;

    /// <summary>SAVE stopped at the check before saving: nothing in eStream changed.</summary>
    public static SaveHeadline CheckFailed(IReadOnlyList<ChangeRow> rows) => new("NOT SAVED",
        "NOT SAVED. Nothing in eStream was changed.\n\nThe check before saving found a problem:\n" + Problems(rows) +
        "\n\nFix or remove the marked rows, then press SAVE again.", ResultLevel.Bad);

    /// <summary>After the save ran.</summary>
    public static SaveHeadline After(SaveRecord r, IReadOnlyList<ChangeRow> rows)
    {
        int notDone = r.Failed + r.Skipped + r.Unverified;
        if (notDone == 0)
            return new("SAVED", $"SAVED: {r.Applied} change{(r.Applied == 1 ? "" : "s")} in eStream." + NewItems(rows), ResultLevel.Good);
        if (r.Applied == 0 && r.Unverified == 0)
            return new("NOT SAVED", "NOT SAVED. Nothing in eStream was changed.\n\n" + Problems(rows), ResultLevel.Bad);
        var unpriced = rows.Any(x => x.Status == RowStatus.Unverified && x.Message.Contains("NOT priced", StringComparison.OrdinalIgnoreCase));
        return new("NOT ALL SAVED",
            $"NOT ALL SAVED: {r.Applied} saved, {notDone} not saved or not right.\n\n" + Problems(rows) +
            (unpriced ? "\n\nA new item was made but NOT priced: fix it in eStream before selling it." : "") +
            (r.Unverified > 0 ? "\n\nCheck the Unverified rows in eStream." : ""), ResultLevel.Warn);
    }

    /// <summary>The new items this save made (applied rows stay in the list until the next change).</summary>
    private static string NewItems(IReadOnlyList<ChangeRow> rows)
    {
        var made = rows.Where(x => x.IsNew && x.Status == RowStatus.Applied).ToList();
        if (made.Count == 0) return "";
        return $"\n\nNew item{(made.Count == 1 ? "" : "s")} made in eStream:\n"
               + string.Join("\n", made.Take(MaxRows).Select(x => $"• {x.Description.Trim()} ({x.Request.Upc})"))
               + (made.Count > MaxRows ? $"\n• and {made.Count - MaxRows} more" : "");
    }

    private static string Problems(IReadOnlyList<ChangeRow> rows)
    {
        var bad = rows.Where(x => x.Status is RowStatus.Skipped or RowStatus.Failed or RowStatus.Unverified or RowStatus.Unknown).ToList();
        if (bad.Count == 0) return "(no row says why: see the Pending changes list)";
        // Hand-off 10 issues: 19 rows all said "PROBLEM: the Stock Sheet screen is open in eStream..." - say it once.
        if (SharedProblem(rows) is { } shared)
        {
            var names = bad.Where(x => x.Message.Trim() == shared).Select(x => x.Description.Trim()).ToList();
            var others = bad.Where(x => x.Message.Trim() != shared).ToList();
            return $"• {shared.Replace("PROBLEM: ", "", StringComparison.Ordinal)}\n  ({names.Count} rows: {string.Join(", ", names.Take(4))}{(names.Count > 4 ? ", …" : "")})"
                   + string.Concat(others.Take(MaxRows).Select(x => $"\n• {x.Description.Trim()}: {Word(x.Status)}: {x.Message.Trim()}"))
                   + (others.Count > MaxRows ? $"\n• and {others.Count - MaxRows} more" : "");
        }
        return string.Join("\n", bad.Take(MaxRows).Select(x => $"• {x.Description.Trim()}: {Word(x.Status)}: {x.Message.Trim()}"))
               + (bad.Count > MaxRows ? $"\n• and {bad.Count - MaxRows} more" : "");
    }

    /// <summary>
    /// One engine "PROBLEM: ..." that stopped at least 3 rows (eStream in the wrong state, not the rows), else null.
    /// </summary>
    public static string? SharedProblem(IReadOnlyList<ChangeRow> rows)
    {
        var top = rows.Where(x => x.Status is RowStatus.Failed && x.Message.TrimStart().StartsWith("PROBLEM:", StringComparison.Ordinal))
            .GroupBy(x => x.Message.Trim()).OrderByDescending(g => g.Count()).FirstOrDefault();
        return top is { } g && g.Count() >= 3 ? g.Key : null;
    }

    private static string Word(RowStatus s) => s switch
    {
        RowStatus.Unverified => "saved, but not right",
        RowStatus.Skipped => "not saved",
        _ => "NOT saved",
    };
}
