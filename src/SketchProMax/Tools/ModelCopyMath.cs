namespace SketchProMax.Tools;

/// <summary>
/// The Revit-free part of copy_model_like (bug 209, 31 Dec 2026): make a part of the model (a berth, zone, level or
/// block) like a finished one in one run, instead of a job working out each item by hand. The night before, port
/// tie-downs were re-measured, re-spaced and moved one station at a time; the owner: "for modelling it should be a one
/// step copy but not million steps repeating", and on the tie-down count: "it depends on length distances not 6 or 8".
/// So a finished part is not copied by a fixed offset: its items are read against its own blocks (the pieces between
/// joints, each with its own length and direction, so a turn is followed), the rule is found from them, and the rule is
/// applied to the other part's own blocks. Lengths are in metres here, angles in radians, in plan.
/// </summary>
internal static class ModelCopyMath
{
    /// <summary>
    /// A block of a part: a piece between joints (a capping beam or deck pour). <paramref name="X0"/>/<paramref name="Y0"/>
    /// is the start of its middle line, <paramref name="Angle"/> the direction along the part, <paramref name="Top"/> its top.
    /// </summary>
    public sealed record Block(long Id, double X0, double Y0, double Angle, double Length, double Width, double Top)
    {
        public (double U, double V) Local(double x, double y)
        {
            double c = Math.Cos(Angle), s = Math.Sin(Angle), dx = x - X0, dy = y - Y0;
            return (dx * c + dy * s, -dx * s + dy * c);
        }

        public (double X, double Y) World(double u, double v)
        {
            double c = Math.Cos(Angle), s = Math.Sin(Angle);
            return (X0 + u * c - v * s, Y0 + u * s + v * c);
        }

        public double MidX => X0 + Math.Cos(Angle) * Length / 2;
        public double MidY => Y0 + Math.Sin(Angle) * Length / 2;
    }

    /// <summary>An item of a part: its kind (category and type), where it is, its top and which way it faces.</summary>
    public sealed record Item(long Id, string Category, string Type, double X, double Y, double Top, double Angle);

    /// <summary>An item against its block: along (U from the block's start), across (V from its middle line), up (Dz from its top), turn.</summary>
    public sealed record Placed(Item Item, int Block, double U, double V, double Dz, double Turn);

    /// <summary>Where the rule puts an item in the other part, from which finished item, and why there.</summary>
    public sealed record Want(Item From, int Block, double X, double Y, double Top, double Angle, string How);

    public enum Act { Keep, Move, Add, Extra, Cannot }

    /// <summary>One line of the plan: what happens to which item, and why.</summary>
    public sealed record Step(Act Act, Want? Want, Item? Target, string Why, double Off = 0);

    public enum Rule { Blocks, Pitch, Adjust }

    public static Rule? RuleOf(string? text) => (text ?? "").Trim().ToLowerInvariant() switch
    {
        "" or "blocks" or "block" or "joints" => Rule.Blocks,
        "pitch" or "spacing" or "run" => Rule.Pitch,
        "adjust" or "correct" or "existing" => Rule.Adjust,
        _ => null,
    };

    // ---- Blocks in order along the part --------------------------------------------------------------------------------

    /// <summary>
    /// The blocks in order along the part and each pointing the same way along it: the order follows the line through
    /// their middles (so a turned part keeps its order), the way is the one nearest to <paramref name="way"/> (the
    /// finished part's, so both parts run the same way). Null <paramref name="way"/>: the longest spread of the middles.
    /// </summary>
    public static (List<Block> Blocks, double Way) Order(IList<Block> blocks, double? way = null)
    {
        if (blocks.Count == 0) return ([], way ?? 0);
        var axis = way ?? Principal(blocks.Select(b => (b.MidX, b.MidY)).ToList(), blocks[0].Angle);
        double c = Math.Cos(axis), s = Math.Sin(axis);
        var list = blocks.Select(b =>
        {
            // Each block points along the part's way (a half turn otherwise: start and end swap).
            if (Math.Cos(Rigid2.Normalize(b.Angle - axis)) >= 0) return b;
            var (ex, ey) = b.World(b.Length, 0);
            return b with { X0 = ex, Y0 = ey, Angle = Rigid2.Normalize(b.Angle + Math.PI) };
        }).ToList();
        // Along the chain: by each middle's place on the way, but a turned part's later blocks follow from the nearest one.
        list = list.OrderBy(b => b.MidX * c + b.MidY * s).ToList();
        return (list, axis);
    }

