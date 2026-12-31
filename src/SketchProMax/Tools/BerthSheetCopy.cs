using Autodesk.Revit.DB;

namespace SketchProMax.Tools;

/// <summary>
/// The Revit side of copy_sheet_from_berth (bug 206): one finished berth's view and the same view of another berth, the
/// motion between them, the elements each shows (the model's own and those of linked models), and the work: view
/// settings, grid heads, then tags, dimensions, spot levels, text and detail lines on the matching elements.
/// </summary>
internal static class BerthSheetCopy
{
    public const double Mm = 1 / 304.8;

    /// <summary>An element a view shows, from this model or a linked one, with where it is in this model's coordinates.</summary>
    public sealed class Host
    {
        public required Element Element { get; init; }
        public RevitLinkInstance? Link { get; init; }
        public required string Kind { get; init; }
        public required string Type { get; init; }
        public required XYZ Centre { get; init; }
        public Line? GridLine { get; init; }
        public string Key => (Link?.Id.Value ?? 0) + ":" + Element.Id.Value;
        public Transform ToHost => Link?.GetTotalTransform() ?? Transform.Identity;
        public Reference Whole() => Link is null ? new Reference(Element) : new Reference(Element).CreateLinkReference(Link);
    }

    /// <summary>A source view and its target, with the motion between them and what each shows.</summary>
    public sealed class ViewPair
    {
        public required View Source { get; init; }
        public required View Target { get; init; }
        public Viewport? SourcePort { get; init; }
        public Viewport? TargetPort { get; init; }
        public required ViewFrame From { get; init; }
        public required ViewFrame To { get; init; }
        public Rigid2 Motion { get; set; } = Rigid2.Identity;
        public int Fitted { get; set; }
        public double FitRms { get; set; }
        /// <summary>How far the matched elements still are apart with the piece-by-piece fit (internal feet).</summary>
        public double LocalRms { get; set; } = double.MaxValue;
        public List<Host> SourceHosts { get; set; } = [];
        public List<Host> TargetHosts { get; set; } = [];
        public double Reach { get; set; } = 1500 * Mm;
        private readonly Dictionary<string, Host?> _matched = new(StringComparer.Ordinal);

        /// <summary>The matched element pairs (source frame, target frame) the motion was fitted to.</summary>
        public List<(double X, double Y)> PairFrom { get; set; } = [];
        public List<(double X, double Y)> PairTo { get; set; } = [];
        private readonly Dictionary<(long, long), (Rigid2 Motion, double Rms)> _local = new();

        /// <summary>
        /// The motion at a point of the source view: fitted to the nearest matched elements, so a curved part is followed
        /// piece by piece (one fit for the whole curved part was 175-433 mm off). The whole view's motion where too few are
        /// matched or the near fit is no better.
        /// </summary>
        public (Rigid2 Motion, double Rms) At((double X, double Y) p)
        {
            if (PairFrom.Count < 6) return (Motion, FitRms < 1e9 ? FitRms : 0);
            var cell = ((long)Math.Floor(p.X / (1000 * Mm)), (long)Math.Floor(p.Y / (1000 * Mm)));
            if (_local.TryGetValue(cell, out var known)) return known;
            var centre = ((cell.Item1 + 0.5) * 1000 * Mm, (cell.Item2 + 0.5) * 1000 * Mm);
            var fit = BerthSheetCopyMath.LocalFit(PairFrom, PairTo, centre);
            var whole = Motion.Rms(Near(centre), NearTo(centre));
            var result = fit is { } f && f.Rms < whole ? f : (Motion, whole);
            return _local[cell] = result;
        }

        private List<int> NearIdx((double X, double Y) at) => Enumerable.Range(0, PairFrom.Count)
            .OrderBy(i => (PairFrom[i].X - at.X) * (PairFrom[i].X - at.X) + (PairFrom[i].Y - at.Y) * (PairFrom[i].Y - at.Y)).Take(8).ToList();
        private List<(double X, double Y)> Near((double X, double Y) at) => NearIdx(at).Select(i => PairFrom[i]).ToList();
        private List<(double X, double Y)> NearTo((double X, double Y) at) => NearIdx(at).Select(i => PairTo[i]).ToList();

        /// <summary>How well the elements near a model point of the source view fit (internal feet).</summary>
        public double FitAt(XYZ p) => At(From.Local(p)).Rms;

        /// <summary>Where a point of the source view lands in the target view (in-plane motion; depth along the view kept).</summary>
        public XYZ Map(XYZ p)
        {
            var (x, y) = From.Local(p);
            var depth = (p - From.Origin).DotProduct(From.Normal);
            var (u, v) = At((x, y)).Motion.Apply((x, y));
            return To.Model(u, v) + To.Normal * depth;
        }

        public XYZ MapDirection(XYZ d) => Map(From.Origin + d) - Map(From.Origin);

        public (double X, double Y) InTarget(XYZ p) => To.Local(p);

