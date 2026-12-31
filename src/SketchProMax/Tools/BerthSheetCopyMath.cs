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
    public static List<(Note? Source, Note? Target, Verdict Verdict, double Off)> Compare(IList<Note> source, IList<Note> target, double same)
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
        for (var j = 0; j < target.Count; j++)
            if (!used.Contains(j)) result.Add((null, target[j], Verdict.Extra, 0));
        return result;
    }

    /// <summary>One line per difference that is left, grouped by kind, for the answer; at most <paramref name="max"/> lines.</summary>
    public static List<string> Left(IEnumerable<string> lines, int max = 40)
    {
        var all = lines.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        var grouped = all.GroupBy(l => l).Select(g => g.Count() > 1 ? $"{g.Key} (x{g.Count()})" : g.Key).ToList();
        return grouped.Count > max ? grouped.Take(max).Append($"and {grouped.Count - max} more").ToList() : grouped;
    }
}
