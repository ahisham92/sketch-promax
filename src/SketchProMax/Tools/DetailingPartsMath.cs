namespace SketchProMax.Tools;

/// <summary>
/// Copying a view's detailing in parts (bug 186, 30 Dec 2026: three copies of a slab reinforcement view with its
/// detailing held Revit 60-80 s each while the owner was moving in the model). A big set is copied a few seconds at a
/// time; what references what in the view (a dimension on detail lines, a tag on a detail item) stays in one part, so no
/// copy loses its references. Pure (the tests compile it).
/// </summary>
internal static class DetailingPartsMath
{
    /// <summary>Sets up to this many elements are still copied in one go.</summary>
    public const int OneGoMost = 120;

    /// <summary>One call copies parts for about this long, then leaves the rest for the next call.</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(4);

    /// <summary>A part is sized to take about this long.</summary>
    public static readonly TimeSpan PartTarget = TimeSpan.FromSeconds(1.5);

    /// <summary>The first part's size, before the speed is known.</summary>
    public const int FirstPart = 40;

    public const int MinPart = 5, MaxPart = 400;

    /// <summary>A pending copy is forgotten after this long.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromHours(2);

    public static bool Needed(int count) => count > OneGoMost;

    /// <summary>The next part's size from the last part's speed, so it takes about <see cref="PartTarget"/>.</summary>
    public static int NextPart(int lastCount, TimeSpan lastTook)
    {
        if (lastCount <= 0) return FirstPart;
        var perItem = Math.Max(0.5, lastTook.TotalMilliseconds / lastCount);
        return Math.Max(MinPart, Math.Min(MaxPart, (int)(PartTarget.TotalMilliseconds / perItem)));
    }

    /// <summary>
    /// Groups items that must be copied together: <paramref name="links"/> pairs item indexes (a dimension and a line it
    /// measures). Groups come out in the order of their first item; the order inside a group is kept.
    /// </summary>
    public static List<List<int>> Groups(int count, IEnumerable<(int A, int B)> links)
    {
        var parent = Enumerable.Range(0, count).ToArray();
        int Root(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        foreach (var (a, b) in links)
        {
            if (a < 0 || b < 0 || a >= count || b >= count) continue;
            int ra = Root(a), rb = Root(b);
            if (ra != rb) parent[Math.Max(ra, rb)] = Math.Min(ra, rb);
        }
        var byRoot = new Dictionary<int, List<int>>();
        var order = new List<int>();
        for (var i = 0; i < count; i++)
        {
            var r = Root(i);
            if (!byRoot.TryGetValue(r, out var g)) { byRoot[r] = g = []; order.Add(r); }
            g.Add(i);
        }
        return order.Select(r => byRoot[r]).ToList();
    }

    /// <summary>Takes whole groups from the front of <paramref name="groups"/> up to <paramref name="size"/> items (at least one group).</summary>
    public static List<int> TakePart(Queue<List<int>> groups, int size)
    {
        var part = new List<int>();
        while (groups.Count > 0 && (part.Count == 0 || part.Count + groups.Peek().Count <= size))
            part.AddRange(groups.Dequeue());
        return part;
    }

    /// <summary>
    /// Elements that need the same motion share this key (angle to 0.00001 rad, shift to 0.3 mm), so they are moved in one
    /// go (ViewRelocation.Follow, bug 186). Lengths in Revit's internal feet.
    /// </summary>
    public static (long, long, long) MotionKey(double angle, double tx, double ty) =>
        ((long)Math.Round(angle * 1e5), (long)Math.Round(tx * 1000), (long)Math.Round(ty * 1000));

    /// <summary>The line telling the caller to call again for the rest.</summary>
    public static string Next(int left, long sourceId, long targetId) =>
        $"{left} element(s) left to copy: call copy_view_detailing with source_view_id {sourceId} and target_view_id {targetId} " +
        "and no element_ids. It carries on where it stopped (nothing is copied twice). Revit is free between the calls.";
}
