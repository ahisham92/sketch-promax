namespace SketchProMax.Tools;

/// <summary>
/// A berth's sheets, their views and each view's annotations by type, from berth_gaps' kept list (bug 193, 30 Dec 2026:
/// jobs wrote their own code to count tags and dimensions per view on a berth's sheets, and those reads ran out of the
/// 90 s limit again and again in a big model, keeping nothing; the kept list reads only what changed). Pure.
/// </summary>
internal static class BerthInventoryMath
{
    public sealed record Placed(int Berth, string SheetNumber, string SheetName, long ViewId, string ViewName, string ViewType);

    public sealed record ViewLine(long Id, string Name, string Type, int Annotations, Dictionary<string, int> ByType);
    public sealed record SheetLine(int Berth, string Sheet, string Name, List<ViewLine> Views);

    public static List<SheetLine> Sheets(IEnumerable<Placed> views, IEnumerable<(long Owner, string What)> notes, IReadOnlyCollection<int> berths)
    {
        var byView = notes.GroupBy(n => n.Owner).ToDictionary(g => g.Key, g => g.GroupBy(n => n.What).OrderByDescending(x => x.Count()).ThenBy(x => x.Key, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.Count(), StringComparer.Ordinal));
        return views.Where(v => berths.Contains(v.Berth))
            .GroupBy(v => (v.Berth, v.SheetNumber, v.SheetName))
            .OrderBy(g => g.Key.Berth).ThenBy(g => g.Key.SheetNumber, StringComparer.Ordinal)
            .Select(g => new SheetLine(g.Key.Berth, g.Key.SheetNumber, g.Key.SheetName, g.GroupBy(v => v.ViewId).Select(x => x.First())
                .Select(v =>
                {
                    var counts = byView.TryGetValue(v.ViewId, out var c) ? c : new Dictionary<string, int>(StringComparer.Ordinal);
                    return new ViewLine(v.ViewId, v.ViewName, v.ViewType, counts.Values.Sum(), counts);
                }).ToList()))
            .ToList();
    }
}
