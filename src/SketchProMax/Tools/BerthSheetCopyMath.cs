using System.Text.RegularExpressions;

namespace SketchProMax.Tools;

/// <summary>
/// The Revit-free part of copy_sheet_from_berth (bug 206, 31 Dec 2026): after a whole day of jobs, the first check of a
/// port model's Berth 6 sheets against finished Berth 7 matched 0 of 9 sheets. Each job had worked out each sheet by
/// itself (view titles, filters and pile display, grid heads, tag direction, dimension string positions, missing
/// strings), and the differences were found only afterwards. Here: which sheet and view of one berth stands for which of
/// another, how a point of the finished berth's view lands in the other berth's view, and which annotations are the
/// same, out of place, missing or extra.
/// </summary>
internal static class BerthSheetCopyMath
{
    /// <summary>
    /// <paramref name="text"/> with berth <paramref name="from"/> named as berth <paramref name="to"/>: "BERTH 7" (and
    /// "BERTH 07"), "B7" as a word, and in sheet numbers "-07-". Other numbers stay as they are ("BERTH 17", "B70",
    /// "SC-107").
    /// </summary>
    public static string SwapBerth(string text, int from, int to)
    {
        if (string.IsNullOrEmpty(text) || from == to) return text ?? "";
        var t = Regex.Replace(text, $@"(?<=\bBERTH\s*)0?{from}\b", to.ToString(), RegexOptions.IgnoreCase);
        t = Regex.Replace(t, $@"\bB0?{from}\b", m => (char.IsUpper(m.Value[0]) ? "B" : "b") + to, RegexOptions.IgnoreCase);
        t = Regex.Replace(t, $@"(?<=-)0?{from}(?=-)", m => m.Value.Length == 2 ? to.ToString("00") : to.ToString());
        return t;
    }

    /// <summary>
    /// How the names of the finished example become the names of the other one (bug 207): a berth number (as
    /// <see cref="SwapBerth"/>), and any words, e.g. "ZONE A" for "ZONE B", "LEVEL 02" for "LEVEL 03", "BLOCK 1" for
    /// "BLOCK 2". A word is swapped only where it stands alone (not inside a longer word or number), in any case; an
    /// upper-case match is written in upper case.
    /// </summary>
    public sealed record Swap(int FromBerth, int ToBerth, IReadOnlyList<(string From, string To)> Words)
    {
        public static Swap Berths(int from, int to) => new(from, to, []);
        public static Swap Of(IEnumerable<(string From, string To)> words) => new(0, 0, words.Where(w => w.From.Trim().Length > 0 && w.From != w.To).Select(w => (w.From.Trim(), w.To.Trim())).ToList());
        public bool IsEmpty => (FromBerth == 0 || FromBerth == ToBerth) && Words.Count == 0;

        public string Apply(string text)
        {
            var t = FromBerth > 0 && ToBerth > 0 ? SwapBerth(text ?? "", FromBerth, ToBerth) : text ?? "";
            if (Words.Count == 0 || t.Length == 0) return t;
            // All words at once, so "A" -> "B" and "B" -> "C" don't run into each other.
            var pattern = string.Join("|", Words.Select(w => w.From).OrderByDescending(w => w.Length).Select(w =>
                (char.IsLetterOrDigit(w[0]) ? @"(?<![A-Za-z0-9])" : "") + Regex.Escape(w) + (char.IsLetterOrDigit(w[w.Length - 1]) ? @"(?![A-Za-z0-9])" : "")));
            return Regex.Replace(t, pattern, m =>
            {
                var to = Words.First(w => string.Equals(w.From, m.Value, StringComparison.OrdinalIgnoreCase)).To;
                return m.Value.Any(char.IsLetter) && m.Value == m.Value.ToUpperInvariant() ? to.ToUpperInvariant() : to;
            }, RegexOptions.IgnoreCase);
        }

        /// <summary>What it swaps, for the answer: "berth 7 -> 6", "ZONE A -> ZONE B".</summary>
        public override string ToString() => string.Join(", ",
            (FromBerth > 0 ? new[] { $"berth {FromBerth} -> {ToBerth}" } : []).Concat(Words.Select(w => $"{w.From} -> {w.To}")));
    }