        /// <summary>The target view's element standing for a source view's one; null when none is near enough.</summary>
        public Host? Match(Host s)
        {
            if (_matched.TryGetValue(s.Key, out var known)) return known;
            Host? best = null;
            if (s.GridLine is { } line)
            {
                var mid = Map(line.Evaluate(0.5, true));
                var dir = MapDirection(line.Direction).Normalize();
                double bd = double.MaxValue;
                foreach (var t in TargetHosts)
                {
                    if (t.GridLine is not { } tl || t.Kind != s.Kind) continue;
                    var td = new XYZ(tl.Direction.X, tl.Direction.Y, 0).Normalize();
                    if (Math.Abs(Math.Abs(td.DotProduct(new XYZ(dir.X, dir.Y, 0).Normalize())) - 1) > 1e-3) continue;
                    var d = Line.CreateUnbound(new XYZ(tl.Origin.X, tl.Origin.Y, 0), td).Distance(new XYZ(mid.X, mid.Y, 0));
                    if (d < bd && d <= Reach) { bd = d; best = t; }
                }
            }
            else
            {
                var p = InTarget(Map(s.Centre));
                var spots = TargetHosts.Select(t => new BerthSheetCopyMath.Spot(t.Kind, t.Type, InTarget(t.Centre).X, InTarget(t.Centre).Y)).ToList();
                var j = BerthSheetCopyMath.Nearest(spots, new BerthSheetCopyMath.Spot(s.Kind, s.Type, 0, 0), p, Reach);
                best = j >= 0 ? TargetHosts[j] : null;
            }
            _matched[s.Key] = best;
            return best;
        }

        public Host? SourceHost(Reference r) => Find(SourceHosts, r);
        public Host? TargetHost(Reference r) => Find(TargetHosts, r);

        private static Host? Find(List<Host> hosts, Reference r)
        {
            var linked = r.LinkedElementId != ElementId.InvalidElementId;
            foreach (var h in hosts)
                if (linked ? h.Link is not null && h.Link.Id == r.ElementId && h.Element.Id == r.LinkedElementId
                           : h.Link is null && h.Element.Id == r.ElementId) return h;
            return null;
        }
    }

    // ---- What a view shows ------------------------------------------------------------------------------------------

    private static readonly HashSet<BuiltInCategory> Matched =
    [
        BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_StructuralFoundation,
        BuiltInCategory.OST_Floors, BuiltInCategory.OST_Walls, BuiltInCategory.OST_GenericModel, BuiltInCategory.OST_SpecialityEquipment,
        BuiltInCategory.OST_MechanicalEquipment, BuiltInCategory.OST_Grids, BuiltInCategory.OST_Levels, BuiltInCategory.OST_Columns,
        BuiltInCategory.OST_StructConnections, BuiltInCategory.OST_Rebar, BuiltInCategory.OST_Railings, BuiltInCategory.OST_Stairs,
        BuiltInCategory.OST_Topography, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Ceilings, BuiltInCategory.OST_PlumbingFixtures,
    ];