    /// <summary>The direction of the longest spread of points (half turns ambiguous: the one nearest <paramref name="hint"/>).</summary>
    public static double Principal(IList<(double X, double Y)> p, double hint)
    {
        if (p.Count < 2) return hint;
        double mx = p.Average(q => q.X), my = p.Average(q => q.Y), sxx = 0, syy = 0, sxy = 0;
        foreach (var q in p) { sxx += (q.X - mx) * (q.X - mx); syy += (q.Y - my) * (q.Y - my); sxy += (q.X - mx) * (q.Y - my); }
        var a = 0.5 * Math.Atan2(2 * sxy, sxx - syy);
        return Math.Cos(Rigid2.Normalize(a - hint)) >= 0 ? a : Rigid2.Normalize(a + Math.PI);
    }

    /// <summary>
    /// Each item on its block: the block whose length holds it (nearest middle line first); one just past a block's
    /// end (by <paramref name="slack"/>) counts on the nearer block. Null when no block of the part holds it.
    /// </summary>
    public static Placed? Locate(IList<Block> blocks, Item item, double slack = 1.0)
    {
        Placed? best = null; double score = double.MaxValue;
        for (var i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i];
            var (u, v) = b.Local(item.X, item.Y);
            var outside = u < 0 ? -u : u > b.Length ? u - b.Length : 0;
            if (outside > slack) continue;
            var sc = outside * 1000 + Math.Abs(v);
            if (sc < score) { score = sc; best = new Placed(item, i, u, v, item.Top - b.Top, Rigid2.Normalize(item.Angle - b.Angle)); }
        }
        return best;
    }

    // ---- The rule, from the finished part --------------------------------------------------------------------------

    /// <summary>A block is full-length when it is at least this share of the finished part's usual (median) block.</summary>
    public const double FullShare = 0.8;

    /// <summary>
    /// What the finished part says about where items go in a block: set from the block's start or from its end
    /// (whichever the finished blocks keep the same; the start when both do), and the least distance kept from a joint.
    /// </summary>
    public sealed record Pattern(bool FromEnd, double Clearance, double Usual, string Text);

    public static Pattern Learn(IList<Block> blocks, IList<Placed> items)
    {
        var usual = Median(blocks.Select(b => b.Length).ToList());
        var full = Enumerable.Range(0, blocks.Count).Where(i => blocks[i].Length >= FullShare * usual).ToList();
        var starts = new List<double>(); var ends = new List<double>();
        foreach (var i in full)
        {
            var mine = items.Where(p => p.Block == i).ToList();
            if (mine.Count == 0) continue;
            starts.Add(mine.Min(p => p.U));
            ends.Add(blocks[i].Length - mine.Max(p => p.U));
        }
        var fromEnd = starts.Count >= 2 && Spread(ends) + 0.005 < Spread(starts);
        var clear = items.Count == 0 ? 0 : items.Min(p => Math.Min(p.U, blocks[p.Block].Length - p.U));
        var text = starts.Count == 0 ? "no items in the finished part's full-length blocks"
            : $"set from each block's {(fromEnd ? "end" : "start")} joint as on the finished part ({(fromEnd ? Range(ends) : Range(starts))} m from it), at least {clear:0.00} m from a joint";
        return new(fromEnd, clear, usual, text);
    }

    private static string Range(List<double> v) => v.Count == 0 ? "" : Math.Abs(v.Max() - v.Min()) < 0.005 ? $"{v[0]:0.00}" : $"{v.Min():0.00}-{v.Max():0.00}";

    private static double Spread(List<double> v) => v.Count < 2 ? 0 : v.Max() - v.Min();

    public static double Median(List<double> v)
    {
        if (v.Count == 0) return 0;
        var s = v.OrderBy(x => x).ToList();
        return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
    }

    /// <summary>
    /// Blocks rule: each block of the other part takes the items of the finished block of its class (full-length or
    /// short) nearest to it in length, as one pattern (so the spacing between items is kept), set from the same joint.
    /// An item that would come nearer a joint than the finished part keeps (less what a shorter block takes off the far
    /// end), nearer than <paramref name="minClearance"/>, or past the block, is listed, not placed.
    /// </summary>
    public static (List<Want> Wants, List<string> Cannot) ByBlocks(IList<Block> sb, IList<Placed> si, IList<Block> tb, Pattern rule, string label = "the finished part", double minClearance = 1.0)
    {
        var wants = new List<Want>(); var cannot = new List<string>();
        var full = new HashSet<int>(Enumerable.Range(0, sb.Count).Where(i => sb[i].Length >= FullShare * rule.Usual));
        for (var j = 0; j < tb.Count; j++)
        {
            var t = tb[j];
            var tFull = t.Length >= FullShare * rule.Usual;
            var pool = Enumerable.Range(0, sb.Count).Where(i => full.Contains(i) == tFull).ToList();
            if (pool.Count == 0)
            {
                cannot.Add($"block {j + 1} ({t.Length:0.00} m) is {(tFull ? "full-length" : "short")} and {label} has no such block to follow: nothing placed there");
                continue;
            }
            var like = pool.OrderBy(i => Math.Abs(sb[i].Length - t.Length)).ThenByDescending(i => si.Count(p => p.Block == i)).First();
            var s = sb[like];
            foreach (var p in si.Where(p => p.Block == like).OrderBy(p => p.U))
            {
                var u = rule.FromEnd ? t.Length - (s.Length - p.U) : p.U;
                var tag = $"like block {like + 1} of {label} ({s.Length:0.00} m), {(rule.FromEnd ? t.Length - u : u):0.00} m from its {(rule.FromEnd ? "end" : "start")} joint";
                var clear = Math.Min(u, t.Length - u);
                // Set from one joint, a shorter block brings the far joint nearer by the difference: that much is the rule.
                // Nearer than that, or than minClearance, the rule doesn't hold there.
                var keep = Math.Max(minClearance, rule.Clearance - Math.Max(0, s.Length - t.Length));
                if (u < -0.001 || u > t.Length + 0.001 || clear < keep - 0.05)
                {
                    cannot.Add($"block {j + 1} ({t.Length:0.00} m): {p.Item.Type} {tag} would sit {clear:0.00} m from a joint (the finished part keeps at least {rule.Clearance:0.00} m; here at least {keep:0.00} m): not placed");
                    continue;
                }
                var (x, y) = t.World(u, p.V);
                wants.Add(new Want(p.Item, j, x, y, t.Top + p.Dz, Rigid2.Normalize(t.Angle + p.Turn), tag));
            }
        }
        return (wants, cannot);
    }

    /// <summary>
    /// Pitch rule: items at a steady spacing along the whole part (fenders, bollards, rings): the same spacing and the same
    /// distance from the part's start, as many as the other part's length holds with the end distance kept. Each station
    /// takes the finished station of the same number (the last one past the end), so a station's items keep their places
    /// across. Along the blocks one after another, so a turn is followed.
    /// </summary>
    public static (List<Want> Wants, List<string> Cannot, string Text) ByPitch(IList<Block> sb, IList<Placed> si, IList<Block> tb, double station = 0.5)
    {
        var wants = new List<Want>(); var cannot = new List<string>();
        if (si.Count == 0 || sb.Count == 0 || tb.Count == 0) return (wants, ["nothing to follow"], "");
        var sStart = Starts(sb); var tStart = Starts(tb);
        var sTotal = sStart[^1] + sb[^1].Length; var tTotal = tStart[^1] + tb[^1].Length;
        // Stations: items within half a metre along are one station.
        var along = si.Select(p => (p, at: sStart[p.Block] + p.U)).OrderBy(x => x.at).ToList();
        var stations = new List<List<(Placed P, double At)>>();
        foreach (var x in along)
        {
            if (stations.Count > 0 && x.at - stations[^1][0].At <= station) stations[^1].Add(x);
            else stations.Add([x]);
        }
        var at = stations.Select(s => s.Average(x => x.At)).ToList();
        var gaps = at.Zip(at.Skip(1), (a, b) => b - a).ToList();
        if (gaps.Count == 0) return (wants, ["only one station in the finished part: no spacing to follow (use rule blocks)"], "");
        var pitch = Median(gaps);
        if (gaps.Any(g => Math.Abs(g - pitch) > Math.Max(0.05 * pitch, 0.1)))
            cannot.Add($"the finished part's spacing is not steady ({gaps.Min():0.00}-{gaps.Max():0.00} m): placed at {pitch:0.00} m; if it follows the joints, use rule blocks");
        double first = at[0], last = sTotal - at[^1];
        var n = (int)Math.Floor((tTotal - first - last) / pitch + 1e-6) + 1;
        var text = $"every {pitch:0.00} m from {first:0.00} m after the start, at least {last:0.00} m before the end: {n} stations on {tTotal:0.00} m (finished part: {stations.Count} on {sTotal:0.00} m)";
        for (var k = 0; k < n; k++)
        {
            var target = first + k * pitch;
            var src = stations[Math.Min(k, stations.Count - 1)];
            foreach (var (p, pa) in src)
            {
                var c = target + (pa - at[Math.Min(k, stations.Count - 1)]);
                var j = BlockAt(tStart, tb, c);
                var t = tb[j];
                var u = c - tStart[j];
                var (x, y) = t.World(u, p.V);
                wants.Add(new Want(p.Item, j, x, y, t.Top + p.Dz, Rigid2.Normalize(t.Angle + p.Turn), $"station {k + 1}: {c:0.00} m along, every {pitch:0.00} m"));
            }
        }
        return (wants, cannot, text);
    }

    private static List<double> Starts(IList<Block> b)
    {
        var list = new List<double>(); double s = 0;
        foreach (var x in b) { list.Add(s); s += x.Length; }
        return list;
    }

    private static int BlockAt(List<double> starts, IList<Block> blocks, double c)
    {
        for (var j = blocks.Count - 1; j >= 0; j--) if (c >= starts[j] - 1e-9) return j;
        return 0;
    }

    // ---- What is already there ------------------------------------------------------------------------------------

    /// <summary>
    /// Each wanted place against the other part's items of the same category: kept when one is there (within
    /// <paramref name="same"/> along, across and up, facing the same way, of the same type), moved when one is within
    /// <paramref name="reach"/> (nearest first, same type first), added when none is. The other part's items no wanted
    /// place takes are extra: listed, never deleted.
    /// </summary>
    public static List<Step> Against(IList<Want> wants, IList<Item> existing, double reach, double same = 0.01, double turn = 0.0087)
    {
        var steps = new List<Step>();
        var used = new HashSet<long>();
        var order = wants.Select((w, i) => (w, i, d: Nearest(w, existing, used, reach).D)).OrderBy(x => x.d).ToList();
        var result = new Step?[wants.Count];
        foreach (var (w, i, _) in order)
        {
            var (hit, d) = Nearest(w, existing, used, reach);
            if (hit is null) { result[i] = new Step(Act.Add, w, null, w.How); continue; }
            used.Add(hit.Id);
            var dz = Math.Abs(hit.Top - w.Top);
            var facing = Math.Abs(Rigid2.Normalize(hit.Angle - w.Angle));
            facing = Math.Min(facing, Math.Abs(Math.PI - facing)); // a square item faces alike both ways
            var alike = d <= same && dz <= same / 2 && facing <= turn && hit.Type == w.From.Type;
            result[i] = new Step(alike ? Act.Keep : Act.Move, w, hit,
                alike ? "already there" : $"{w.How}: {(d > same ? $"moved {d:0.000} m" : "")}{(dz > same / 2 ? $" up/down {hit.Top - w.Top:+0.000;-0.000} m" : "")}{(facing > turn ? $" turned {facing * 180 / Math.PI:0.0}°" : "")}{(hit.Type != w.From.Type ? $" type {hit.Type} -> {w.From.Type}" : "")}".Trim(), d);
        }
        steps.AddRange(result.OfType<Step>());
        foreach (var e in existing.Where(e => !used.Contains(e.Id)))
            steps.Add(new Step(Act.Extra, null, e, "not where the finished part has one: left as it is"));
        return steps;
    }

    private static (Item? Hit, double D) Nearest(Want w, IList<Item> existing, HashSet<long> used, double reach)
    {
        Item? best = null; double bestScore = double.MaxValue, bestD = double.MaxValue;
        foreach (var e in existing)
        {
            if (used.Contains(e.Id) || e.Category != w.From.Category) continue;
            var d = Math.Sqrt((e.X - w.X) * (e.X - w.X) + (e.Y - w.Y) * (e.Y - w.Y));
            if (d > reach) continue;
            var score = d + (e.Type == w.From.Type ? 0 : reach / 10);
            if (score < bestScore) { bestScore = score; best = e; bestD = d; }
        }
        return (best, best is null ? double.MaxValue : bestD);
    }

    /// <summary>
    /// Adjust rule (pile embedment, types): only the other part's own items, each paired with the finished item at the
    /// same place in its block (as the blocks rule sets places), and given its height against the block and its type.
    /// Nothing is added; one with no finished item near its place is listed.
    /// </summary>
    public static List<Step> Adjust(IList<Block> sb, IList<Placed> si, IList<Block> tb, IList<Placed> ti, Pattern rule, double reach, double same = 0.005)
    {
        var steps = new List<Step>();
        var full = new HashSet<int>(Enumerable.Range(0, sb.Count).Where(i => sb[i].Length >= FullShare * rule.Usual));
        foreach (var p in ti)
        {
            var t = tb[p.Block];
            var tFull = t.Length >= FullShare * rule.Usual;
            var pool = Enumerable.Range(0, sb.Count).Where(i => full.Contains(i) == tFull).ToList();
            if (pool.Count == 0) { steps.Add(new Step(Act.Cannot, null, p.Item, "no finished block of its kind to follow")); continue; }
            var like = pool.OrderBy(i => Math.Abs(sb[i].Length - t.Length)).First();
            var s = sb[like];
            var u = rule.FromEnd ? s.Length - (t.Length - p.U) : p.U;
            var match = si.Where(q => q.Block == like && q.Item.Category == p.Item.Category)
                .Select(q => (q, d: Math.Sqrt((q.U - u) * (q.U - u) + (q.V - p.V) * (q.V - p.V)))).Where(x => x.d <= reach).OrderBy(x => x.d).FirstOrDefault();
            if (match.q is null) { steps.Add(new Step(Act.Cannot, null, p.Item, $"no finished item within {reach:0.0} m of its place in block {like + 1}: left as it is")); continue; }
            var want = new Want(match.q.Item, p.Block, p.Item.X, p.Item.Y, t.Top + match.q.Dz, p.Item.Angle, $"like {match.q.Item.Type} in block {like + 1} of the finished part");
            var dz = Math.Abs(p.Item.Top - want.Top);
            steps.Add(dz <= same && p.Item.Type == match.q.Item.Type
                ? new Step(Act.Keep, want, p.Item, "already alike")
                : new Step(Act.Move, want, p.Item, $"{want.How}:{(dz > same ? $" up/down {want.Top - p.Item.Top:+0.000;-0.000} m" : "")}{(p.Item.Type != match.q.Item.Type ? $" type {p.Item.Type} -> {match.q.Item.Type}" : "")}", dz));
        }
        return steps;
    }

    /// <summary>A short count for the answer: "8 kept, 4 moved, 4 added, 0 extra, 0 can't".</summary>
    public static string Count(IEnumerable<Step> steps)
    {
        var l = steps.ToList();
        return $"{l.Count(s => s.Act == Act.Keep)} kept, {l.Count(s => s.Act == Act.Move)} moved, {l.Count(s => s.Act == Act.Add)} added, {l.Count(s => s.Act == Act.Extra)} extra, {l.Count(s => s.Act == Act.Cannot)} can't";
    }

    /// <summary>A part value as compared: "03", "3" and "Berth 3" read alike; other text by its words.</summary>
    public static string PartKey(string? value)
    {
        var v = (value ?? "").Trim();
        var m = System.Text.RegularExpressions.Regex.Match(v, @"^(?:[A-Za-z]+\s*)?0*(\d+)$");
        return m.Success ? m.Groups[1].Value : v.ToUpperInvariant();
    }
}
