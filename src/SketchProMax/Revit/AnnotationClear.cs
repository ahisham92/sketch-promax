using Autodesk.Revit.DB;
using SketchProMax.Tools;

namespace SketchProMax.Revit;

/// <summary>
/// After a job step, on Revit's thread: whether the tags, dimensions and notes it placed or moved sit clear
/// (<see cref="AnnotationClearMath"/>, bug 205). Nothing is drawn: a view's annotations come by owner (ElementOwnerViewFilter),
/// match lines from their sketches. Bounded (views, elements, time) so it adds well under a second.
/// </summary>
internal static class AnnotationClear
{
    private const int MostViews = 6, MostMine = 300, MostMs = 1500;

    public static string Report(Document doc, IEnumerable<long> changed)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var mine = new List<Element>();
            foreach (var id in changed)
            {
                if (mine.Count >= MostMine) break;
                if (doc.GetElement(new ElementId(id)) is { } e && IsAnnotation(e) && e.OwnerViewId != ElementId.InvalidElementId) mine.Add(e);
            }
            if (mine.Count == 0) return "";
            List<Element>? matchlines = null;
            var views = new List<(string View, List<string> Found)>();
            foreach (var group in mine.GroupBy(e => e.OwnerViewId.Value).Take(MostViews))
            {
                if (clock.ElapsedMilliseconds > MostMs) break;
                if (doc.GetElement(new ElementId(group.Key)) is not View view || view is ViewSheet || view.IsTemplate) continue;
                XYZ right = view.RightDirection, up = view.UpDirection;
                // The same box the sheet check measures: a tag's without its leader, a plan's turned back to the view's axes;
                // a dimension's along its line only (its whole box takes in the witness lines down to what it measures).
                var paperMm = Math.Max(1, view.Scale) / 304.8; // one paper millimetre in feet in the model
                AnnotationClearMath.Box? BoxOf(Element e)
                {
                    try
                    {
                        if (e is Dimension { Curve: Line line } dim && e is not SpotDimension)
                        {
                            var dir = line.Direction;
                            var points = new List<XYZ>();
                            if (dim.Segments.Size > 0)
                                foreach (DimensionSegment seg in dim.Segments) { var half = (seg.Value ?? 0) / 2; points.Add(seg.Origin - dir * half); points.Add(seg.Origin + dir * half); }
                            else { var half = (dim.Value ?? 0) / 2; points.Add(dim.Origin - dir * half); points.Add(dim.Origin + dir * half); }
                            var band = 3.5 * paperMm;
                            var normal = view.ViewDirection.CrossProduct(dir).Normalize();
                            var all = points.SelectMany(p => new[] { p + normal * band, p - normal * band }).ToList();
                            return new AnnotationClearMath.Box(e.Id.Value, "dimension", all.Min(p => p.DotProduct(right)), all.Min(p => p.DotProduct(up)), all.Max(p => p.DotProduct(right)), all.Max(p => p.DotProduct(up)));
                        }
                        if (e.get_BoundingBox(view) is not { } bb) return null;
                        var middle = (bb.Min + bb.Max) / 2;
                        double w, h;
                        if (Math.Abs(right.Z) < 1e-6 && Math.Abs(up.Z) < 1e-6)
                            (w, h) = SubmissionFormat.Unturned(bb.Max.X - bb.Min.X, bb.Max.Y - bb.Min.Y, Math.Abs(right.X), Math.Abs(right.Y));
                        else
                        {
                            var c = (from x in new[] { bb.Min.X, bb.Max.X } from y in new[] { bb.Min.Y, bb.Max.Y } from z in new[] { bb.Min.Z, bb.Max.Z } select new XYZ(x, y, z)).ToList();
                            w = c.Max(p => p.DotProduct(right)) - c.Min(p => p.DotProduct(right));
                            h = c.Max(p => p.DotProduct(up)) - c.Min(p => p.DotProduct(up));
                        }
                        double u0 = middle.DotProduct(right) - w / 2, u1 = middle.DotProduct(right) + w / 2, v0 = middle.DotProduct(up) - h / 2, v1 = middle.DotProduct(up) + h / 2;
                        if (e is IndependentTag { HasLeader: true } tag)
                            try { (u0, v0, u1, v1) = SubmissionFormat.WithoutLeader(u0, v0, u1, v1, tag.TagHeadPosition.DotProduct(right), tag.TagHeadPosition.DotProduct(up)); }
                            catch (Autodesk.Revit.Exceptions.ApplicationException) { /* its whole box */ }
                        return new AnnotationClearMath.Box(e.Id.Value, Kind(e), u0, v0, u1, v1);
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
                }
                var own = group.Select(BoxOf).OfType<AnnotationClearMath.Box>().ToList();
                var others = new FilteredElementCollector(doc).WherePasses(new ElementOwnerViewFilter(view.Id))
                    .WherePasses(new ElementMulticlassFilter([typeof(IndependentTag), typeof(Dimension), typeof(TextNote)]))
                    .Take(3000).Select(BoxOf).OfType<AnnotationClearMath.Box>().ToList();
                var lines = new List<(long, double, double, double, double)>();
                if (view is ViewPlan)
                {
                    matchlines ??= new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Matchline).WhereElementIsNotElementType().ToList();
                    foreach (var ml in matchlines)
                    {
                        if (ml.IsHidden(view) || TrimMatchlinesTool.SketchOf(doc, ml) is not { } sketch) continue;
                        foreach (CurveArray arr in sketch.Profile)
                            foreach (Curve curve in arr)
                            {
                                var pts = curve.Tessellate();
                                for (var i = 1; i < pts.Count; i++)
                                    lines.Add((ml.Id.Value, pts[i - 1].DotProduct(right), pts[i - 1].DotProduct(up), pts[i].DotProduct(right), pts[i].DotProduct(up)));
                            }
                    }
                }
                AnnotationClearMath.Box? crop = null;
                if (view.CropBoxActive && view.CropBox is { } box)
                {
                    var t = box.Transform;
                    var c = (from x in new[] { box.Min.X, box.Max.X } from y in new[] { box.Min.Y, box.Max.Y } select t.OfPoint(new XYZ(x, y, 0))).ToList();
                    crop = new AnnotationClearMath.Box(0, "crop", c.Min(p => p.DotProduct(right)), c.Min(p => p.DotProduct(up)), c.Max(p => p.DotProduct(right)), c.Max(p => p.DotProduct(up)));
                }
                var found = AnnotationClearMath.Find(own, others, lines, crop);
                if (found.Count > 0) views.Add((view.Name, found));
            }
            var text = AnnotationClearMath.Report(views);
            if (text.Length > 0) ActivityLog.Note("annotations_not_clear", $"{views.Sum(v => v.Found.Count)} place(s) in {views.Count} view(s), measured in {clock.ElapsedMilliseconds} ms");
            return text;
        }
        catch (Exception) { return ""; }
    }

    private static bool IsAnnotation(Element e) => e is IndependentTag or Dimension or TextNote;

    private static string Kind(Element e) => e switch
    {
        IndependentTag => "tag",
        SpotDimension => "spot",
        Dimension => "dimension",
        TextNote => "note",
        _ => "element",
    };
}