    /// <summary>The elements a view shows that annotations can sit on: this model's and each visible linked model's.</summary>
    public static List<Host> Hosts(Document doc, View view)
    {
        var list = new List<Host>();
        void Add(Element e, RevitLinkInstance? link, Transform t)
        {
            if (e.Category is null || !Matched.Contains((BuiltInCategory)e.Category.Id.Value)) return;
            var type = e.Document.GetElement(e.GetTypeId())?.Name ?? "";
            var kind = e.Category.Id.Value.ToString();
            if (e is Grid g && g.Curve is Line gl)
            {
                var a = t.OfPoint(gl.GetEndPoint(0)); var b = t.OfPoint(gl.GetEndPoint(1));
                list.Add(new Host { Element = e, Link = link, Kind = kind, Type = "", Centre = (a + b) / 2, GridLine = Line.CreateBound(a, b) });
                return;
            }
            var bb = e.get_BoundingBox(null);
            if (bb is null) return;
            list.Add(new Host { Element = e, Link = link, Kind = kind, Type = type, Centre = t.OfPoint((bb.Min + bb.Max) / 2) });
        }
        foreach (var e in new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType().Where(e => !e.ViewSpecific))
            Add(e, null, Transform.Identity);
        // Only what the view really shows: an element whose middle is outside the crop (an elevation that sees the whole
        // quay, a dependent plan's parent extent) says nothing about where this view's elements are.
        var crop = Crop(view);
        if (crop.Count >= 3)
        {
            var f = ViewFrame.Of(view);
            var margin = 500 * Mm;
            list.RemoveAll(h => h.GridLine is null && !BerthSheetCopyMath.Inside(crop, f.Local(h.Centre), margin));
        }
        foreach (var link in new FilteredElementCollector(doc, view.Id).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
        {
            if (link.GetLinkDocument() is null) continue;
            var t = link.GetTotalTransform();
            try
            {
                foreach (var e in new FilteredElementCollector(doc, view.Id, link.Id).WhereElementIsNotElementType())
                    Add(e, link, t);
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException) { }
        }
        return list;
    }

    /// <summary>
    /// The source and target view as a pair, with the motion between them: plans by their crops (middle and longest
    /// side), sections and elevations by their own frames; then fitted to the elements both show.
    /// </summary>
    public static ViewPair Pair(Document doc, View source, View target, Viewport? sp, Viewport? tp, double reachMm)
    {
        var pair = new ViewPair { Source = source, Target = target, SourcePort = sp, TargetPort = tp, From = ViewFrame.Of(source), To = ViewFrame.Of(target), Reach = reachMm * Mm };
        if (source is ViewPlan && target is ViewPlan && Crop(source) is { Count: >= 3 } a && Crop(target) is { Count: >= 3 } b)
        {
            var fa = BerthSheetCopyMath.CropFrame(a);
            pair.Motion = BerthSheetCopyMath.CropToCrop(fa, BerthSheetCopyMath.CropFrame(b, fa.Angle));
        }
        pair.SourceHosts = Hosts(doc, source);
        pair.TargetHosts = Hosts(doc, target);
        // Fitted to the elements both show (grids left out: their middles say nothing about where along them).
        var from = pair.SourceHosts.Where(h => h.GridLine is null).Select(h => Spot(pair.From, h)).ToList();
        var to = pair.TargetHosts.Where(h => h.GridLine is null).Select(h => Spot(pair.To, h)).ToList();
        var (motion, n, rms) = BerthSheetCopyMath.Refine(pair.Motion, from, to, pair.Reach * 2);
        (pair.Motion, pair.Fitted, pair.FitRms) = (motion, n, rms);
        (pair.PairFrom, pair.PairTo) = BerthSheetCopyMath.PairsOf(motion, from, to, pair.Reach * 2);
        // How well the view fits piece by piece: each matched element through the motion at its own place.
        if (pair.PairFrom.Count > 0)
        {
            double sum = 0;
            for (var i = 0; i < pair.PairFrom.Count; i++)
            {
                var q = pair.At(pair.PairFrom[i]).Motion.Apply(pair.PairFrom[i]);
                sum += (q.X - pair.PairTo[i].X) * (q.X - pair.PairTo[i].X) + (q.Y - pair.PairTo[i].Y) * (q.Y - pair.PairTo[i].Y);
            }
            pair.LocalRms = Math.Sqrt(sum / pair.PairFrom.Count);
        }
        else pair.LocalRms = double.MaxValue;
        return pair;
    }

    private static BerthSheetCopyMath.Spot Spot(ViewFrame f, Host h)
    {
        var (x, y) = f.Local(h.Centre);
        return new(h.Kind, h.Type, x, y);
    }

    /// <summary>A view's crop outline in its frame's coordinates (plans: model x, y); empty when it has none.</summary>
    public static List<(double X, double Y)> Crop(View v)
    {
        if (!v.CropBoxActive) return [];
        var f = ViewFrame.Of(v);
        try
        {
            var shape = v.GetCropRegionShapeManager().GetCropShape();
            if (shape.Count > 0) return shape[0].Select(c => f.Local(c.GetEndPoint(0))).ToList();
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        var cb = v.CropBox;
        var t = cb.Transform;
        return new[] { new XYZ(cb.Min.X, cb.Min.Y, cb.Min.Z), new XYZ(cb.Max.X, cb.Min.Y, cb.Min.Z), new XYZ(cb.Max.X, cb.Max.Y, cb.Min.Z), new XYZ(cb.Min.X, cb.Max.Y, cb.Min.Z) }
            .Select(p => f.Local(t.OfPoint(p))).ToList();
    }

    // ---- References -------------------------------------------------------------------------------------------------

    /// <summary>
    /// The target view's reference standing for a source one: the matched element's same face or edge (found by its
    /// moved plane or line), else its reference with the element swapped in, else the whole element.
    /// </summary>
    public static Reference? MapReference(Document doc, ViewPair pair, Reference r, out Host? host)
    {
        host = null;
        var s = pair.SourceHost(r);
        if (s is null)
        {
            // Something both views show as it is (a level, a host grid both berths share).
            var e = doc.GetElement(r.ElementId);
            return e is Level ? r : null;
        }
        var t = pair.Match(s);
        if (t is null) return null;
        host = t;
        if (t.Key == s.Key) return r;
        if (t.Element is Grid || t.Element is Level) return t.Whole();
        if (r.ElementReferenceType == ElementReferenceType.REFERENCE_TYPE_NONE) return t.Whole();
        if (ByGeometry(doc, pair, r, s, t) is { } g) return g;
        return Swapped(doc, r, s, t);
    }

    private static Reference? Swapped(Document doc, Reference r, Host s, Host t)
    {
        try
        {
            var text = r.ConvertToStableRepresentation(doc);
            if (!text.Contains(s.Element.UniqueId) || (s.Link?.Id ?? ElementId.InvalidElementId) != (t.Link?.Id ?? ElementId.InvalidElementId)) return null;
            return Reference.ParseFromStableRepresentation(doc, text.Replace(s.Element.UniqueId, t.Element.UniqueId));
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException) { return null; }
    }

    private static Reference? ByGeometry(Document doc, ViewPair pair, Reference r, Host s, Host t)
    {
        GeometryObject? go;
        try { go = s.Element.GetGeometryObjectFromReference(s.Link is null ? r : r.CreateReferenceInLink()); }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException) { return null; }
        var sx = s.ToHost; var tx = t.ToHost; var back = tx.Inverse;
        foreach (var (geo, reference) in Pieces(t.Element))
        {
            if (go is PlanarFace pf && geo is PlanarFace q)
            {
                var n = pair.MapDirection(sx.OfVector(pf.FaceNormal)).Normalize();
                var o = pair.Map(sx.OfPoint(pf.Origin));
                var qn = tx.OfVector(q.FaceNormal).Normalize();
                if (qn.IsAlmostEqualTo(n, 1e-3) && Math.Abs(qn.DotProduct(tx.OfPoint(q.Origin) - o)) < 3 * Mm) return Linked(reference, t);
            }
            var sc = go is Edge se ? se.AsCurve() : go as Curve;
            var tc = geo is Edge te ? te.AsCurve() : geo as Curve;
            if (sc is Line sl && tc is Line tl)
            {
                var mid = pair.Map(sx.OfPoint(sl.Evaluate(0.5, true)));
                var dir = pair.MapDirection(sx.OfVector(sl.Direction)).Normalize();
                var tdir = tx.OfVector(tl.Direction).Normalize();
                if (Math.Abs(Math.Abs(tdir.DotProduct(dir)) - 1) < 1e-4 && Line.CreateUnbound(tx.OfPoint(tl.Origin), tdir).Distance(mid) < 3 * Mm) return Linked(reference, t);
            }
        }
        _ = back;
        return null;
    }

    private static Reference Linked(Reference r, Host t) => t.Link is null ? r : r.CreateLinkReference(t.Link);

    private static IEnumerable<(GeometryObject Geo, Reference Ref)> Pieces(Element e)
    {
        var list = new List<(GeometryObject, Reference)>();
        void Walk(GeometryElement? ge)
        {
            if (ge is null) return;
            foreach (var go in ge)
            {
                if (go is Solid s)
                {
                    foreach (Face f in s.Faces) if (f.Reference is { } fr) list.Add((f, fr));
                    foreach (Edge ed in s.Edges) if (ed.Reference is { } er) list.Add((ed, er));
                }
                else if (go is GeometryInstance gi) Walk(gi.GetInstanceGeometry());
                else if (go is Curve c && c.Reference is { } cr) list.Add((c, cr));
            }
        }
        try { Walk(e.get_Geometry(new Options { ComputeReferences = true, IncludeNonVisibleObjects = true, DetailLevel = ViewDetailLevel.Fine })); }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException) { }
        return list;
    }

