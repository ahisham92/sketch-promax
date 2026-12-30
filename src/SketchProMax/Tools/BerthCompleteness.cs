namespace SketchProMax.Tools;

/// <summary>
/// Does each berth of a submission have the kinds of elements the other berths of the model have (bug 183)? On 30 Dec
/// 2026 two berths of a port model had no blinding floors at all, while each of the other eight had 33 or more, and no
/// check noticed; the owner did. Each berth's elements are counted by category and type (the berth from the elements'
/// berth parameter) and compared with the other berths of the same model, per metre of berth length: a type that most
/// other berths have and this berth lacks, or has far too few of, is listed. No Revit here (the unit tests compile this).
/// </summary>
internal static class BerthCompleteness
{
    /// <summary>The element parameter that names an element's berth.</summary>
    public const string Parameter = "Berth Number";

    /// <summary>
    /// One berth's counts by "Category: Family: Type", its length along the quay in metres (0: unknown), and for types
    /// placed along it (tie-downs, crane rail items, bollards, fenders) their usual spacing and offset across the quay, in mm.
    /// </summary>
    public sealed record Berth(int Number, Dictionary<string, int> Counts, double LengthM, Dictionary<string, (double SpacingMm, double OffsetMm)>? Layout = null);

    /// <summary>What a berth lacks or has wrong against the other berths: <paramref name="Have"/> and <paramref name="Expected"/> are counts, or mm for spacing and offsets.</summary>
    public sealed record Gap(int Berth, string Kind, int Have, int Expected, string Others, string Problem = "");

    /// <summary>A spacing or offset this far from the other berths' (and at least 20 % off) is listed, in mm.</summary>
    public const double SpacingSlackMm = 500, OffsetSlackMm = 300;

    /// <summary>Below this share of what its length calls for, a type counts as far too low.</summary>
    public const double TooLow = 0.4;

    /// <summary>
    /// The gaps of <paramref name="checkedBerths"/> (every berth when empty). A type is expected in a berth when at least
    /// half of the other berths (two at least) have it; the expected number is the other berths' median per metre times
    /// this berth's length (their median count when lengths are unknown). Missing: none where 3 or more are expected.
    /// Far too low: under <see cref="TooLow"/> of 5 or more expected.
    /// </summary>
    public static List<Gap> Compare(IReadOnlyList<Berth> berths, IReadOnlyCollection<int> checkedBerths)
    {
        return Compare(berths, checkedBerths, 3);
    }