    /// <summary>The berth a sheet number or view name names: "-07-SC-" or "BERTH 7"; null when none.</summary>
    public static int? BerthOf(string text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var m = Regex.Match(text, @"-(\d{2})-[A-Z]{2}-\d+", RegexOptions.IgnoreCase);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var b) && b > 0) return b;
        m = Regex.Match(text, @"\bBERTH\s*0?(\d{1,2})\b", RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, out b) ? b : null;
    }

    /// <summary>A view placed on a sheet, as far as pairing goes.</summary>
    public sealed record Placed(long ViewId, string Name, string Number, string Kind);

    /// <summary>
    /// Which target view stands for each source view: the one named like it with the berth swapped, else (same kind of
    /// view) the one with the same detail number, else the only one of that kind left. Legends and schedules that are
    /// not named after a berth pair with themselves. Each target view is used once.
    /// </summary>
    public static List<(Placed Source, Placed? Target, string How)> Pair(IList<Placed> source, IList<Placed> target, int from, int to) =>
        Pair(source, target, Swap.Berths(from, to));

    /// <summary>As the berth one, with any swap of names (bug 207).</summary>
    public static List<(Placed Source, Placed? Target, string How)> Pair(IList<Placed> source, IList<Placed> target, Swap swap)
    {
        var free = target.ToList();
        var pairs = new List<(Placed, Placed?, string)>();
        Placed? Take(Func<Placed, bool> test)
        {
            var hit = free.FirstOrDefault(test);
            if (hit is not null) free.Remove(hit);
            return hit;
        }
        var later = new List<Placed>();
        foreach (var s in source)
        {
            var name = Norm(swap.Apply(s.Name));
            if (Take(t => Norm(t.Name) == name) is { } byName) pairs.Add((s, byName, "name"));
            else later.Add(s);
        }
        foreach (var s in later)
        {
            if (s.Number.Length > 0 && Take(t => t.Kind == s.Kind && t.Number == s.Number) is { } byNumber) pairs.Add((s, byNumber, "detail number"));
            else if (free.Count(t => t.Kind == s.Kind) == 1 && source.Count(x => x.Kind == s.Kind) == 1 && Take(t => t.Kind == s.Kind) is { } only) pairs.Add((s, only, "only one of its kind"));
            else pairs.Add((s, null, ""));
        }
        return pairs.OrderBy(p => source.IndexOf(p.Item1)).ToList();
    }

    private static string Norm(string s) => Regex.Replace(s ?? "", @"\s+", " ").Trim().ToUpperInvariant();

    // ---- Where a point of the source view lands in the target view ----------------------------------------------------

    /// <summary>
    /// The frame of a crop outline: its middle, and the direction of its longest side (an angle in radians). The side's
    /// direction is ambiguous by a half turn; <paramref name="near"/> picks the one closest to that angle.
    /// </summary>
    public static (double X, double Y, double Angle) CropFrame(IList<(double X, double Y)> loop, double? near = null)
    {
        if (loop.Count < 3) throw new ArgumentException("A crop outline needs at least three corners.");
        double cx = loop.Average(p => p.X), cy = loop.Average(p => p.Y);
        double best = -1, angle = 0;
        for (var i = 0; i < loop.Count; i++)
        {
            var a = loop[i]; var b = loop[(i + 1) % loop.Count];
            var len = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
            if (len > best + 1e-9) { best = len; angle = Math.Atan2(b.Y - a.Y, b.X - a.X); }
        }
        // One direction for a side: within a half turn, then the one nearer the hint (or nearer +x).
        angle = Rigid2.Normalize(angle);
        var hint = near ?? 0;
        if (Math.Abs(Rigid2.Normalize(angle - hint)) > Math.PI / 2) angle = Rigid2.Normalize(angle + Math.PI);
        return (cx, cy, angle);
    }

    /// <summary>The rigid motion taking the source crop's frame onto the target crop's (middle onto middle, side onto side).</summary>
    public static Rigid2 CropToCrop((double X, double Y, double Angle) source, (double X, double Y, double Angle) target)
    {
        var turn = Rigid2.Normalize(target.Angle - source.Angle);
        double c = Math.Cos(turn), s = Math.Sin(turn);
        return new(turn, target.X - (c * source.X - s * source.Y), target.Y - (s * source.X + c * source.Y));
    }

    /// <summary>A point that stands for an element when matching: its kind (category and, when known, type) and where it is.</summary>
    public readonly record struct Spot(string Kind, string Type, double X, double Y);

    /// <summary>
    /// <paramref name="start"/> made to fit: each source point is paired with the nearest target point of its kind within
    /// <paramref name="reach"/> after the motion, and the motion is fitted again to the pairs (three rounds, narrowing the
    /// reach). Kept as it is when fewer than three pairs are found or the fit moves points further apart.
    /// </summary>
    public static (Rigid2 Motion, int Pairs, double Rms) Refine(Rigid2 start, IList<Spot> source, IList<Spot> target, double reach)
    {
        var motion = start;
        var (pairs, rms) = Pairs(motion, source, target, reach);
        for (var round = 0; round < 3; round++)
        {
            var r = reach / (round + 1);
            var (from, to) = Matched(motion, source, target, Math.Max(r, reach / 4));
            if (from.Count < 3) break;
            var fitted = Rigid2.Fit(from, to);
            var (n, e) = Pairs(fitted, source, target, reach);
            if (n < pairs || (n == pairs && e >= rms - 1e-12)) break;
            (motion, pairs, rms) = (fitted, n, e);
        }
        return (motion, pairs, rms);
    }

    private static (List<(double X, double Y)> From, List<(double X, double Y)> To) Matched(Rigid2 m, IList<Spot> source, IList<Spot> target, double reach)
    {
        var from = new List<(double X, double Y)>(); var to = new List<(double X, double Y)>();
        var used = new HashSet<int>();
        foreach (var s in source)
        {
            var p = m.Apply((s.X, s.Y));
            var j = Nearest(target, s, p, reach, used);
            if (j < 0) continue;
            used.Add(j);
            from.Add((s.X, s.Y)); to.Add((target[j].X, target[j].Y));
        }
        return (from, to);
    }

    private static (int Pairs, double Rms) Pairs(Rigid2 m, IList<Spot> source, IList<Spot> target, double reach)
    {
        var (from, to) = Matched(m, source, target, reach);
        return (from.Count, from.Count == 0 ? double.MaxValue : m.Rms(from, to));
    }

    /// <summary>The target point of the same kind nearest to <paramref name="at"/> within <paramref name="reach"/> (same type first); -1 when none.</summary>
    public static int Nearest(IList<Spot> target, Spot of, (double X, double Y) at, double reach, ISet<int>? used = null)
    {
        int best = -1; double bestD = double.MaxValue;
        for (var j = 0; j < target.Count; j++)
        {
            var t = target[j];
            if (t.Kind != of.Kind || used?.Contains(j) == true) continue;
            var d = Math.Sqrt((t.X - at.X) * (t.X - at.X) + (t.Y - at.Y) * (t.Y - at.Y));
            if (d > reach) continue;
            // The same type wins over a nearer one of another type when both are within a tenth of the reach.
            var score = d + (t.Type == of.Type ? 0 : reach / 10);
            if (score < bestD) { bestD = score; best = j; }
        }
        return best;
    }

    // ---- Annotations: same, out of place, missing, extra ---------------------------------------------------------------

    /// <summary>
    /// One annotation as compared: its kind (tag, dimension, spot, text) with its type, what it is on (the matched host
    /// elements' ids in the target model, so source and target compare alike), its text, and where it sits in the target
    /// view's frame (the source one moved there).
    /// </summary>
    public sealed record Note(string Kind, string Type, string On, string Text, double X, double Y, long Id = 0, string Extra = "");

    public enum Verdict { Same, Moved, Missing, Extra }

    /// <summary>
    /// Each source annotation against the target's: the same when one of the same kind and type is on the same thing
    /// (or, for a text, says the same) within <paramref name="same"/>; moved when such a one is further away (it is moved,
    /// not made again); missing when none. Target annotations no source one stands for are extra. Each target one is
    /// used once.
    /// </summary>
    public static List<(Note? Source, Note? Target, Verdict Verdict, double Off)> Compare(IList<Note> source, IList<Note> target, double same, double near = 0)
    {
        var used = new HashSet<int>();
        var result = new List<(Note?, Note?, Verdict, double)>();
        foreach (var s in source)
        {
            int best = -1; double bestD = double.MaxValue;
            for (var j = 0; j < target.Count; j++)
            {
                if (used.Contains(j)) continue;
                var t = target[j];
                if (t.Kind != s.Kind || t.Type != s.Type) continue;
                var alike = s.On.Length > 0 ? t.On == s.On : Norm(t.Text) == Norm(s.Text);
                if (!alike) continue;
                var d = Math.Sqrt((t.X - s.X) * (t.X - s.X) + (t.Y - s.Y) * (t.Y - s.Y));
                if (d < bestD) { bestD = d; best = j; }
            }
            if (best < 0) { result.Add((s, null, Verdict.Missing, 0)); continue; }
            used.Add(best);
            result.Add((s, target[best], bestD <= same && Norm(target[best].Extra) == Norm(s.Extra) ? Verdict.Same : Verdict.Moved, bestD));
        }
        // Tags whose element wasn't matched (their host stands nowhere in the other view) pair with a tag of the same type
        // there by place, when the texts differ at most by the design section (piles marked DS03 on one berth, DS04 on
        // the other): the same tag of the same pile, not one missing and one extra.
        if (near > 0)
            for (var i = 0; i < result.Count; i++)
            {
                var (s, _, v, _) = result[i];
                if (v != Verdict.Missing || s is null || s.Kind != "tag" || !(s.On.Length == 0 || s.On.Contains('?'))) continue;
                int best = -1; double bestD = double.MaxValue;
                for (var j = 0; j < target.Count; j++)
                {
                    if (used.Contains(j)) continue;
                    var t = target[j];
                    if (t.Kind != "tag" || t.Type != s.Type || WithoutDesignSection(t.Text) != WithoutDesignSection(s.Text)) continue;
                    var d = Math.Sqrt((t.X - s.X) * (t.X - s.X) + (t.Y - s.Y) * (t.Y - s.Y));
                    if (d <= near && d < bestD) { bestD = d; best = j; }
                }
                if (best < 0) continue;
                used.Add(best);
                result[i] = (s, target[best], bestD <= same ? Verdict.Same : Verdict.Moved, bestD);
            }
        for (var j = 0; j < target.Count; j++)
            if (!used.Contains(j)) result.Add((null, target[j], Verdict.Extra, 0));
        return result;
    }

    // ---- What may be copied at all (first real runs, 31 Dec 2026) ---------------------------------------------------------

    /// <summary>
    /// An annotation a view's collector gave, with what decides whether it may be copied: its line style (detail lines),
    /// whether it is hidden in the view, whether it sits inside the view's crop (with a margin for tags and dimensions
    /// drawn beside it), and whether an earlier run of this tool made it.
    /// </summary>
    public sealed record Candidate(Note Note, string Style, bool Hidden, bool InCrop, bool MadeByUs);

    /// <summary>
    /// The first real runs (a port model, 31 Dec 2026) copied a shared parent plan's invisible detail lines once per run,
    /// so they doubled each time (64, 128, 256, 512): a dependent view's collector also gives its parent's annotations,
    /// including the ones earlier runs made for other berths, most of them outside the view's crop. Only what the view
    /// itself shows and draws is copied: not invisible or reference lines, not what is hidden in the view, not what lies
    /// outside its crop, and never what this tool made before.
    /// </summary>
    public static bool Copyable(Candidate c) => !c.Hidden && c.InCrop && !c.MadeByUs && !Unseen(c.Style);

    /// <summary>The target's own annotations as compared: what it shows inside its crop (made by us or not).</summary>
    public static bool Shown(Candidate c) => !c.Hidden && c.InCrop && !Unseen(c.Style);

    /// <summary>Line styles that draw nothing on the sheet: invisible lines and reference or sketch lines.</summary>
    public static bool Unseen(string style)
    {
        if (string.IsNullOrWhiteSpace(style)) return false;
        var s = style.Trim().ToUpperInvariant();
        return s.Contains("INVISIBLE") || s.Contains("REFERENCE") || s.StartsWith("<SKETCH", StringComparison.Ordinal) || s.StartsWith("<AREA BOUNDARY", StringComparison.Ordinal)
               || s.StartsWith("<ROOM SEPARATION", StringComparison.Ordinal) || s.StartsWith("<SPACE SEPARATION", StringComparison.Ordinal);
    }

    /// <summary>Whether a point is inside a closed outline, or within <paramref name="margin"/> of it. No outline: inside.</summary>
    public static bool Inside(IList<(double X, double Y)> loop, (double X, double Y) p, double margin = 0)
    {
        if (loop.Count < 3) return true;
        var inside = false;
        for (int i = 0, j = loop.Count - 1; i < loop.Count; j = i++)
        {
            var (a, b) = (loop[i], loop[j]);
            if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
        }
        if (inside || margin <= 0) return inside;
        for (int i = 0, j = loop.Count - 1; i < loop.Count; j = i++)
            if (SegmentDistance(loop[j], loop[i], p) <= margin) return true;
        return false;
    }

    private static double SegmentDistance((double X, double Y) a, (double X, double Y) b, (double X, double Y) p)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y, len = dx * dx + dy * dy;
        var t = len <= 0 ? 0 : Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len));
        double x = a.X + t * dx - p.X, y = a.Y + t * dy - p.Y;
        return Math.Sqrt(x * x + y * y);
    }

    /// <summary>
    /// A view would get far more new annotations than its finished example holds: nothing is made there, and it is
    /// listed. More than the example's own count can only come from a fault; past <paramref name="limit"/> in one view it
    /// is stopped too.
    /// </summary>
    public static bool Runaway(int toMake, int exampleCount, int limit) => toMake > Math.Max(exampleCount, 0) || toMake > limit;

    /// <summary>
    /// Whether a viewport may be moved: its outline after the move must stay within the finished sheet's viewport outline,
    /// grown by <paramref name="grow"/> on each side (on 06-SC-111 a bigger elevation was moved into the title block). A
    /// viewport of a different size is left where it is and listed.
    /// </summary>
    public static bool FitsWhere((double MinX, double MinY, double MaxX, double MaxY) moved, (double MinX, double MinY, double MaxX, double MaxY) example, double grow) =>
        moved.MinX >= example.MinX - grow && moved.MinY >= example.MinY - grow && moved.MaxX <= example.MaxX + grow && moved.MaxY <= example.MaxY + grow;

    /// <summary>
    /// The safety limit per view: a view whose matched elements still sit further apart than <paramref name="limit"/>
    /// after the (piece by piece) fit, or with fewer than three matched, gets no change at all and is listed.
    /// </summary>
    public static bool Trusted(int fitted, double rms, double limit) => fitted >= 3 && rms <= limit;

    // ---- Piece by piece on a curved quay ----------------------------------------------------------------------------------

    /// <summary>
    /// The motion fitted to the <paramref name="k"/> matched pairs nearest to <paramref name="at"/> (in the source view's
    /// frame), with how far those pairs still are apart after it. One rigid fit for a whole curved part was off by
    /// 175-433 mm; nearby elements follow the curve piece by piece. Null when fewer than three pairs are known.
    /// </summary>
    public static (Rigid2 Motion, double Rms)? LocalFit(IList<(double X, double Y)> from, IList<(double X, double Y)> to, (double X, double Y) at, int k = 8)
    {
        if (from.Count < 3 || from.Count != to.Count) return null;
        var near = Enumerable.Range(0, from.Count)
            .OrderBy(i => (from[i].X - at.X) * (from[i].X - at.X) + (from[i].Y - at.Y) * (from[i].Y - at.Y))
            .Take(Math.Max(3, k)).ToList();
        var f = near.Select(i => from[i]).ToList(); var t = near.Select(i => to[i]).ToList();
        // A row of points in one line fixes no turn: then the turn of all pairs is kept and only the shift fitted.
        var spread = Spread(f);
        var m = spread > 1e-6 ? Rigid2.Fit(f, t) : Rigid2.Fit(f, t, rotate: false);
        return (m, m.Rms(f, t));
    }

    private static double Spread(IList<(double X, double Y)> p)
    {
        double mx = p.Average(q => q.X), my = p.Average(q => q.Y), sxx = 0, syy = 0, sxy = 0;
        foreach (var q in p) { sxx += (q.X - mx) * (q.X - mx); syy += (q.Y - my) * (q.Y - my); sxy += (q.X - mx) * (q.Y - my); }
        var tr = sxx + syy; var det = sxx * syy - sxy * sxy;
        var big = tr / 2 + Math.Sqrt(Math.Max(0, tr * tr / 4 - det));
        return big <= 0 ? 0 : (tr - big) / p.Count;
    }

    /// <summary>The matched pairs (source point, target point) the motion fits to, for <see cref="LocalFit"/>.</summary>
    public static (List<(double X, double Y)> From, List<(double X, double Y)> To) PairsOf(Rigid2 m, IList<Spot> source, IList<Spot> target, double reach) =>
        Matched(m, source, target, reach);

    // ---- Tags that differ only by design section ---------------------------------------------------------------------------

    /// <summary>A tag's text without its design-section marks ("P12 DS03" and "P12 DS04" read alike).</summary>
    public static string WithoutDesignSection(string text) =>
        Norm(Regex.Replace(text ?? "", @"\bD\.?S\.?\s*-?\s*\d+[A-Z]?\b", " ", RegexOptions.IgnoreCase));

    /// <summary>One line per difference that is left, grouped by kind, for the answer; at most <paramref name="max"/> lines.</summary>
    public static List<string> Left(IEnumerable<string> lines, int max = 40)
    {
        var all = lines.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        var grouped = all.GroupBy(l => l).Select(g => g.Count() > 1 ? $"{g.Key} (x{g.Count()})" : g.Key).ToList();
        return grouped.Count > max ? grouped.Take(max).Append($"and {grouped.Count - max} more").ToList() : grouped;
    }
}
