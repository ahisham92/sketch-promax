namespace SketchProMax.Revit;

/// <summary>
/// Views a job step opened are closed when the step ends, and a change says what it changed (bug 192, 30 Dec 2026: in a
/// port model most of the time jobs held Revit applying changes went into Revit redrawing open views and sheets,
/// 7-17 s for one sheet after one small change, and every view tab a step leaves open is redrawn after every later
/// change). Pure (the tests compile it).
/// </summary>
internal static class JobViewsMath
{
    /// <summary>Open tabs at which, with jobs working, the user is told once an hour that they slow every change.</summary>
    public const int ManyTabs = 12;
    public static readonly TimeSpan HintEvery = TimeSpan.FromHours(1);

    /// <summary>The views to close after a step: opened during it, not open before, and not the view the user is on.</summary>
    public static List<long> ToClose(IEnumerable<long> before, IEnumerable<long> after, long activeAfter)
    {
        var had = new HashSet<long>(before);
        return after.Where(v => !had.Contains(v) && v != activeAfter).Distinct().ToList();
    }

    /// <summary>The view to go back to: the step moved the active view away from one that is still open.</summary>
    public static long? GoBack(long activeBefore, long activeAfter, IEnumerable<long> openAfter) =>
        activeBefore != activeAfter && activeBefore > 0 && openAfter.Contains(activeBefore) ? activeBefore : null;

    /// <summary>What a change did, by category, so no read is needed to find it: "Changed 12 (Dimensions 8, Tags 4); deleted 1. Ids: ...".</summary>
    public static string Summary(IReadOnlyCollection<(long Id, string Category)> changed, int deleted, int idsShown = 30)
    {
        if (changed.Count == 0 && deleted == 0) return "";
        var byCat = changed.GroupBy(c => c.Category.Length > 0 ? c.Category : "other").OrderByDescending(g => g.Count())
            .Select(g => $"{g.Key} {g.Count()}").Take(8);
        var text = $"Sketch ProMax: this step changed {changed.Count} element{(changed.Count == 1 ? "" : "s")}";
        if (changed.Count > 0) text += $" ({string.Join(", ", byCat)})";
        if (deleted > 0) text += $" and deleted {deleted}";
        text += ".";
        if (changed.Count > 0)
            text += " Ids: " + string.Join(", ", changed.Select(c => c.Id).Take(idsShown)) + (changed.Count > idsShown ? $" and {changed.Count - idsShown} more" : "") +
                    ". Check them with element_readback, not a new read of the whole view.";
        return text;
    }

    public static bool Hint(int openTabs, bool jobsWorking, DateTime? lastHint, DateTime now) =>
        jobsWorking && openTabs >= ManyTabs && (lastHint is null || now - lastHint >= HintEvery);
}