    /// <summary>As <see cref="Compare(IReadOnlyList{Berth}, IReadOnlyCollection{int})"/>; <paramref name="missingAt"/>: how many expected make "none" a gap (1 for a sheet's views).</summary>
    public static List<Gap> Compare(IReadOnlyList<Berth> berths, IReadOnlyCollection<int> checkedBerths, int missingAt)
    {
        var gaps = new List<Gap>();
        var kinds = berths.SelectMany(b => b.Counts.Keys).Distinct(StringComparer.Ordinal).ToList();
        foreach (var b in berths.Where(b => checkedBerths.Count == 0 || checkedBerths.Contains(b.Number)).OrderBy(b => b.Number))
        {
            var others = berths.Where(o => o.Number != b.Number).ToList();
            if (others.Count < 2) continue;
            var byLength = b.LengthM > 0 && others.All(o => o.LengthM > 0);
            foreach (var kind in kinds)
            {
                var having = others.Where(o => o.Counts.TryGetValue(kind, out var n) && n > 0).ToList();
                if (having.Count < 2 || having.Count * 2 < others.Count) continue;
                var expected = byLength
                    ? Median(others.Select(o => (o.Counts.TryGetValue(kind, out var n) ? n : 0) / o.LengthM)) * b.LengthM
                    : Median(others.Select(o => (double)(o.Counts.TryGetValue(kind, out var n) ? n : 0)));
                var want = (int)Math.Round(expected);
                var have = b.Counts.TryGetValue(kind, out var h) ? h : 0;
                var missing = have == 0 && want >= missingAt;
                var low = have > 0 && want >= 5 && have < TooLow * expected;
                if (!missing && !low) continue;
                var counts = having.Select(o => o.Counts[kind]).ToList();
                gaps.Add(new Gap(b.Number, kind, have, want,
                    $"{having.Count} of {others.Count} other berths have {(counts.Min() == counts.Max() ? counts.Min().ToString() : $"{counts.Min()}-{counts.Max()}")}",
                    missing ? "missing: the other berths have these and this one has none" : "far too few for what the other berths have"));
            }
            // Where things stand: the same types spaced and set back as on the other berths (bug 183: tie-downs, crane items).
            foreach (var pair in b.Layout ?? new Dictionary<string, (double SpacingMm, double OffsetMm)>())
            {
                var (kind, mine) = (pair.Key, pair.Value);
                var theirs = others.Where(o => o.Layout is not null && o.Layout.ContainsKey(kind)).Select(o => o.Layout![kind]).ToList();
                if (theirs.Count < 2 || theirs.Count * 2 < others.Count) continue;
                var spacing = Median(theirs.Select(t => t.SpacingMm));
                var offset = Median(theirs.Select(t => t.OffsetMm));
                string Range(IEnumerable<double> v) { var l = v.Select(x => (int)Math.Round(x)).ToList(); return l.Min() == l.Max() ? $"{l.Min()} mm" : $"{l.Min()}-{l.Max()} mm"; }
                if (spacing > 0 && Math.Abs(mine.SpacingMm - spacing) > Math.Max(SpacingSlackMm, 0.2 * spacing))
                    gaps.Add(new Gap(b.Number, kind + " (spacing)", (int)Math.Round(mine.SpacingMm), (int)Math.Round(spacing),
                        $"{theirs.Count} other berths space them {Range(theirs.Select(t => t.SpacingMm))}", "spaced differently from the other berths"));
                if (Math.Abs(mine.OffsetMm - offset) > Math.Max(OffsetSlackMm, 0.2 * offset))
                    gaps.Add(new Gap(b.Number, kind + " (offset across the quay)", (int)Math.Round(mine.OffsetMm), (int)Math.Round(offset),
                        $"{theirs.Count} other berths set them {Range(theirs.Select(t => t.OffsetMm))} from the quay's edge", "set at another distance from the edge than on the other berths"));
            }
        }
        return gaps.OrderBy(g => g.Berth).ThenBy(g => g.Have).ThenByDescending(g => g.Expected).ToList();
    }

    /// <summary>
    /// The usual spacing along the quay of points of one type, and their usual distance from the nearer long edge of the
    /// berth, in mm, from points in feet. The quay's direction is the main direction of all the berth's points (it need not
    /// run along x or y). Null with fewer than three points.
    /// </summary>
    public static (double SpacingMm, double OffsetMm)? Layout(IReadOnlyList<(double X, double Y)> berth, IReadOnlyList<(double X, double Y)> points)
    {
        if (points.Count < 3 || berth.Count < 3) return null;
        double mx = berth.Average(p => p.X), my = berth.Average(p => p.Y), sxx = 0, syy = 0, sxy = 0;
        foreach (var (x, y) in berth) { sxx += (x - mx) * (x - mx); syy += (y - my) * (y - my); sxy += (x - mx) * (y - my); }
        var angle = 0.5 * Math.Atan2(2 * sxy, sxx - syy);
        double ux = Math.Cos(angle), uy = Math.Sin(angle);
        double Across((double X, double Y) p) => -(p.X - mx) * uy + (p.Y - my) * ux;
        double Along((double X, double Y) p) => (p.X - mx) * ux + (p.Y - my) * uy;
        var lo = berth.Min(Across);
        var hi = berth.Max(Across);
        var along = points.Select(Along).OrderBy(a => a).ToList();
        // Points at the same place along (a pair side by side) are one position.
        var gaps = along.Zip(along.Skip(1), (a, c) => c - a).Where(d => d * 304.8 > 50).ToList();
        if (gaps.Count < 2) return null;
        var offset = Median(points.Select(p => Math.Min(Across(p) - lo, hi - Across(p))));
        return (Median(gaps) * 304.8, offset * 304.8);
    }