    // ---- Annotations as compared ----------------------------------------------------------------------------------

    /// <summary>The annotations a view shows (its own and, in a dependent view, its primary view's within the crop).</summary>
    public static List<Element> Annotations(Document doc, View view) =>
        new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType()
            .Where(e => e is IndependentTag || e is Dimension || e is TextNote || e is DetailCurve)
            .Where(e => e is not Dimension d || d.Curve is Line || d is SpotDimension)
            .ToList();

    /// <summary>Where an annotation sits, for the crop test and the fit: a tag's head, a dimension's middle, a text's point, a line's middle.</summary>
    public static XYZ? Anchor(Element e) => e switch
    {
        IndependentTag t => t.TagHeadPosition,
        SpotDimension sp => sp.HasLeader ? sp.LeaderEndPosition : sp.Origin,
        Dimension d when d.Curve is Line l => (d.Segments.Size > 0 ? Average(d.Segments.Cast<DimensionSegment>().Select(x => x.Origin)) : d.Origin) ?? l.Origin,
        TextNote tn => tn.Coord,
        DetailCurve dc when dc.GeometryCurve is { IsBound: true } c => c.Evaluate(0.5, true),
        _ => null,
    };

    /// <summary>
    /// The annotations of a view that count (first real runs, 31 Dec 2026): what it shows inside its crop (40 mm on paper
    /// around it for tags and strings drawn beside it), not hidden, not invisible or reference lines. For the finished
    /// example also never what this tool made before (a dependent view also gives its parent's annotations, and those
    /// include what earlier runs made for other views).
    /// </summary>
    public static List<Element> Counted(Document doc, View view, bool example, out int left)
    {
        var all = Annotations(doc, view);
        var frame = ViewFrame.Of(view);
        var crop = Crop(view);
        var margin = 40 * Mm * Math.Max(1, view.Scale);
        var kept = new List<Element>();
        foreach (var e in all)
        {
            var at = Anchor(e);
            var style = e is DetailCurve dc ? dc.LineStyle?.Name ?? "" : "";
            bool hidden;
            try { hidden = e.IsHidden(view); } catch (Autodesk.Revit.Exceptions.ApplicationException) { hidden = false; }
            var c = new BerthSheetCopyMath.Candidate(new("", "", "", "", 0, 0), style, hidden,
                at is null || BerthSheetCopyMath.Inside(crop, frame.Local(at), margin), example && SheetCopyLedger.Made(doc, e.UniqueId));
            if (example ? BerthSheetCopyMath.Copyable(c) : BerthSheetCopyMath.Shown(c)) kept.Add(e);
        }
        left = all.Count - kept.Count;
        return kept;
    }

    /// <summary>
    /// One annotation for comparing, in the target view's frame: from the source view moved there (with its hosts
    /// matched), or one of the target view's own.
    /// </summary>
    public static BerthSheetCopyMath.Note? Note(Document doc, ViewPair pair, Element e, bool fromSource, BerthSheetCopyMath.Swap names)
    {
        XYZ Where(XYZ p) => fromSource ? pair.Map(p) : p;
        string On(IEnumerable<Reference> refs)
        {
            var keys = new List<string>();
            foreach (var r in refs)
            {
                var h = fromSource ? pair.SourceHost(r) is { } s ? pair.Match(s) : null : pair.TargetHost(r);
                keys.Add(h?.Key ?? (doc.GetElement(r.ElementId) is Level lv ? "level:" + lv.Id.Value : "?"));
            }
            return string.Join(",", keys.Distinct().OrderBy(k => k, StringComparer.Ordinal));
        }
        var type = doc.GetElement(e.GetTypeId())?.Name ?? "";
        switch (e)
        {
            case IndependentTag tag:
            {
                var (x, y) = pair.InTarget(Where(tag.TagHeadPosition));
                var refs = tag.GetTaggedReferences();
                return new("tag", type, On(refs), tag.TagText ?? "", x, y, e.Id.Value, $"{tag.TagOrientation} leader {tag.HasLeader}");
            }
            case SpotDimension spot:
            {
                var at = spot.HasLeader ? spot.LeaderEndPosition : spot.Origin;
                var (x, y) = pair.InTarget(Where(at));
                return new("spot", type, On(spot.References.Cast<Reference>()), "", x, y, e.Id.Value);
            }
            case Dimension dim when dim.Curve is Line line:
            {
                var mid = dim.Segments.Size > 0 ? Average(dim.Segments.Cast<DimensionSegment>().Select(s => s.Origin)) : dim.Origin;
                var (x, y) = pair.InTarget(Where(mid ?? line.Origin));
                return new("dimension", type, On(dim.References.Cast<Reference>()), "", x, y, e.Id.Value);
            }
            case TextNote text:
            {
                var (x, y) = pair.InTarget(Where(text.Coord));
                var words = fromSource ? names.Apply(text.Text ?? "") : text.Text ?? "";
                return new("text", type, "", words.Trim(), x, y, e.Id.Value);
            }
            case DetailCurve line when line.GeometryCurve is { IsBound: true } c:
            {
                var (x, y) = pair.InTarget(Where(c.Evaluate(0.5, true)));
                var (x0, y0) = pair.InTarget(Where(c.GetEndPoint(0)));
                var (x1, y1) = pair.InTarget(Where(c.GetEndPoint(1)));
                // A line is "on" its own ends (rounded to 10 mm), so the same line compares alike however it is drawn.
                string R(double v) => Math.Round(v / (10 * Mm)).ToString();
                var ends = new[] { R(x0) + "/" + R(y0), R(x1) + "/" + R(y1) }.OrderBy(s => s, StringComparer.Ordinal);
                return new("line", line.LineStyle?.Name ?? "", string.Join(" ", ends), "", x, y, e.Id.Value);
            }
        }
        return null;
    }

