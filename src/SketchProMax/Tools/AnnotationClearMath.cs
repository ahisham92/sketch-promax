namespace SketchProMax.Tools;

/// <summary>
/// Whether the annotations a job step placed or moved sit clear (bug 205): not on another tag, dimension or note, not
/// across a match line, not across the crop edge. Boxes are in the view's own directions (right, up), shrunk the way the
/// sheet check shrinks tag boxes (Revit's box is a little bigger than the text), so this finds what the sheet check and
/// the teammate check would find, in the same answer as the step. Pure (the tests compile it).
/// </summary>
internal static class AnnotationClearMath
{
    internal readonly record struct Box(long Id, string Kind, double U0, double V0, double U1, double V1)
    {
        public bool Valid => U1 > U0 && V1 > V0;
    }

    /// <summary>The share of a box taken off each side before overlaps are judged (as SubmissionFormatTool's tag boxes).</summary>
    public const double Shrink = 0.15;

    public static Box Shrunk(Box b)
    {
        double du = (b.U1 - b.U0) * Shrink, dv = (b.V1 - b.V0) * Shrink;
        return b with { U0 = b.U0 + du, V0 = b.V0 + dv, U1 = b.U1 - du, V1 = b.V1 - dv };
    }

    public static bool Overlaps(Box a, Box b) => a.U0 < b.U1 && b.U0 < a.U1 && a.V0 < b.V1 && b.V0 < a.V1;

    /// <summary>True when the box lies partly inside and partly outside the crop (it crosses the crop edge).</summary>
    public static bool Straddles(Box b, Box crop)
    {
        var inside = b.U0 >= crop.U0 && b.U1 <= crop.U1 && b.V0 >= crop.V0 && b.V1 <= crop.V1;
        var apart = b.U1 <= crop.U0 || b.U0 >= crop.U1 || b.V1 <= crop.V0 || b.V0 >= crop.V1;
        return !inside && !apart;
    }

    /// <summary>True when the segment (u0,v0)-(u1,v1) passes through the box.</summary>
    public static bool Crosses(Box b, double u0, double v0, double u1, double v1)
    {
        // Liang-Barsky clip of the segment against the box.
        double t0 = 0, t1 = 1, du = u1 - u0, dv = v1 - v0;
        bool Clip(double p, double q)
        {
            if (Math.Abs(p) < 1e-12) return q >= 0;
            var r = q / p;
            if (p < 0) { if (r > t1) return false; if (r > t0) t0 = r; }
            else { if (r < t0) return false; if (r < t1) t1 = r; }
            return true;
        }
        return Clip(-du, u0 - b.U0) && Clip(du, b.U1 - u0) && Clip(-dv, v0 - b.V0) && Clip(dv, b.V1 - v0) && t0 <= t1;
    }

    /// <summary>
    /// The findings for the boxes a step placed or moved (<paramref name="mine"/>) against the others in the view, the
    /// match line segments and the crop: one line each, "tag 12 on dimension 34".
    /// </summary>
    public static List<string> Find(IReadOnlyList<Box> mine, IReadOnlyList<Box> others, IReadOnlyList<(long Id, double U0, double V0, double U1, double V1)> matchlines, Box? crop)
    {
        var found = new List<string>();
        var ids = mine.Select(m => m.Id).ToHashSet();
        for (var i = 0; i < mine.Count; i++)
        {
            var a = Shrunk(mine[i]);
            if (!a.Valid) continue;
            foreach (var o in others)
            {
                if (o.Id == a.Id || ids.Contains(o.Id) && o.Id < a.Id) continue; // a pair of own boxes once
                var b = Shrunk(o);
                if (b.Valid && Overlaps(a, b)) found.Add($"{a.Kind} {a.Id} on {o.Kind} {o.Id}");
            }
            foreach (var m in matchlines)
                if (Crosses(a, m.U0, m.V0, m.U1, m.V1)) { found.Add($"{a.Kind} {a.Id} across match line {m.Id}"); break; }
            if (crop is { } c && Straddles(mine[i], c)) found.Add($"{a.Kind} {a.Id} across the crop edge");
        }
        return found.Distinct().ToList();
    }

    /// <summary>What the step's answer gets: "" when everything sits clear.</summary>
    public static string Report(IReadOnlyList<(string View, List<string> Found)> views, int most = 25)
    {
        var all = views.SelectMany(v => v.Found.Select(f => (v.View, f))).ToList();
        if (all.Count == 0) return "";
        var lines = all.Take(most).Select(x => $"- {x.f} (view \"{x.View}\")");
        return $"Not clear: {all.Count} place(s) where what this step placed or moved overlaps something, measured the way the sheet check measures:\n" +
               string.Join("\n", lines) + (all.Count > most ? $"\n- and {all.Count - most} more" : "") +
               "\nMove each clear now (arrange_tags action=fix_overlaps for tags, or move it by code), then read it back, before you call this done.";
    }
}