    /// <summary>A berth number from the parameter's text ("4", "04", "Berth 4", "B4"); 0 when there is none.</summary>
    public static int NumberOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var m = System.Text.RegularExpressions.Regex.Match(text, @"\d+");
        return m.Success && int.TryParse(m.Value, out var n) && n is > 0 and < 1000 ? n : 0;
    }

    private static double Median(IEnumerable<double> values)
    {
        var v = values.OrderBy(x => x).ToList();
        if (v.Count == 0) return 0;
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
    }

    // ---- Every berth's list, kept and updated by what changed -------------------------------------------------------

    /// <summary>One model element as the berth lists need it: its berth, kind, where it stands, and its plan box (feet).</summary>
    public sealed record Item(int Berth, string Kind, double X, double Y, bool HasPoint, bool Placed, double MinX, double MinY, double MaxX, double MaxY, bool HasBox);

    /// <summary>One annotation or sheet item: the view or sheet that owns it, and what it is ("tag: Pile Tag: Mark").</summary>
    public sealed record Note(long Owner, string What);

    /// <summary>
    /// Every berth's elements and every sheet's annotations by id, kept between runs (bug 183: finding what a berth lacks
    /// must be quick). A run reads only the elements that changed since the last (ChangeTracker.TakeFor) and sets them here.
    /// </summary>
    public sealed class Ledger
    {
        public readonly Dictionary<long, Item> Items = new();
        public readonly Dictionary<long, Note> Notes = new();
        public bool Complete;

        public void Set(long id, Item? item) { if (item is null) Items.Remove(id); else Items[id] = item; }
        public void SetNote(long id, Note? note) { if (note is null) Notes.Remove(id); else Notes[id] = note; }

        /// <summary>Each berth's counts, length (m) and the layout of its placed types, from the items.</summary>
        public List<Berth> Berths()
        {
            var result = new List<Berth>();
            foreach (var group in Items.Values.GroupBy(i => i.Berth).OrderBy(g => g.Key))
            {
                var counts = group.GroupBy(i => i.Kind, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
                // Boxes over ~900 m are a stray far away: left out of the length.
                var boxes = group.Where(i => i.HasBox && i.MaxX - i.MinX < 3000 && i.MaxY - i.MinY < 3000).ToList();
                var length = boxes.Count == 0 ? 0 : Math.Max(boxes.Max(i => i.MaxX) - boxes.Min(i => i.MinX), boxes.Max(i => i.MaxY) - boxes.Min(i => i.MinY)) * 0.3048;
                var all = group.Where(i => i.HasPoint).Select(i => (i.X, i.Y)).ToList();
                var layout = new Dictionary<string, (double SpacingMm, double OffsetMm)>(StringComparer.Ordinal);
                foreach (var kind in group.Where(i => i.Placed && i.HasPoint).GroupBy(i => i.Kind, StringComparer.Ordinal))
                    if (Layout(all, kind.Select(i => (i.X, i.Y)).ToList()) is { } l) layout[kind.Key] = l;
                result.Add(new Berth(group.Key, counts, length, layout));
            }
            return result;
        }

        /// <summary>Each berth's sheet contents keyed "series|what": the views and schedules given, and the annotations kept here, by their owner's berth and series.</summary>
        public List<Berth> Sheets(IReadOnlyDictionary<long, (int Berth, int Series)> owners, IEnumerable<(int Berth, int Series, string What)> placed)
        {
            var counts = new Dictionary<int, Dictionary<string, int>>();
            void Add(int berth, string what)
            {
                if (!counts.TryGetValue(berth, out var c)) counts[berth] = c = new Dictionary<string, int>(StringComparer.Ordinal);
                c[what] = c.TryGetValue(what, out var n) ? n + 1 : 1;
            }
            foreach (var (berth, series, what) in placed) Add(berth, $"{series}|{what}");
            foreach (var note in Notes.Values)
                if (owners.TryGetValue(note.Owner, out var at)) Add(at.Berth, $"{at.Series}|{note.What}");
            return counts.OrderBy(p => p.Key).Select(p => new Berth(p.Key, p.Value, 0)).ToList();
        }
    }
}