    private static XYZ? Average(IEnumerable<XYZ?> points)
    {
        var list = points.OfType<XYZ>().ToList();
        if (list.Count == 0) return null;
        return new XYZ(list.Average(p => p.X), list.Average(p => p.Y), list.Average(p => p.Z));
    }

    // ---- Making and moving -----------------------------------------------------------------------------------------

    /// <summary>Makes the source annotation again in the target view on the matched elements. Null on success, else why not.</summary>
    public static string? Make(Document doc, ViewPair pair, Element e, BerthSheetCopyMath.Swap names) => Make(doc, pair, e, names, out _);

    /// <summary>As <see cref="Make(Document, ViewPair, Element, BerthSheetCopyMath.Swap)"/>, with the annotation made.</summary>
    public static string? Make(Document doc, ViewPair pair, Element e, BerthSheetCopyMath.Swap names, out Element? madeElement)
    {
        madeElement = null;
        var v = pair.Target;
        switch (e)
        {
            case IndependentTag tag:
            {
                var refs = tag.GetTaggedReferences();
                if (refs.Count == 0) return "the tag is on nothing";
                var r = MapReference(doc, pair, refs[0], out var host);
                if (r is null || host is null) return "nothing in this berth's view stands for the tagged element";
                var whole = host.Whole();
                var made = IndependentTag.Create(doc, tag.GetTypeId(), v.Id, r.ElementReferenceType == ElementReferenceType.REFERENCE_TYPE_NONE ? whole : r,
                    tag.HasLeader, tag.TagOrientation, pair.Map(tag.TagHeadPosition));
                if (tag.HasLeader)
                {
                    made.LeaderEndCondition = tag.LeaderEndCondition;
                    var mr = made.GetTaggedReferences().First();
                    if (tag.LeaderEndCondition == LeaderEndCondition.Free) made.SetLeaderEnd(mr, pair.Map(tag.GetLeaderEnd(refs[0])));
                    if (tag.HasLeaderElbow(refs[0])) made.SetLeaderElbow(mr, pair.Map(tag.GetLeaderElbow(refs[0])));
                }
                made.TagHeadPosition = pair.Map(tag.TagHeadPosition);
                madeElement = made;
                return null;
            }
            case SpotDimension spot:
            {
                if (spot.References.Size == 0) return "the spot level is on nothing";
                var r = MapReference(doc, pair, spot.References.get_Item(0), out _);
                if (r is null) return "nothing in this berth's view stands for its element";
                var o = pair.Map(spot.Origin);
                var end = spot.HasLeader ? pair.Map(spot.LeaderEndPosition) : o;
                var bend = end;
                try { if (spot.HasLeader) bend = pair.Map(spot.LeaderShoulderPosition); } catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                var made = doc.Create.NewSpotElevation(v, r, o, bend, end, o, spot.HasLeader);
                made.ChangeTypeId(spot.GetTypeId());
                madeElement = made;
                return null;
            }
            case Dimension dim when dim.Curve is Line line:
            {
                var ra = new ReferenceArray();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (Reference r in dim.References)
                {
                    var m = MapReference(doc, pair, r, out _);
                    if (m is null) return "a measured element has nothing standing for it in this berth's view";
                    if (seen.Add(m.ConvertToStableRepresentation(doc))) ra.Append(m);
                }
                if (ra.Size < 2) return "fewer than two references";
                var p = pair.Map(line.Origin);
                var made = doc.Create.NewDimension(v, Line.CreateBound(p, p + pair.MapDirection(line.Direction).Normalize()), ra, dim.DimensionType);
                if (made is null) return "Revit made no dimension";
                if (dim.Segments.Size == 0) { made.Prefix = dim.Prefix; made.Suffix = dim.Suffix; made.Above = dim.Above; made.Below = dim.Below; }
                madeElement = made;
                return null;
            }
            case TextNote text:
            {
                var words = names.Apply(text.Text ?? "");
                madeElement = TextNote.Create(doc, v.Id, pair.Map(text.Coord), text.Width, words, text.GetTypeId());
                return null;
            }
            case DetailCurve line when line.GeometryCurve is { IsBound: true } c && c is Line:
            {
                var made = doc.Create.NewDetailCurve(v, Line.CreateBound(pair.Map(c.GetEndPoint(0)), pair.Map(c.GetEndPoint(1))));
                made.LineStyle = line.LineStyle;
                madeElement = made;
                return null;
            }
        }
        return "this kind of annotation isn't copied";
    }

