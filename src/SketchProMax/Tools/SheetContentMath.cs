using System.Text.RegularExpressions;

namespace SketchProMax.Tools;

/// <summary>The Revit-free part of <see cref="SheetContent"/>: names with the berth taken out, and gaps as the format check's lines (bug 183).</summary>
internal static class SheetContentMath
{
    /// <summary>A view or schedule name with its berth taken out, so the same view of two berths has one name.</summary>
    public static string General(string name) =>
        Regex.Replace(Regex.Replace((name ?? "").Trim(), @"\bBERTH\s*\d+", "BERTH n", RegexOptions.IgnoreCase), @"\s+", " ").ToUpperInvariant();

    /// <summary>The format check's group a sheet gap belongs to, so it lands on the plan's stage for it.</summary>
    public static string CheckOf(string what) =>
        what.StartsWith("view:", StringComparison.Ordinal) ? "Views"
        : what.StartsWith("tag:", StringComparison.Ordinal) ? "Tags"
        : what.StartsWith("dimension:", StringComparison.Ordinal) || what.StartsWith("spot level:", StringComparison.Ordinal) ? "Dimensions"
        : what.StartsWith("schedule:", StringComparison.Ordinal) ? "Schedules"
        : "Notes";

    /// <summary>
    /// The gaps of the model (by berth) and of the sheets (by sheet series) as the format check's lines: the model's
    /// under "Model", the sheets' under the check of what is missing, on the berth's sheet of that series.
    /// </summary>
    public static List<SubmissionFormat.Issue> Issues(IEnumerable<BerthCompleteness.Gap> model, IEnumerable<BerthCompleteness.Gap> sheets,
        IReadOnlyDictionary<(int Berth, int Series), string> numbers)
    {
        var issues = new List<SubmissionFormat.Issue>();
        foreach (var g in model)
            issues.Add(new($"Berth {g.Berth}", "Model", $"{g.Kind}: {g.Problem} (here {g.Have}, expected about {g.Expected}; {g.Others}).",
                g.Kind.EndsWith(")", StringComparison.Ordinal)
                    ? "Place them as on the other berths (take the spacing and offset from a finished berth), or say why this berth differs."
                    : "Model them as on the other berths (copy from a finished berth and adapt), or say why this berth truly has none."));
        foreach (var g in sheets)
        {
            var bar = g.Kind.IndexOf('|');
            if (bar < 0 || !int.TryParse(g.Kind.Substring(0, bar), out var series)) continue;
            var what = g.Kind.Substring(bar + 1);
            // A sheet the berth doesn't have at all is the format check's line already.
            if (!numbers.TryGetValue((g.Berth, series), out var n)) continue;
            var sheet = SubmissionFormat.Bare(n);
            issues.Add(new(sheet, CheckOf(what), $"Series {series}: {what} — {g.Problem} (here {g.Have}, expected about {g.Expected}; {g.Others}).",
                "Add it as on the same sheet of a finished berth (copy_view_detailing, tag_elements_in_view, dimension_elements), or say why it doesn't apply."));
        }
        return issues;
    }
}