    /// <summary>Moves a target annotation to where its source one sits, and turns a tag the way the source one is.</summary>
    public static string? Move(Document doc, ViewPair pair, Element source, Element target)
    {
        switch (source, target)
        {
            case (IndependentTag s, IndependentTag t):
                if (t.TagOrientation != s.TagOrientation) t.TagOrientation = s.TagOrientation;
                if (t.HasLeader != s.HasLeader) t.HasLeader = s.HasLeader;
                t.TagHeadPosition = pair.Map(s.TagHeadPosition);
                return null;
            case (Dimension s, Dimension t) when s is not SpotDimension && s.Curve is Line sl && t.Curve is Line tl:
            {
                // Only across the string: along it the references hold it.
                var want = pair.Map(sl.Origin);
                var dir = tl.Direction.Normalize();
                var off = want - tl.Origin;
                var across = off - dir * off.DotProduct(dir);
                if (across.GetLength() > 0.5 * Mm) ElementTransformUtils.MoveElement(doc, t.Id, across);
                return null;
            }
            case (TextNote s, TextNote t):
                t.Coord = pair.Map(s.Coord);
                return null;
            case (SpotDimension s, SpotDimension t):
            {
                var want = pair.Map(s.HasLeader ? s.LeaderEndPosition : s.Origin);
                var have = t.HasLeader ? t.LeaderEndPosition : t.Origin;
                if (t.HasLeader) t.LeaderEndPosition = want;
                else if ((want - have).GetLength() > 0.5 * Mm) ElementTransformUtils.MoveElement(doc, t.Id, want - have);
                return null;
            }
        }
        return null;
    }

    // ---- View settings and grid heads --------------------------------------------------------------------------------

    /// <summary>The source view's look on the target view: template, or scale, detail level, filters, categories and links; title; crop display; hidden elements.</summary>
    public static List<string> Settings(Document doc, ViewPair pair, BerthSheetCopyMath.Swap names)
    {
        var (s, t) = (pair.Source, pair.Target);
        var changed = new List<string>();
        if (s.ViewTemplateId != t.ViewTemplateId)
        {
            if (s.ViewTemplateId == ElementId.InvalidElementId) { t.ViewTemplateId = ElementId.InvalidElementId; changed.Add("view template taken off, as on the source"); }
            else if (t.IsValidViewTemplate(s.ViewTemplateId)) { t.ViewTemplateId = s.ViewTemplateId; changed.Add($"view template '{doc.GetElement(s.ViewTemplateId)?.Name}'"); }
        }
        bool Free(BuiltInParameter p) => t.ViewTemplateId == ElementId.InvalidElementId ||
            doc.GetElement(t.ViewTemplateId) is not View tpl || !tpl.GetTemplateParameterIds().Contains(new ElementId(p)) ||
            tpl.GetNonControlledTemplateParameterIds().Contains(new ElementId(p));
        void Try(string what, Action set) { try { set(); changed.Add(what); } catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException) { } }
        if (t.Scale != s.Scale && Free(BuiltInParameter.VIEW_SCALE_PULLDOWN_METRIC)) Try($"scale 1:{s.Scale}", () => t.Scale = s.Scale);
        if (t.DetailLevel != s.DetailLevel && Free(BuiltInParameter.VIEW_DETAIL_LEVEL)) Try($"detail level {s.DetailLevel}", () => t.DetailLevel = s.DetailLevel);
        if (t.DisplayStyle != s.DisplayStyle && Free(BuiltInParameter.MODEL_GRAPHICS_STYLE)) Try($"display {s.DisplayStyle}", () => t.DisplayStyle = s.DisplayStyle);
        if (t.CropBoxVisible != s.CropBoxVisible) Try(s.CropBoxVisible ? "crop shown" : "crop hidden", () => t.CropBoxVisible = s.CropBoxVisible);
        Copy(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE, "annotation crop");
        Copy(BuiltInParameter.VIEW_DESCRIPTION, "title on sheet", swap: true);
        void Copy(BuiltInParameter p, string what, bool swap = false)
        {
            var a = s.get_Parameter(p); var b = t.get_Parameter(p);
            if (a is null || b is null || b.IsReadOnly) return;
            if (a.StorageType == StorageType.String)
            {
                var want = swap ? names.Apply(a.AsString() ?? "") : a.AsString() ?? "";
                if ((b.AsString() ?? "") != want) Try($"{what} '{want}'", () => b.Set(want));
            }
            else if (a.StorageType == StorageType.Integer && a.AsInteger() != b.AsInteger()) Try(what + (a.AsInteger() != 0 ? " on" : " off"), () => b.Set(a.AsInteger()));
        }
        // Filters, categories and links, unless the template decides them.
        if (t.ViewTemplateId == ElementId.InvalidElementId)
        {
            foreach (var f in s.GetFilters())
            {
                var had = t.IsFilterApplied(f);
                try
                {
                    if (!had) t.AddFilter(f);
                    var o = s.GetFilterOverrides(f);
                    if (!had || Sig(t.GetFilterOverrides(f)) != Sig(o)) { t.SetFilterOverrides(f, o); changed.Add($"filter '{doc.GetElement(f)?.Name}' {(had ? "look" : "added")}"); }
                    if (t.GetFilterVisibility(f) != s.GetFilterVisibility(f)) { t.SetFilterVisibility(f, s.GetFilterVisibility(f)); changed.Add($"filter '{doc.GetElement(f)?.Name}' {(s.GetFilterVisibility(f) ? "shown" : "hidden")}"); }
                    if (t.GetIsFilterEnabled(f) != s.GetIsFilterEnabled(f)) t.SetIsFilterEnabled(f, s.GetIsFilterEnabled(f));
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            }
            foreach (var f in t.GetFilters().Where(f => !s.IsFilterApplied(f)).ToList())
                Try($"filter '{doc.GetElement(f)?.Name}' taken off (not on the source)", () => t.RemoveFilter(f));
            foreach (Category c in doc.Settings.Categories)
            {
                if (c.CategoryType is not (CategoryType.Model or CategoryType.Annotation)) continue;
                try
                {
                    if (t.CanCategoryBeHidden(c.Id) && t.GetCategoryHidden(c.Id) != s.GetCategoryHidden(c.Id))
                    { t.SetCategoryHidden(c.Id, s.GetCategoryHidden(c.Id)); changed.Add($"{c.Name} {(s.GetCategoryHidden(c.Id) ? "hidden" : "shown")}"); }
                    var o = s.GetCategoryOverrides(c.Id);
                    if (Sig(t.GetCategoryOverrides(c.Id)) != Sig(o)) { t.SetCategoryOverrides(c.Id, o); changed.Add($"{c.Name} look"); }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            }
        }
        foreach (var link in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
            foreach (var id in new[] { link.Id, link.GetTypeId() }.Distinct())
                Link(doc, s, t, id, link, names, changed);
        // Elements of this model hidden in the source view are hidden in the target too (their matches).
        var hide = new List<ElementId>();
        foreach (var h in pair.SourceHosts.Where(h => h.Link is null && h.Element.IsHidden(s)))
            if (pair.Match(h) is { Link: null } m && !m.Element.IsHidden(t) && m.Element.CanBeHidden(t)) hide.Add(m.Element.Id);
        foreach (var link in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
            if (link.IsHidden(s) && !link.IsHidden(t) && link.CanBeHidden(t)) hide.Add(link.Id);
        if (hide.Count > 0) Try($"{hide.Count} element(s) hidden as on the source", () => t.HideElements(hide));
        return changed;
    }

    private static void Link(Document doc, View s, View t, ElementId id, RevitLinkInstance link, BerthSheetCopyMath.Swap names, List<string> changed)
    {
        RevitLinkGraphicsSettings? a, b;
        try { a = s.GetLinkOverrides(id); b = t.GetLinkOverrides(id); }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return; }
        if (a is null) return;
        var linked = a.LinkedViewId;
        if (linked != ElementId.InvalidElementId && link.GetLinkDocument() is { } ld && ld.GetElement(linked) is View lv)
        {
            // The linked model's view of this berth: named like the source's with the berth swapped.
            var name = names.Apply(lv.Name);
            if (name != lv.Name && new FilteredElementCollector(ld).OfClass(typeof(View)).Cast<View>().FirstOrDefault(x => !x.IsTemplate && x.Name == name) is { } mine) linked = mine.Id;
        }
        if (b is not null && b.LinkVisibilityType == a.LinkVisibilityType && b.LinkedViewId == linked) return;
        try
        {
            a.LinkedViewId = linked;
            t.SetLinkOverrides(id, a);
            changed.Add($"link '{link.Name}' shown {a.LinkVisibilityType}" + (linked != ElementId.InvalidElementId ? $" with its view '{link.GetLinkDocument()?.GetElement(linked)?.Name}'" : ""));
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
    }

    private static string Sig(OverrideGraphicSettings o) => string.Join("|",
        o.ProjectionLineColor.IsValid ? $"{o.ProjectionLineColor.Red},{o.ProjectionLineColor.Green},{o.ProjectionLineColor.Blue}" : "-",
        o.ProjectionLineWeight, o.ProjectionLinePatternId.Value, o.CutLineWeight, o.CutLinePatternId.Value,
        o.CutLineColor.IsValid ? $"{o.CutLineColor.Red},{o.CutLineColor.Green},{o.CutLineColor.Blue}" : "-",
        o.SurfaceForegroundPatternId.Value, o.SurfaceForegroundPatternColor.IsValid ? $"{o.SurfaceForegroundPatternColor.Red},{o.SurfaceForegroundPatternColor.Green},{o.SurfaceForegroundPatternColor.Blue}" : "-",
        o.IsSurfaceForegroundPatternVisible, o.CutForegroundPatternId.Value,
        o.CutForegroundPatternColor.IsValid ? $"{o.CutForegroundPatternColor.Red},{o.CutForegroundPatternColor.Green},{o.CutForegroundPatternColor.Blue}" : "-",
        o.Transparency, o.Halftone, o.DetailLevel);

    /// <summary>Grid heads as on the source: each matched grid's heads shown or hidden end for end, 2D or 3D, and its drawn length.</summary>
    public static List<string> Grids(Document doc, ViewPair pair)
    {
        var changed = new List<string>();
        foreach (var sh in pair.SourceHosts.Where(h => h.Link is null && h.Element is Grid))
        {
            if (pair.Match(sh) is not { Link: null, Element: Grid tg } || sh.Element is not Grid sg) continue;
            try
            {
                var sc = sg.GetCurvesInView(DatumExtentType.ViewSpecific, pair.Source).FirstOrDefault() as Line;
                var tc = tg.GetCurvesInView(DatumExtentType.ViewSpecific, pair.Target).FirstOrDefault() as Line;
                if (sc is null || tc is null) continue;
                // Which target end stands for the source's End0.
                var m0 = pair.Map(sc.GetEndPoint(0));
                var same = Flat(tc.GetEndPoint(0)).DistanceTo(Flat(m0)) <= Flat(tc.GetEndPoint(1)).DistanceTo(Flat(m0));
                var ends = new[] { (DatumEnds.End0, same ? DatumEnds.End0 : DatumEnds.End1), (DatumEnds.End1, same ? DatumEnds.End1 : DatumEnds.End0) };
                foreach (var (se, te) in ends)
                {
                    var want = sg.IsBubbleVisibleInView(se, pair.Source);
                    if (tg.IsBubbleVisibleInView(te, pair.Target) != want)
                    {
                        if (want) tg.ShowBubbleInView(te, pair.Target); else tg.HideBubbleInView(te, pair.Target);
                        changed.Add($"grid {tg.Name} head {(want ? "shown" : "hidden")}");
                    }
                    var ext = sg.GetDatumExtentTypeInView(se, pair.Source);
                    if (tg.GetDatumExtentTypeInView(te, pair.Target) != ext) tg.SetDatumExtentType(te, pair.Target, ext);
                }
                // Its drawn length: the source's ends moved here, kept on the target grid's own line.
                var dir = tc.Direction.Normalize();
                var a = Along(tc, pair.Map(sc.GetEndPoint(same ? 0 : 1)), dir);
                var b = Along(tc, pair.Map(sc.GetEndPoint(same ? 1 : 0)), dir);
                if (a.DistanceTo(tc.GetEndPoint(0)) > 5 * Mm || b.DistanceTo(tc.GetEndPoint(1)) > 5 * Mm)
                {
                    tg.SetCurveInView(DatumExtentType.ViewSpecific, pair.Target, Line.CreateBound(a, b));
                    changed.Add($"grid {tg.Name} length");
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        }
        return changed;
    }

    private static XYZ Flat(XYZ p) => new(p.X, p.Y, 0);

    private static XYZ Along(Line on, XYZ p, XYZ dir)
    {
        var o = on.GetEndPoint(0);
        var flat = new XYZ(dir.X, dir.Y, 0);
        var t = (Flat(p) - Flat(o)).DotProduct(flat.IsZeroLength() ? dir : flat.Normalize());
        return o + dir * t;
    }

    /// <summary>The target viewport like the source one: type, title place and length, and its view's crop middle where the source's is on the sheet.</summary>
    public static List<string> Port(Document doc, ViewPair pair)
    {
        var changed = new List<string>();
        if (pair.SourcePort is not { } sp || pair.TargetPort is not { } tp) return changed;
        if (tp.GetTypeId() != sp.GetTypeId()) { tp.ChangeTypeId(sp.GetTypeId()); changed.Add($"viewport type '{doc.GetElement(sp.GetTypeId())?.Name}'"); }
        if ((tp.LabelOffset - sp.LabelOffset).GetLength() > 0.5 * Mm) { tp.LabelOffset = sp.LabelOffset; changed.Add("title position"); }
        if (Math.Abs(tp.LabelLineLength - sp.LabelLineLength) > 0.5 * Mm) { tp.LabelLineLength = sp.LabelLineLength; changed.Add("title line length"); }
        if (CropOnSheet(pair.Source, sp) is { } a && CropOnSheet(pair.Target, tp) is { } b)
        {
            var d = new XYZ(a.X - b.X, a.Y - b.Y, 0);
            if (d.GetLength() > 0.5 * Mm)
            {
                var o = tp.GetBoxOutline(); var e = sp.GetBoxOutline();
                var moved = (o.MinimumPoint.X + d.X, o.MinimumPoint.Y + d.Y, o.MaximumPoint.X + d.X, o.MaximumPoint.Y + d.Y);
                var example = (e.MinimumPoint.X, e.MinimumPoint.Y, e.MaximumPoint.X, e.MaximumPoint.Y);
                if (BerthSheetCopyMath.FitsWhere(moved, example, 25 * Mm)) { tp.SetBoxCenter(tp.GetBoxCenter() + d); changed.Add($"moved {d.GetLength() / Mm:0} mm on the sheet"); }
                else changed.Add($"not moved on the sheet: it is {(o.MaximumPoint.X - o.MinimumPoint.X) / Mm:0} x {(o.MaximumPoint.Y - o.MinimumPoint.Y) / Mm:0} mm against {(e.MaximumPoint.X - e.MinimumPoint.X) / Mm:0} x {(e.MaximumPoint.Y - e.MinimumPoint.Y) / Mm:0} mm on the finished sheet, so the same place would run past it (left for a look)");
            }
        }
        return changed;
    }

    private static XYZ? CropOnSheet(View v, Viewport vp)
    {
        try
        {
            var cb = v.CropBox;
            var middle = cb.Transform.OfPoint((cb.Min + cb.Max) / 2);
            var toProjection = v.GetModelToProjectionTransforms().FirstOrDefault()?.GetModelToProjectionTransform();
            if (toProjection is null) return null;
            return vp.GetProjectionToSheetTransform().OfPoint(toProjection.OfPoint(middle));
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
    }
}
