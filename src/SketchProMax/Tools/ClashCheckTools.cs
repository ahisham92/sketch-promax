using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;
using SketchProMax.Revit;

namespace SketchProMax.Tools;

/// <summary>An element from this model or a link, with its box in this model's coordinates.</summary>
internal sealed class Placed(Element element, Transform transform, string source, bool inHost)
{
    public Element Element { get; } = element;
    public Transform Transform { get; } = transform;
    public string Source { get; } = source;
    public bool InHost { get; } = inHost;
    public XYZ Min = XYZ.Zero, Max = XYZ.Zero;
    private List<Solid>? _solids;

    /// <summary>The unattached voids of a void family instance, rebuilt as positive solids (Revit returns no void geometry).</summary>
    public bool IsVoid { get; private set; }
    private List<Solid>? _voidSolids;

    /// <summary>Solids with negative volume Revit returned (void or inside-out geometry), left out of the boolean checks.</summary>
    public int NegativeSolids { get; private set; }

    public string Key => $"{Source}:{Element.Id.Value}" + (IsVoid ? "#void" : "");

    /// <summary>find_clashes' where filter: the parameter's text (null until read), and whether it matches (null: the element has no such value).</summary>
    public string? Value;
    public bool? Match;

    /// <summary>A second entry for a void family instance whose voids were rebuilt as positive solids (model coordinates).</summary>
    public static Placed ForVoid(Placed of, List<Solid> solids)
    {
        var p = new Placed(of.Element, Transform.Identity, of.Source, of.InHost) { IsVoid = true, _voidSolids = solids };
        double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
        foreach (var s in solids)
        {
            var bb = s.GetBoundingBox();
            foreach (var c in new[] { bb.Min, bb.Max, new XYZ(bb.Min.X, bb.Max.Y, bb.Min.Z), new XYZ(bb.Max.X, bb.Min.Y, bb.Max.Z) })
            {
                var w = bb.Transform.OfPoint(c);
                x0 = Math.Min(x0, w.X); y0 = Math.Min(y0, w.Y); z0 = Math.Min(z0, w.Z);
                x1 = Math.Max(x1, w.X); y1 = Math.Max(y1, w.Y); z1 = Math.Max(z1, w.Z);
            }
        }
        p.Min = new XYZ(x0, y0, z0); p.Max = new XYZ(x1, y1, z1);
        return p;
    }

    /// <summary>Drops the cached solids (for elements that won't be compared again).</summary>
    public void Release() { if (!IsVoid) _solids = null; }

    public List<Solid> Solids()
    {
        if (IsVoid) return _voidSolids!;
        if (_solids != null) return _solids;
        _solids = [];
        Collect(Element.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine }));
        if (!Transform.IsIdentity) _solids = _solids.Select(s => SolidUtils.CreateTransformed(s, Transform)).ToList();
        return _solids;

        void Collect(GeometryElement? g)
        {
            if (g is null) return;
            foreach (var o in g)
                if (o is GeometryInstance gi) Collect(gi.GetInstanceGeometry());
                else if (o is Solid { Volume: > 1e-6 } s) _solids!.Add(s);
                // A negative volume is void (or inside-out) geometry: intersecting it gives nonsense such as whole-floor volumes.
                else if (o is Solid { Volume: < -1e-6 }) NegativeSolids++;
        }
    }

    public string Describe() => (IsVoid ? "void of " : "") + $"{Element.Category?.Name} {Element.Id.Value}" + (InHost ? "" : $" in {Source}") +
                                (Element is FamilyInstance fi ? $" ({fi.Symbol.FamilyName}: {fi.Symbol.Name})" : Element.Name is { Length: > 0 } n ? $" ({n})" : "");
}

internal static class Sources
{
    /// <summary>Elements of these categories in this model ('model') or in the link named.</summary>
    public static List<Placed> Collect(Document doc, string source, IList<string> categories)
    {
        Document from = doc; var tr = Transform.Identity; var name = "model"; var inHost = true;
        if (!string.Equals(source, "model", StringComparison.OrdinalIgnoreCase) && !string.Equals(source, "host", StringComparison.OrdinalIgnoreCase))
        {
            var links = new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>().ToList();
            var link = LinkMatch.Find(doc, links, source);
            from = LinkMatch.Require(doc, link);
            tr = link.GetTotalTransform();
            name = link.Name; inHost = false;
        }
        if (categories.Count == 0) throw new ArgumentException("Give the categories to check, e.g. ['Structural Framing', 'Ducts'].");
        var all = categories.Contains(ClashMath.All, StringComparer.OrdinalIgnoreCase);
        var collector = new FilteredElementCollector(from).WhereElementIsNotElementType();
        if (!all)
            collector = collector.WherePasses(new LogicalOrFilter(categories.Select(c => (ElementFilter)new ElementCategoryFilter(RevitHelpers.ParseCategory(doc, c))).ToList()));
        else collector = collector.WhereElementIsViewIndependent();
        var list = new List<Placed>();
        foreach (var e in collector)
        {
            if (all && !Checkable(e)) continue;
            // A void-only family (a cutting void) has no box of its own: the elements it cuts stand in, so its rebuilt void
            // still takes part.
            if ((e.get_BoundingBox(null) ?? CutBox(from, e)) is not { } bb) continue;
            var p = new Placed(e, tr, name, inHost);
            if (tr.IsIdentity) { p.Min = bb.Min; p.Max = bb.Max; }
            else
            {
                var corners = new[] { bb.Min, bb.Max, new XYZ(bb.Min.X, bb.Max.Y, bb.Min.Z), new XYZ(bb.Max.X, bb.Min.Y, bb.Min.Z),
                    new XYZ(bb.Min.X, bb.Min.Y, bb.Max.Z), new XYZ(bb.Max.X, bb.Max.Y, bb.Min.Z), new XYZ(bb.Min.X, bb.Max.Y, bb.Max.Z), new XYZ(bb.Max.X, bb.Min.Y, bb.Max.Z) }
                    .Select(tr.OfPoint).ToList();
                p.Min = new XYZ(corners.Min(c => c.X), corners.Min(c => c.Y), corners.Min(c => c.Z));
                p.Max = new XYZ(corners.Max(c => c.X), corners.Max(c => c.Y), corners.Max(c => c.Z));
            }
            list.Add(p);
        }
        return list;
    }

    /// <summary>Categories 'all' leaves out: spaces, annotation-like and system elements, rebar, sites and imports.</summary>
    private static readonly HashSet<BuiltInCategory> NotPhysical =
    [
        BuiltInCategory.OST_Rooms, BuiltInCategory.OST_Areas, BuiltInCategory.OST_MEPSpaces, BuiltInCategory.OST_HVAC_Zones,
        BuiltInCategory.OST_Lines, BuiltInCategory.OST_Cameras, BuiltInCategory.OST_Levels, BuiltInCategory.OST_Grids,
        BuiltInCategory.OST_RvtLinks, BuiltInCategory.OST_SectionBox, BuiltInCategory.OST_VolumeOfInterest, BuiltInCategory.OST_Viewers,
        BuiltInCategory.OST_Mass, BuiltInCategory.OST_Topography, BuiltInCategory.OST_Toposolid, BuiltInCategory.OST_SiteProperty,
        BuiltInCategory.OST_PointClouds, BuiltInCategory.OST_PipingSystem, BuiltInCategory.OST_DuctSystem, BuiltInCategory.OST_ElectricalCircuit,
        BuiltInCategory.OST_CableTrayRun, BuiltInCategory.OST_ConduitRun, BuiltInCategory.OST_Rebar, BuiltInCategory.OST_AreaRein,
        BuiltInCategory.OST_PathRein, BuiltInCategory.OST_FabricAreas, BuiltInCategory.OST_FabricReinforcement, BuiltInCategory.OST_Coupler,
        BuiltInCategory.OST_IOSModelGroups, BuiltInCategory.OST_Assemblies, BuiltInCategory.OST_ProjectBasePoint, BuiltInCategory.OST_SharedBasePoint,
    ];

    private static bool Checkable(Element e) =>
        e.Category is { CategoryType: CategoryType.Model } c && !NotPhysical.Contains((BuiltInCategory)c.Id.Value) && e is not ImportInstance && e is not Group;

    private static BoundingBoxXYZ? CutBox(Document doc, Element e)
    {
        if (e is not FamilyInstance fi || !InstanceVoidCutUtils.IsVoidInstanceCuttingElement(fi)) return null;
        var boxes = InstanceVoidCutUtils.GetElementsBeingCut(fi).Select(id => doc.GetElement(id)?.get_BoundingBox(null)).OfType<BoundingBoxXYZ>().ToList();
        if (boxes.Count == 0) return null;
        return new BoundingBoxXYZ
        {
            Min = new XYZ(boxes.Min(b => b.Min.X), boxes.Min(b => b.Min.Y), boxes.Min(b => b.Min.Z)),
            Max = new XYZ(boxes.Max(b => b.Max.X), boxes.Max(b => b.Max.Y), boxes.Max(b => b.Max.Z)),
        };
    }
}

/// <summary>A plan grid over boxes, queried by box.</summary>
internal sealed class BoxIndex<T>(double cell) where T : class
{
    private readonly Dictionary<(long, long), List<(T item, XYZ min, XYZ max)>> _cells = new();
    private readonly List<(T item, XYZ min, XYZ max)> _big = [];

    public void Add(T item, XYZ min, XYZ max)
    {
        // Huge boxes (toposolids, stray far-off geometry) would fill millions of cells; keep them aside and always test them.
        if ((Math.Floor(max.X / cell) - Math.Floor(min.X / cell) + 1) * (Math.Floor(max.Y / cell) - Math.Floor(min.Y / cell) + 1) > 2500) { _big.Add((item, min, max)); return; }
        for (var x = (long)Math.Floor(min.X / cell); x <= (long)Math.Floor(max.X / cell); x++)
            for (var y = (long)Math.Floor(min.Y / cell); y <= (long)Math.Floor(max.Y / cell); y++)
            {
                if (!_cells.TryGetValue((x, y), out var list)) _cells[(x, y)] = list = [];
                list.Add((item, min, max));
            }
    }

    public IEnumerable<T> Overlapping(XYZ min, XYZ max, double tol)
    {
        var seen = new HashSet<T>();
        foreach (var (item, a, b) in _big)
            if (a.X <= max.X + tol && b.X >= min.X - tol && a.Y <= max.Y + tol && b.Y >= min.Y - tol && a.Z <= max.Z + tol && b.Z >= min.Z - tol && seen.Add(item))
                yield return item;
        for (var x = (long)Math.Floor((min.X - tol) / cell); x <= (long)Math.Floor((max.X + tol) / cell); x++)
            for (var y = (long)Math.Floor((min.Y - tol) / cell); y <= (long)Math.Floor((max.Y + tol) / cell); y++)
            {
                if (!_cells.TryGetValue((x, y), out var list)) continue;
                foreach (var (item, a, b) in list)
                    if (a.X <= max.X + tol && b.X >= min.X - tol && a.Y <= max.Y + tol && b.Y >= min.Y - tol && a.Z <= max.Z + tol && b.Z >= min.Z - tol
                        && seen.Add(item))
                        yield return item;
            }
    }
}

public sealed class FindClashesTool : IRevitTool
{
    public string Name => "find_clashes";
    public string Description =>
        "Clash detection between two sets of elements, each from this model and/or one or more linked models (other trades, " +
        "or one link against another), or inside one set: hard clashes from real solid overlap, or clearance clashes within " +
        "a distance. Several checks in one run with 'checks' (e.g. structure against itself, structure against my pipes, " +
        "the EL and TL links against my structure and pipes), each its own sheet of one Excel file. Limit a run to part of " +
        "the model with 'where' (a parameter's values, e.g. Berth Number 3 and 4; link and pipe elements without that " +
        "parameter count only inside the area of the matching ones) and/or a scope box. By-design pairs are left out and " +
        "listed: a pile in its own casing (paired by Column Location Mark), a pile through blinding, a pile head embedded in its slab, and floors standing for dredge levels. Skips elements " +
        "hosted in or joined to each other. Writes ONE .xlsx sheet with a row per real clash (a pipe through " +
        "several slab pieces is one row): check, problem, element and what it clashes with (category, family/type, id, mark), " +
        "level, the 'where' parameter, and for a pipe, conduit, duct or manhole through a slab or wall " +
        "whether that element has an opening for it: no opening, an opening void near that doesn't cut it, or the item " +
        "running outside the opening), and with bcf one or more BCF files holding every clash. Every " +
        "run gets its own file names. Void families are checked with their voids rebuilt; in-place families whose geometry " +
        "Revit doesn't expose are listed as not checkable.";
    public string PropertiesJson => """
    {
      "set_a": {"type": "object", "properties": {
        "source": {"type": "string", "description": "'model' (default) or a link name."},
        "sources": {"type": "array", "items": {"type": "string"}, "description": "Several at once, e.g. ['EL', 'TL'] or ['model', 'EL']."},
        "categories": {"type": "array", "items": {"type": "string"}, "description": "Category names, or the groups 'structure' (foundations/piles, columns, framing, floors, walls), 'pipes' (pipes, fittings, accessories, flex pipes) or 'all' (every model category; the default for a link)."}}},
      "set_b": {"type": "object", "properties": {"source": {"type": "string"}, "sources": {"type": "array", "items": {"type": "string"}}, "categories": {"type": "array", "items": {"type": "string"}}}, "description": "Default: same as set_a (clashes inside one set)."},
      "checks": {"type": "array", "items": {"type": "object", "properties": {"name": {"type": "string"}, "set_a": {"type": "object"}, "set_b": {"type": "object"}}, "required": ["set_a"]}, "description": "Several checks in one run instead of set_a/set_b; each gets its own sheet (and BCF). The other options apply to all."},
      "where": {"type": "object", "properties": {"parameter": {"type": "string"}, "values": {"type": "array", "items": {"type": "string"}}}, "required": ["parameter", "values"], "description": "Only elements whose parameter (instance or type) has one of these values, e.g. {parameter: 'Berth Number', values: ['3', '4']} ('09' = '9' = 'Berth 9'). Elements without the parameter (links, pipes) are kept where they meet the plan area of the matching elements, and their clashes count only inside it."},
      "scope_box": {"type": "string", "description": "Only elements and clashes inside this scope box (by name), in plan."},
      "by_design": {"type": "array", "items": {"type": "string", "enum": ["pile_casing", "pile_blinding", "pile_embed", "dredge_level", "opening_tight"]}, "description": "Pairs left out as by design and listed on the 'By design' sheet: pile in its own casing, pile through blinding, pile head up to pile_embed into the slab above, anything against a dredge/seabed level floor, a pipe/conduit/duct in its slab opening with a tight fit (under opening_fit). Default all; [] reports them as clashes."},
      "opening_fit": {"type": "number", "description": "A service beside an opening that cuts the slab, running less than this into concrete, is a tight fit (project units, default 50 mm)."},
      "pile_embed": {"type": "number", "description": "How far a pile head goes into its slab by design, project units (default 100 mm)."},
      "pair_parameter": {"type": "string", "description": "The parameter pairing a pile with its own casing (default 'Column Location Mark')."},
      "clearance": {"type": "number", "description": "Also report elements closer than this (by bounding box), project units. Default 0 = hard clashes only."},
      "min_overlap": {"type": "number", "description": "Ignore overlaps thinner than this, project units (default 10 mm)."},
      "level": {"type": "string", "description": "Only elements whose box spans this level's height band (this level up to the next)."},
      "limit": {"type": "integer", "description": "Max clashes per check (default 20000)."},
      "bcf": {"type": "boolean", "description": "Also write BCF files with one issue per clash: every clash, split in files of bcf_per_file."},
      "bcf_per_file": {"type": "integer", "description": "Issues per BCF file (default 500)."},
      "csv": {"type": "boolean", "description": "Also write a CSV per check (the .xlsx is always written)."},
      "folder": {"type": "string"},
      "voids": {"type": "string", "enum": ["rebuild", "skip"], "description": "Void family instances (unattached voids): 'rebuild' (default) rebuilds their voids as solids from the family and reports elements running into a void that doesn't cut them (kind 'void'); 'skip' leaves voids out. In-place voids can't be read and are listed as not checkable."}
    }
    """;
    public string[] Required => [];
    public bool ModifiesModel => false;

    private sealed record Spec(string Name, List<string> SourcesA, List<string> CatsA, List<string> SourcesB, List<string> CatsB, bool Same);

    private static (List<string> sources, List<string> cats) ReadSet(JsonElement e)
    {
        var sources = new List<string>();
        if (e.TryGetProperty("sources", out var ss) && ss.ValueKind == JsonValueKind.Array) sources.AddRange(ss.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Trim().Length > 0));
        if (e.TryGetProperty("source", out var s) && s.GetString() is { Length: > 0 } one && !sources.Contains(one, StringComparer.OrdinalIgnoreCase)) sources.Add(one);
        if (sources.Count == 0) sources.Add("model");
        var cats = e.TryGetProperty("categories", out var c) && c.ValueKind == JsonValueKind.Array ? c.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [];
        if (cats.Count == 0 && sources.All(IsHost))
            throw new ArgumentException("Give the categories to check in this model, e.g. ['structure'], ['pipes'] or ['Structural Framing', 'Ducts'].");
        return (sources, ClashMath.Expand(cats));
    }

    private static bool IsHost(string source) =>
        string.Equals(source, "model", StringComparison.OrdinalIgnoreCase) || string.Equals(source, "host", StringComparison.OrdinalIgnoreCase);

    private static Spec ReadSpec(JsonElement a, JsonElement? b, string name)
    {
        var (sa, ca) = ReadSet(a);
        var (sb, cb) = b is { } bb ? ReadSet(bb) : (sa, ca);
        var same = sa.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).SequenceEqual(sb.OrderBy(x => x, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase)
                   && ca.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).SequenceEqual(cb.OrderBy(x => x, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        return new Spec(name, sa, ca, sb, cb, same);
    }

    private static string Describe(List<string> sources, List<string> cats) =>
        string.Join(" + ", sources.Select(s => IsHost(s) ? "this model" : s)) + " (" + (cats.SequenceEqual([ClashMath.All]) ? "all categories" : string.Join(", ", cats)) + ")";

    /// <summary>A parameter's text on the element or its type ("" when neither has it filled).</summary>
    internal static string? ParamText(Element e, string name)
    {
        var p = e.LookupParameter(name) ?? (e.Document.GetElement(e.GetTypeId()) is { } t ? t.LookupParameter(name) : null);
        if (p is null) return null;
        return (p.StorageType == StorageType.String ? p.AsString() : p.AsValueString()) ?? "";
    }

    private static readonly BuiltInParameter[] LevelParams =
    [
        BuiltInParameter.FAMILY_LEVEL_PARAM, BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM, BuiltInParameter.SCHEDULE_LEVEL_PARAM,
        BuiltInParameter.FAMILY_BASE_LEVEL_PARAM, BuiltInParameter.RBS_START_LEVEL_PARAM, BuiltInParameter.LEVEL_PARAM,
    ];

    internal static string LevelName(Element e)
    {
        var id = e.LevelId;
        if (id is null || id == ElementId.InvalidElementId)
            id = LevelParams.Select(bip => e.get_Parameter(bip)?.AsElementId()).FirstOrDefault(x => x is not null && x != ElementId.InvalidElementId);
        return id is null ? "" : e.Document.GetElement(id)?.Name ?? "";
    }

    private static (string family, string type, long typeId) TypeOf(Element e)
    {
        if (e is FamilyInstance fi) return (fi.Symbol.FamilyName, fi.Symbol.Name, fi.Symbol.Id.Value);
        var t = e.Document.GetElement(e.GetTypeId()) as ElementType;
        return (t?.FamilyName ?? "", t?.Name ?? e.Name ?? "", t?.Id.Value ?? -1);
    }

    public ToolResult Execute(UIApplication app, ToolArgs args)
    {
        var doc = app.ActiveUIDocument.Document;
        var specs = new List<Spec>();
        if (args.Has("checks"))
        {
            var k = 0;
            foreach (var c in args.Array("checks"))
            {
                k++;
                if (!c.TryGetProperty("set_a", out var ca)) throw new ArgumentException($"Check {k} has no set_a.");
                var name = c.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } nn ? nn : $"Check {k}";
                specs.Add(ReadSpec(ca, c.TryGetProperty("set_b", out var cb) ? cb : null, name));
            }
            if (specs.Count == 0) throw new ArgumentException("checks is empty.");
        }
        else if (args.Has("set_a")) specs.Add(ReadSpec(args.Raw["set_a"], args.Has("set_b") ? args.Raw["set_b"] : null, "Clashes"));
        else throw new ArgumentException("Give set_a (and set_b), or checks.");
        // Sheet names must differ: "Check 1" twice gets "Check 1 2".
        var names = OfficeXlsx.SheetNames(specs.Select(s => new OfficeXlsx.Sheet(s.Name, "", [], [], [], [], false)));
        specs = specs.Select((s, i) => s with { Name = names[i] }).ToList();

        var clearance = args.OptDouble("clearance") is { } cl ? RevitHelpers.ToInternal(doc, cl) : 0;
        var minOverlap = args.OptDouble("min_overlap") is { } mo ? RevitHelpers.ToInternal(doc, mo) : 10 / 304.8;
        var limit = (int)(args.OptLong("limit") ?? 20000);
        if (limit < 1) throw new ArgumentException("limit must be at least 1.");
        var rules = args.Has("by_design") ? args.StringList("by_design") : ClashMath.ByDesignRules.ToList();
        foreach (var r in rules)
            if (!ClashMath.ByDesignRules.Contains(r)) throw new ArgumentException($"by_design '{r}' is not one of: {string.Join(", ", ClashMath.ByDesignRules)}.");
        var pairParameter = args.OptString("pair_parameter") ?? "Column Location Mark";
        var openingFit = args.OptDouble("opening_fit") is { } of ? RevitHelpers.ToInternal(doc, of) : 50 / 304.8;
        var embed = args.OptDouble("pile_embed") is { } pe ? RevitHelpers.ToInternal(doc, pe) : 100 / 304.8;

        // Elements of each source and category, read once for all checks (and their solids kept between checks).
        var cache = new Dictionary<string, List<Placed>>(StringComparer.OrdinalIgnoreCase);
        List<Placed> Collect(List<string> sources, List<string> cats)
        {
            var list = new List<Placed>();
            foreach (var s in sources)
                foreach (var c in cats)
                {
                    var key = (IsHost(s) ? "model" : s) + "|" + c;
                    if (!cache.TryGetValue(key, out var got)) cache[key] = got = Sources.Collect(doc, s, [c]);
                    list.AddRange(got);
                }
            return list.Distinct().ToList();
        }
        var sets = specs.Select(s => (a: Collect(s.SourcesA, s.CatsA), b: s.Same ? null : Collect(s.SourcesB, s.CatsB))).ToList();
        var everything = cache.Values.SelectMany(x => x).Distinct().ToList();

        // Level band.
        Func<Placed, bool> inLevel = _ => true;
        if (args.OptString("level") is { } levelName)
        {
            var level = RevitHelpers.FindLevel(doc, levelName);
            var above = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().Where(l => l.ProjectElevation > level.ProjectElevation + 0.1)
                .Select(l => l.ProjectElevation).DefaultIfEmpty(level.ProjectElevation + 30).Min();
            inLevel = p => p.Max.Z > level.ProjectElevation && p.Min.Z < above;
        }

        // Scope box (plan).
        (double x0, double y0, double x1, double y1)? scope = null;
        if (args.OptString("scope_box") is { } scopeName)
        {
            var boxes = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_VolumeOfInterest).WhereElementIsNotElementType().ToList();
            var sbx = boxes.FirstOrDefault(b => string.Equals(b.Name, scopeName, StringComparison.OrdinalIgnoreCase))
                      ?? throw new ArgumentException($"No scope box is called '{scopeName}'." + (boxes.Count > 0 ? " Scope boxes: " + string.Join(", ", boxes.Select(b => b.Name).OrderBy(n => n).Take(20)) + "." : " This model has none."));
            var bb = sbx.get_BoundingBox(null);
            scope = (bb.Min.X, bb.Min.Y, bb.Max.X, bb.Max.Y);
        }
        bool InScope(Placed p) => scope is not { } s || p.Max.X >= s.x0 && p.Min.X <= s.x1 && p.Max.Y >= s.y0 && p.Min.Y <= s.y1;

        // Parameter filter: elements with the parameter must match; the rest count only inside the matching ones' plan area.
        string whereParameter = "";
        var areas = new List<(double x0, double y0, double x1, double y1)>();
        if (args.Has("where"))
        {
            var w = args.Raw["where"];
            whereParameter = w.TryGetProperty("parameter", out var wp) ? wp.GetString() ?? "" : "";
            var values = w.TryGetProperty("values", out var wv) && wv.ValueKind == JsonValueKind.Array ? wv.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? x.GetRawText() : x.GetString() ?? "").Where(x => x.Trim().Length > 0).ToList() : [];
            if (whereParameter.Trim().Length == 0 || values.Count == 0) throw new ArgumentException("where needs a parameter and its values, e.g. {parameter: 'Berth Number', values: ['3', '4']}.");
            var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            void Mark(Placed p)
            {
                if (p.Value is not null) return;
                var t = ParamText(p.Element, whereParameter);
                p.Value = t ?? "";
                p.Match = t is { } tt && tt.Trim().Length > 0 ? BerthStatusMath.ValueMatches(tt, values) : null;
                if (t is { Length: > 0 } && found.Count < 40) found.Add(t.Trim());
            }
            foreach (var p in everything) Mark(p);
            var matched = everything.Where(p => p.Match == true).ToList();
            if (matched.Count == 0)
            {
                // The checks hold no element with the parameter (e.g. a link against pipes): this model's structure gives the area.
                foreach (var c in ClashMath.Structure)
                {
                    List<Placed> more;
                    try { more = Sources.Collect(doc, "model", [c]); } catch (ArgumentException) { continue; }
                    foreach (var p in more) Mark(p);
                    matched.AddRange(more.Where(p => p.Match == true));
                }
            }
            if (matched.Count == 0)
                throw new ArgumentException($"No element has {whereParameter} = {string.Join(" or ", values)}." +
                    (found.Count > 0 ? $" Values found: {string.Join(", ", found)}." : $" No element in the checks has a filled '{whereParameter}' parameter."));
            // One area per value (e.g. a berth each), so the gap between two berths is not in it.
            foreach (var g in matched.GroupBy(p => p.Value!.Trim(), StringComparer.OrdinalIgnoreCase))
                areas.Add((g.Min(p => p.Min.X), g.Min(p => p.Min.Y), g.Max(p => p.Max.X), g.Max(p => p.Max.Y)));
        }
        bool InArea(double x0, double y0, double x1, double y1) => areas.Count == 0 || areas.Any(a => x1 >= a.x0 && x0 <= a.x1 && y1 >= a.y0 && y0 <= a.y1);
        bool Keep(Placed p) => inLevel(p) && InScope(p) && (whereParameter.Length == 0 || p.Match == true || p.Match is null && InArea(p.Min.X, p.Min.Y, p.Max.X, p.Max.Y));
        bool PointKept(Placed a, Placed b, XYZ at) =>
            (scope is not { } s || at.X >= s.x0 && at.X <= s.x1 && at.Y >= s.y0 && at.Y <= s.y1)
            && (whereParameter.Length == 0 || a.Match == true || b.Match == true || InArea(at.X, at.Y, at.X, at.Y));

        // Voids and in-place families, handled up front instead of giving wrong or empty results.
        var voidMode = args.OptString("voids") ?? "rebuild";
        var notCheckable = new List<string>(); var voidsRebuilt = 0; var voidProblems = new List<string>();
        var voidSession = new VoidSolids.Session(); var voidsCapped = new HashSet<long>();
        var prepared = new Dictionary<Placed, List<Placed>>();
        List<Placed> Prepare(List<Placed> set)
        {
            var kept = new List<Placed>();
            foreach (var p in set.Where(Keep))
            {
                if (prepared.TryGetValue(p, out var done)) { kept.AddRange(done); continue; }
                var mine = new List<Placed>();
                prepared[p] = mine;
                if (InPlace.Is(p.Element) && p.Solids().Count == 0)
                {
                    if (notCheckable.Count < 100) notCheckable.Add($"{p.Describe()}: {InPlace.Short} (an in-place void or solid can't be clash-checked; check it in Revit or Navisworks)");
                    continue;
                }
                mine.Add(p);
                if (p.Element is FamilyInstance fi && !InPlace.Is(fi) && InstanceVoidCutUtils.IsVoidInstanceCuttingElement(fi) && voidMode != "skip")
                {
                    CancelPoint.ThrowIfRequested();
                    var solids = VoidSolids.Rebuild(doc, fi, voidSession, out var why, out var capped);
                    if (capped) voidsCapped.Add(fi.Id.Value);
                    if (solids is null) { if (!capped && voidProblems.Count < 30) voidProblems.Add($"{p.Describe()}: {why}"); }
                    else
                    {
                        if (!p.Transform.IsIdentity) solids = solids.Select(x => SolidUtils.CreateTransformed(x, p.Transform)).ToList();
                        if (p.Solids().Count == 0) mine.Remove(p); // a void-only family: only its rebuilt void takes part
                        var v = Placed.ForVoid(p, solids); v.Value = p.Value; v.Match = p.Match;
                        mine.Add(v);
                        voidsRebuilt++;
                    }
                }
                kept.AddRange(mine);
            }
            return kept;
        }

        var unit = RevitHelpers.LengthUnitLabel(doc);
        double U(double v) => Math.Round(RevitHelpers.FromInternal(doc, v), 1);
        ClashMath.Side SideOf(Placed p)
        {
            var (fam, type, typeId) = TypeOf(p.Element);
            return new ClashMath.Side(p.Element.Category?.Name ?? "", fam, type, typeId, ParamText(p.Element, pairParameter) ?? "", p.Source, p.Min.X, p.Min.Y, p.Max.X, p.Max.Y, p.Min.Z, p.Max.Z);
        }
        ClashMath.Item ItemOf(Placed p)
        {
            var (fam, type, _) = TypeOf(p.Element);
            return new ClashMath.Item((p.IsVoid ? "void of " : "") + (p.Element.Category?.Name ?? ""), fam.Length > 0 ? $"{fam}: {type}" : type,
                p.Element.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString() ?? "", LevelName(p.Element), p.Value ?? "", p.InHost ? "this model" : p.Source, p.Element.Id.Value);
        }

        var results = new List<(Spec spec, ClashMath.Check check, List<(Placed a, Placed b, string kind)> pairs, int setA, int setB, bool truncated, bool atLimit, int fallbacks, int meshOnly)>();
        foreach (var (spec, (rawA, rawB)) in specs.Zip(sets, (s, x) => (s, x)))
        {
            CancelPoint.ThrowIfRequested();
            var setA = Prepare(rawA);
            var setB = spec.Same ? setA : Prepare(rawB!);
            var index = new BoxIndex<Placed>(10);
            foreach (var p in setB) index.Add(p, p.Min, p.Max);

            var rows = new List<ClashMath.Row>(); var skipped = new List<ClashMath.Row>(); var pairs = new List<(Placed, Placed, string)>();
            var seen = new HashSet<string>();
            int checkedPairs = 0, solidFailures = 0, meshOnly = 0; var truncated = false;
            var tol = 5 / 304.8;
            ClashMath.Row RowOf(Placed a, Placed b, string kind, double depth, XYZ at, string note = "") =>
                new(kind, ItemOf(a), ItemOf(b), U(depth), U(at.X), U(at.Y), U(at.Z), note);
            foreach (var pa in setA)
            {
                if (Bridge.Jobs.CancelRequested) throw new OperationCanceledException("Stopped on request (cancel_job).");
                foreach (var pb in index.Overlapping(pa.Min, pa.Max, clearance))
                {
                    if (pa.Key == pb.Key) continue;
                    var pair = string.CompareOrdinal(pa.Key, pb.Key) < 0 ? pa.Key + "|" + pb.Key : pb.Key + "|" + pa.Key;
                    if (!seen.Add(pair) || Related(pa, pb)) continue;
                    if (++checkedPairs > 200000) { truncated = true; break; }
                    // Overlap of the boxes, to skip touching faces and to place the clash.
                    var lo = new XYZ(Math.Max(pa.Min.X, pb.Min.X), Math.Max(pa.Min.Y, pb.Min.Y), Math.Max(pa.Min.Z, pb.Min.Z));
                    var hi = new XYZ(Math.Min(pa.Max.X, pb.Max.X), Math.Min(pa.Max.Y, pb.Max.Y), Math.Min(pa.Max.Z, pb.Max.Z));
                    var boxDepth = Math.Min(hi.X - lo.X, Math.Min(hi.Y - lo.Y, hi.Z - lo.Z));
                    if (boxDepth >= minOverlap)
                    {
                        // By design (a pile in its own casing, a pile through blinding): listed, not checked as a clash.
                        if (rules.Count > 0 && !pa.IsVoid && !pb.IsVoid && ClashMath.ByDesign(SideOf(pa), SideOf(pb), rules, tol, embed) is { } why)
                        {
                            if (PointKept(pa, pb, (lo + hi) / 2) && skipped.Count < limit) skipped.Add(RowOf(pa, pb, "hard", boxDepth, (lo + hi) / 2, why));
                            continue;
                        }
                        if (pa.Solids().Count == 0 || pb.Solids().Count == 0) meshOnly++;
                        var (hit, depth, at, failed) = Hard(pa, pb, minOverlap);
                        if (failed) solidFailures++;
                        if (hit)
                        {
                            if (PointKept(pa, pb, at))
                            {
                                var kind = pa.IsVoid || pb.IsVoid ? "void" : "hard";
                                var opening = kind == "hard" ? OpeningAt(doc, pa, pb, at, depth, openingFit) : "";
                                if (opening == ClashMath.TightOpening && rules.Contains(ClashMath.OpeningTight))
                                { if (skipped.Count < limit) skipped.Add(RowOf(pa, pb, kind, depth, at, ClashMath.OpeningTight) with { Opening = opening }); }
                                else
                                {
                                    // The service first, so one pipe through several slabs is one line of the workbook.
                                    var (sa, sb) = opening.Length > 0 && ClashMath.Services.Contains(pb.Element.Category?.Name ?? "", StringComparer.OrdinalIgnoreCase) ? (pb, pa) : (pa, pb);
                                    rows.Add(RowOf(sa, sb, kind, depth, at) with { Opening = opening }); pairs.Add((pa, pb, kind));
                                }
                            }
                            if (rows.Count >= limit) break;
                            continue;
                        }
                    }
                    // Clearance: boxes apart but closer than the clearance (touching faces like a wall on a slab don't count).
                    if (clearance > 0 && boxDepth < -1 / 304.8 && !pa.IsVoid && !pb.IsVoid && PointKept(pa, pb, (lo + hi) / 2))
                    { rows.Add(RowOf(pa, pb, "clearance", 0, (lo + hi) / 2)); pairs.Add((pa, pb, "clearance")); }
                    if (rows.Count >= limit) break;
                }
                if (rows.Count >= limit || truncated) break;
            }
            var notes = new List<string>();
            if (truncated) notes.Add("Stopped after 200,000 candidate pairs; narrow by where, level or categories.");
            else if (rows.Count >= limit) notes.Add($"Stopped at the limit of {limit} clashes.");
            if (solidFailures > 0) notes.Add($"{solidFailures} pairs were judged by their boxes because Revit couldn't intersect their solids.");
            var check = new ClashMath.Check(spec.Name, spec.Same ? Describe(spec.SourcesA, spec.CatsA) + " against itself" : Describe(spec.SourcesA, spec.CatsA) + " against " + Describe(spec.SourcesB, spec.CatsB),
                rows, skipped, string.Join(" ", notes));
            results.Add((spec, check, pairs, setA.Count, setB.Count, truncated, rows.Count >= limit, solidFailures, meshOnly));
        }

        // Files: every run its own names (bug 146: two runs in the same minute wrote one file name and one was lost).
        var folder = OutputPaths.Checked(args.OptString("folder")) ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SketchProMax");
        Directory.CreateDirectory(folder);
        var now = DateTime.Now;
        var stem = ClashMath.Stem(doc.Title, specs.Count == 1 && specs[0].Name != "Clashes" ? specs[0].Name : null, now);
        var file = ClashMath.UniqueFile(folder, stem, ".xlsx");
        var title = $"{doc.Title} clash check {now:yyyy-MM-dd HH:mm}" + (whereParameter.Length > 0 ? $" ({whereParameter} filter)" : "");
        OfficeXlsx.Write(file, title, ClashMath.Workbook(results.Select(r => r.check).ToList(), whereParameter, unit, title));
        var csvFiles = new List<string>();
        if (args.OptBool("csv"))
            foreach (var r in results)
            {
                var csv = ClashMath.UniqueFile(folder, ClashMath.Stem(doc.Title, r.spec.Name, now), ".csv");
                File.WriteAllText(csv, ClashMath.Csv(r.check, whereParameter), new UTF8Encoding(true));
                csvFiles.Add(csv);
            }

        var bcfFiles = new List<string>(); var bcfProblems = new List<string>();
        if (args.OptBool("bcf"))
        {
            var perFile = (int)(args.OptLong("bcf_per_file") ?? 500);
            foreach (var r in results)
            {
                var parts = ClashMath.Parts(r.pairs.Count, perFile);
                for (var k = 0; k < parts.Count; k++)
                {
                    CancelPoint.ThrowIfRequested();
                    var (start, count) = parts[k];
                    var issues = r.pairs.Skip(start).Take(count).Select((c, j) => new
                    {
                        title = $"{r.spec.Name} clash {start + j + 1}: {c.a.Element.Category?.Name} / {c.b.Element.Category?.Name}",
                        description = $"{c.kind} clash between {c.a.Describe()} and {c.b.Describe()}.",
                        element_ids = new[] { c.a, c.b }.Where(p => p.InHost).Select(p => p.Element.Id.Value).Distinct().ToArray(),
                    });
                    var partStem = ClashMath.Stem(doc.Title, r.spec.Name + (parts.Count > 1 ? $" part {k + 1} of {parts.Count}" : ""), now);
                    var name = Path.GetFileNameWithoutExtension(ClashMath.UniqueFile(folder, partStem, ".bcf"));
                    var raw = JsonSerializer.SerializeToElement(new { issues, folder, file_name = name });
                    var result = new ExportBcfTool().Execute(app, new ToolArgs(raw.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone())));
                    if (result.IsError) bcfProblems.Add($"{r.spec.Name} part {k + 1}: {result.Text}");
                    else bcfFiles.Add(JsonDocument.Parse(result.Text).RootElement.GetProperty("file").GetString() ?? Path.Combine(folder, name + ".bcf"));
                }
            }
        }

        var one = results.Count == 1;
        return ToolResult.Ok(new
        {
            clashes = results.Sum(r => r.check.Clashes.Count),
            skippedByDesign = results.Sum(r => r.check.Skipped.Count),
            file,
            csv = csvFiles.Count > 0 ? csvFiles : null,
            bcf = bcfFiles.Count > 0 ? bcfFiles : null,
            bcfProblems = bcfProblems.Count > 0 ? bcfProblems : null,
            where = whereParameter.Length > 0 ? $"Only elements with {whereParameter} matching; elements without it counted inside the {areas.Count} matching area(s) in plan." : null,
            checks = results.Select(r => new
            {
                name = r.spec.Name, compared = r.check.Compared,
                clashes = r.check.Clashes.Count, hard = r.check.Clashes.Count(c => c.Kind == "hard"), clearance = r.check.Clashes.Count(c => c.Kind == "clearance"),
                @void = r.check.Clashes.Count(c => c.Kind == "void"),
                skippedByDesign = r.check.Skipped.GroupBy(s => ClashMath.Reason(s.Note)).Select(g => new { why = g.Key, count = g.Count() }),
                setA = r.setA, setB = r.setB,
                byCategories = r.check.Clashes.GroupBy(c => $"{c.A.Category} / {c.B.Category}").Select(g => new { pair = g.Key, count = g.Count() }).OrderByDescending(g => g.count).Take(one ? 20 : 8),
                sample = r.check.Clashes.Take(one ? 30 : 8).Select(c => new { c.Kind, a = $"{c.A.Category} {c.A.Id} ({c.A.FamilyType}){(c.A.Source == "this model" ? "" : " in " + c.A.Source)}", b = $"{c.B.Category} {c.B.Id} ({c.B.FamilyType}){(c.B.Source == "this model" ? "" : " in " + c.B.Source)}", overlap = c.Overlap }),
                note = r.check.Notes.Length > 0 ? r.check.Notes : null,
                meshOnly = r.meshOnly > 0 ? $"{r.meshOnly} candidate pairs involved elements with no solids (meshes, e.g. from IFC) and can only clash by clearance." : null,
            }),
            voids = voidsRebuilt > 0 || voidProblems.Count > 0 || voidsCapped.Count > 0 || results.Any(r => r.check.Clashes.Any(c => c.Kind == "void")) ? new
            {
                rebuilt = voidsRebuilt,
                familiesOpened = voidSession.Opens,
                notRebuiltOverCap = voidsCapped.Count > 0
                    ? $"{voidsCapped.Count} void instances were not rebuilt (and not checked) because a run opens at most {VoidSolids.MaxOpens} void families. Narrow the run by level or categories, or run again with voids 'skip' to leave them out."
                    : null,
                meaning = "A 'void' clash is an element running into a void family's void that does not cut it (a void that cuts an element is by design and skipped).",
                notRebuilt = voidProblems.Count > 0 ? voidProblems : null,
            } : null,
            negativeSolidsSkipped = everything.Sum(p => p.NegativeSolids) is var neg and > 0 ? $"{neg} void/inside-out solids (negative volume) were left out of the boolean checks." : null,
            notCheckable = notCheckable.Count > 0 ? notCheckable : null,
        });
    }
    /// <summary>
    /// For a pipe, conduit, duct or manhole through a slab or wall of this model: whether that element has an opening for
    /// it near the clash (a void family cutting it, or an opening hosted on it), as <see cref="ClashMath.OpeningResult"/>
    /// says. "" for other pairs.
    /// </summary>
    internal static string OpeningAt(Document doc, Placed a, Placed b, XYZ at, double depth, double tight)
    {
        static bool In(Placed p, IReadOnlyList<string> cats) => p.Element.Category?.Name is { } n && cats.Contains(n, StringComparer.OrdinalIgnoreCase);
        var (service, host) = In(a, ClashMath.Services) && In(b, ClashMath.Hosts) ? (a, b) : In(b, ClashMath.Services) && In(a, ClashMath.Hosts) ? (b, a) : (null, null);
        if (service is null || host is null || !host.InHost) return "";
        var r = 400 / 304.8;
        var box = new BoundingBoxIntersectsFilter(new Outline(new XYZ(at.X - r, at.Y - r, at.Z - r), new XYZ(at.X + r, at.Y + r, at.Z + r)));
        int cut = 0, near = 0;
        foreach (var v in new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).WherePasses(box).Cast<FamilyInstance>())
        {
            bool cuts;
            try { cuts = InstanceVoidCutUtils.InstanceVoidCutExists(host.Element, v); }
            catch (Autodesk.Revit.Exceptions.ArgumentException) { cuts = false; }
            if (cuts) cut++;
            else if (InstanceVoidCutUtils.IsVoidInstanceCuttingElement(v)) near++;
        }
        foreach (var o in new FilteredElementCollector(doc).OfClass(typeof(Opening)).WherePasses(box).Cast<Opening>())
            if (o.Host?.Id == host.Element.Id) cut++; else near++;
        return ClashMath.OpeningResult(cut, near, depth, tight);
    }

    /// <summary>Hosted in, joined to, or the same family nest as each other: overlap there is by design.</summary>
    internal static bool Related(Placed a, Placed b)
    {
        if (a.Element.Document != b.Element.Document) return false;
        if (a.Element.Id == b.Element.Id) return true; // an element and its own rebuilt void
        if (a.IsVoid || b.IsVoid)
        {
            var (v, other) = a.IsVoid ? (a, b) : (b, a);
            try { if (InstanceVoidCutUtils.InstanceVoidCutExists(other.Element, v.Element)) return true; }
            catch (Autodesk.Revit.Exceptions.ArgumentException) { }
            // A face-based void hosted on the element cuts it by design too.
            if (v.Element is FamilyInstance hv && hv.Host?.Id == other.Element.Id) return true;
            return false;
        }
        if (a.Element is FamilyInstance fa && (fa.Host?.Id == b.Element.Id || fa.SuperComponent?.Id == b.Element.Id)) return true;
        if (b.Element is FamilyInstance fb && (fb.Host?.Id == a.Element.Id || fb.SuperComponent?.Id == a.Element.Id)) return true;
        try { return JoinGeometryUtils.AreElementsJoined(a.Element.Document, a.Element, b.Element); }
        catch (Autodesk.Revit.Exceptions.ArgumentException) { return false; }
    }

    internal static (bool hit, double depth, XYZ at, bool failed) Hard(Placed a, Placed b, double minOverlap)
    {
        var minVolume = Math.Pow(minOverlap, 3);
        int tried = 0, failed = 0;
        foreach (var sa in a.Solids())
            foreach (var sb in b.Solids())
            {
                tried++;
                Solid? x;
                try { x = BooleanOperationsUtils.ExecuteBooleanOperation(sa, sb, BooleanOperationsType.Intersect); }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { failed++; continue; }
                if (x is null || x.Volume < minVolume) continue;
                // An intersection bigger than either solid is a broken boolean (typically void or inside-out geometry): don't trust it.
                if (x.Volume > Math.Min(sa.Volume, sb.Volume) * 1.001 + 1e-9) { failed++; continue; }
                var bb = x.GetBoundingBox();
                var lo = bb.Transform.OfPoint(bb.Min); var hi = bb.Transform.OfPoint(bb.Max);
                var depth = Math.Min(Math.Abs(hi.X - lo.X), Math.Min(Math.Abs(hi.Y - lo.Y), Math.Abs(hi.Z - lo.Z)));
                if (depth < minOverlap) continue;
                // Revit can fail the centroid of a thin or odd intersection ("Unable to complete the centroid calculation",
                // 2026-10-28): the middle of its box is as good a place for the clash marker.
                XYZ at;
                try { at = x.ComputeCentroid(); }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { at = (lo + hi) / 2; }
                return (true, depth, at, false);
            }
        if (tried == 0 || failed < tried) return (false, 0, XYZ.Zero, false);
        // Revit couldn't intersect any of their solids; the boxes already overlap by more than min_overlap.
        var blo = new XYZ(Math.Max(a.Min.X, b.Min.X), Math.Max(a.Min.Y, b.Min.Y), Math.Max(a.Min.Z, b.Min.Z));
        var bhi = new XYZ(Math.Min(a.Max.X, b.Max.X), Math.Min(a.Max.Y, b.Max.Y), Math.Min(a.Max.Z, b.Max.Z));
        return (true, Math.Min(bhi.X - blo.X, Math.Min(bhi.Y - blo.Y, bhi.Z - blo.Z)), (blo + bhi) / 2, true);
    }
}

public sealed class CheckDrawingsTool : IRevitTool
{
    public string Name => "check_drawings";
    public string Description =>
        "Look for discrepancies and mistakes across the drawings: grids and levels that differ from the linked models " +
        "(name or position), dimensions whose text was overridden with a different value, duplicate door/window marks, " +
        "sections and callouts not placed on any sheet, empty sheets, and sheets missing title block fields (drawn by, " +
        "checked by, issue date...). Lists each finding with the element or sheet, plus a CSV.";
    public string PropertiesJson => """
    {
      "checks": {"type": "array", "items": {"type": "string", "enum": ["grids_vs_links", "levels_vs_links", "dimension_overrides", "duplicate_marks", "views_not_on_sheets", "empty_sheets", "sheet_fields"]}, "description": "Default all."},
      "sheet_fields": {"type": "array", "items": {"type": "string"}, "description": "Sheet parameters that must be filled (default Drawn By, Checked By, Approved By, Sheet Issue Date)."},
      "tolerance": {"type": "number", "description": "Position tolerance for grids/levels, project units (default 5 mm)."},
      "folder": {"type": "string"}
    }
    """;
    public string[] Required => [];
    public bool ModifiesModel => false;

    /// <summary>Every finding of the last run (the list in the result is cut short), for the issue gate.</summary>
    internal List<IssueGateMath.Finding>? Found { get; private set; }

    public ToolResult Execute(UIApplication app, ToolArgs args)
    {
        var doc = app.ActiveUIDocument.Document;
        var checks = args.StringList("checks");
        // Read-only: a stop request (cancel_job) ends the run between checks.
        bool On(string c) { CancelPoint.ThrowIfRequested(); return checks.Count == 0 || checks.Contains(c); }
        var tol = args.OptDouble("tolerance") is { } tv ? RevitHelpers.ToInternal(doc, tv) : 5 / 304.8;
        var findings = new List<(string check, string where, long? id, string issue)>();
        string L(double ft) => $"{Math.Round(RevitHelpers.FromInternal(doc, ft), 1)} {RevitHelpers.LengthUnitLabel(doc)}";
        var links = new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>().Where(l => l.GetLinkDocument() != null).ToList();

        if (On("grids_vs_links") && links.Count > 0)
        {
            var mine = new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>().Where(g => g.Curve is Line).ToList();
            foreach (var link in links)
            {
                var tr = link.GetTotalTransform();
                var theirs = new FilteredElementCollector(link.GetLinkDocument()).OfClass(typeof(Grid)).Cast<Grid>().Where(g => g.Curve is Line).ToList();
                foreach (var g in theirs)
                {
                    var line = (Line)g.Curve.CreateTransformed(tr);
                    var match = mine.FirstOrDefault(m => string.Equals(m.Name, g.Name, StringComparison.OrdinalIgnoreCase));
                    double Off(Grid m) => Flat(m.Curve as Line)!.Project(Flat(line)!.Origin) is { } r && Parallel(Flat(m.Curve as Line)!, Flat(line)!) ? r.Distance : double.MaxValue;
                    if (match is null)
                    {
                        var near = mine.FirstOrDefault(m => Off(m) < tol);
                        findings.Add(("grids_vs_links", link.Name, near?.Id.Value, near is null
                            ? $"Grid {g.Name} in the link has no grid of that name here."
                            : $"Grid {g.Name} in the link is grid {near.Name} here."));
                    }
                    else if (Off(match) > tol)
                        findings.Add(("grids_vs_links", link.Name, match.Id.Value,
                            Off(match) == double.MaxValue ? $"Grid {g.Name} runs in a different direction from the link's." : $"Grid {g.Name} is {L(Off(match))} away from the link's grid {g.Name}."));
                }
            }
        }
        if (On("levels_vs_links") && links.Count > 0)
        {
            var mine = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            foreach (var link in links)
            {
                var dz = link.GetTotalTransform().Origin.Z;
                foreach (var lv in new FilteredElementCollector(link.GetLinkDocument()).OfClass(typeof(Level)).Cast<Level>())
                {
                    var z = lv.ProjectElevation + dz;
                    var match = mine.FirstOrDefault(m => string.Equals(m.Name, lv.Name, StringComparison.OrdinalIgnoreCase));
                    if (match is null)
                    {
                        if (mine.FirstOrDefault(m => Math.Abs(m.ProjectElevation - z) < tol) is { } same)
                            findings.Add(("levels_vs_links", link.Name, same.Id.Value, $"Level '{lv.Name}' in the link is called '{same.Name}' here."));
                        else if (lv.get_Parameter(BuiltInParameter.LEVEL_IS_BUILDING_STORY)?.AsInteger() == 1)
                            findings.Add(("levels_vs_links", link.Name, null, $"Level '{lv.Name}' in the link has no level here (by name or height)."));
                    }
                    else if (Math.Abs(match.ProjectElevation - z) > tol)
                        findings.Add(("levels_vs_links", link.Name, match.Id.Value, $"Level '{lv.Name}' is {L(match.ProjectElevation - z)} off the link's."));
                }
            }
        }
        if (On("dimension_overrides"))
        {
            foreach (var d in new FilteredElementCollector(doc).OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                var where = (doc.GetElement(d.OwnerViewId) as View)?.Name ?? "";
                IEnumerable<(string? over, double? value, string? shown)> Parts() => d.NumberOfSegments > 1
                    ? d.Segments.Cast<DimensionSegment>().Select(s => (s.ValueOverride, s.Value, s.ValueString))
                    : [(d.ValueOverride, d.Value, d.ValueString)];
                foreach (var (over, value, shown) in Parts())
                {
                    if (string.IsNullOrWhiteSpace(over) || value is null || shown is null) continue;
                    // Text like 'EQ', 'VARIES' or 'TYP' is a deliberate label, not a wrong number.
                    var number = System.Text.RegularExpressions.Regex.Match(over!, @"-?\d+(\.\d+)?");
                    var actual = System.Text.RegularExpressions.Regex.Match(shown.Replace(",", ""), @"-?\d+(\.\d+)?");
                    if (!number.Success || !actual.Success) continue;
                    var a = double.Parse(number.Value, CultureInfo.InvariantCulture);
                    var m = double.Parse(actual.Value, CultureInfo.InvariantCulture);
                    var differs = Math.Abs(a - m) > Math.Max(0.5, Math.Abs(m) * 0.005);
                    if (differs) findings.Add(("dimension_overrides", where, d.Id.Value, $"Dimension shows '{over}' but measures {shown}."));
                }
            }
        }
        if (On("duplicate_marks"))
        {
            foreach (var bic in new[] { BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows })
                foreach (var g in new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType()
                             .Select(e => (e, mark: e.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString() ?? ""))
                             .Where(x => x.mark.Length > 0).GroupBy(x => x.mark).Where(g => g.Count() > 1))
                    findings.Add(("duplicate_marks", g.First().e.Category?.Name ?? "", g.First().e.Id.Value,
                        $"Mark '{g.Key}' is used by {g.Count()} elements: {string.Join(", ", g.Take(8).Select(x => x.e.Id.Value))}."));
        }
        if (On("views_not_on_sheets"))
        {
            var placed = new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>().Select(v => v.ViewId.Value).ToHashSet();
            foreach (var v in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                         .Where(v => !v.IsTemplate && v.ViewType is ViewType.Section or ViewType.Detail && !placed.Contains(v.Id.Value)))
                findings.Add(("views_not_on_sheets", v.ViewType.ToString(), v.Id.Value, $"{v.ViewType} '{v.Name}' isn't on any sheet, so its marker has no sheet reference."));
        }
        var sheets = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Where(s => !s.IsPlaceholder).ToList();
        if (On("empty_sheets"))
        {
            var schedulesOn = new FilteredElementCollector(doc).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>().Select(s => s.OwnerViewId.Value).ToHashSet();
            foreach (var s in sheets.Where(s => s.GetAllPlacedViews().Count == 0 && !schedulesOn.Contains(s.Id.Value)))
                findings.Add(("empty_sheets", $"{s.SheetNumber} {s.Name}", s.Id.Value, "Sheet has no views or schedules."));
        }
        if (On("sheet_fields"))
        {
            var fields = args.StringList("sheet_fields");
            var builtIns = fields.Count == 0;
            foreach (var s in sheets)
            {
                var missing = new List<string>();
                if (builtIns)
                {
                    foreach (var (bip, label) in new[] { (BuiltInParameter.SHEET_DRAWN_BY, "Drawn By"), (BuiltInParameter.SHEET_CHECKED_BY, "Checked By"),
                                 (BuiltInParameter.SHEET_APPROVED_BY, "Approved By"), (BuiltInParameter.SHEET_ISSUE_DATE, "Sheet Issue Date") })
                    {
                        var v = s.get_Parameter(bip)?.AsString();
                        if (string.IsNullOrWhiteSpace(v) || v is "Author" or "Checker" or "Approver" or "Designer" or "Date") missing.Add(label);
                    }
                }
                else
                    foreach (var f in fields)
                        if (string.IsNullOrWhiteSpace(s.LookupParameter(f) is { } p ? p.AsString() ?? p.AsValueString() : null)) missing.Add(f);
                if (missing.Count > 0) findings.Add(("sheet_fields", $"{s.SheetNumber} {s.Name}", s.Id.Value, $"Missing or placeholder: {string.Join(", ", missing)}."));
            }
        }

        var folder = OutputPaths.Checked(args.OptString("folder")) ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SketchProMax");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, $"{doc.Title} - Drawing check {DateTime.Now:yyyy-MM-dd HHmm}.csv");
        string Csv(string s) => s.IndexOfAny([',', '"', '\n']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        File.WriteAllText(file, "Check,Where,Element id,Issue\n" + string.Join("\n", findings.Select(f => $"{f.check},{Csv(f.where)},{f.id},{Csv(f.issue)}")), new UTF8Encoding(true));
        Found = findings.Select(f => new IssueGateMath.Finding(Name, f.check, f.id ?? 0, f.where, f.issue)).ToList();
        return ToolResult.Ok(new
        {
            findings = findings.Count, file,
            byCheck = findings.GroupBy(f => f.check).Select(g => new { check = g.Key, count = g.Count() }),
            list = findings.Take(150).Select(f => new { f.check, f.where, f.id, f.issue }),
            linksChecked = links.Select(l => l.Name),
        });
    }

    private static Line? Flat(Line? l) => l is null ? null
        : Line.CreateBound(new XYZ(l.GetEndPoint(0).X, l.GetEndPoint(0).Y, 0), new XYZ(l.GetEndPoint(1).X, l.GetEndPoint(1).Y, 0)) is var f ? Line.CreateUnbound(f.Origin, f.Direction) : null;

    private static bool Parallel(Line a, Line b) => Math.Abs(Math.Abs(a.Direction.DotProduct(b.Direction)) - 1) < 1e-4;
}

public sealed class CheckCodeRulesTool : IRevitTool
{
    public string Name => "check_code_rules";
    public string Description =>
        "Check the model against code and standard rules: each rule names a category, an optional filter, and a value to " +
        "check (a parameter, or a measure: stair riser, stair tread, door width, room area, room height) against min/max/" +
        "equals/not empty. Rules come from the request, a JSON rule file, or the example pack 'example_residential' " +
        "(typical values to replace with your code's). Lists passes and failures and writes a CSV; show failures " +
        "with select_elements or set_view_graphics on the failing ids. This is a rules check, not code certification.";
    public string PropertiesJson => """
    {
      "rules": {"type": "array", "items": {"type": "object", "properties": {
        "name": {"type": "string"}, "reference": {"type": "string", "description": "Code clause, e.g. 'IBC 1011.5.2'."},
        "category": {"type": "string"},
        "where": {"type": "object", "properties": {"parameter": {"type": "string"}, "contains": {"type": "string"}}, "description": "Only elements whose parameter contains this text (e.g. room Name contains 'Corridor')."},
        "measure": {"type": "string", "enum": ["riser", "tread", "door_width", "room_area", "room_height"]},
        "parameter": {"type": "string", "description": "Or a parameter name to check."},
        "unit": {"type": "string", "enum": ["mm", "m", "m2", "deg", "number", "text"], "description": "Unit of min/max (default mm for lengths, m2 for areas)."},
        "min": {"type": "number"}, "max": {"type": "number"}, "equals": {"type": "string"}, "not_empty": {"type": "boolean"}
      }, "required": ["name", "category"]}},
      "rule_file": {"type": "string", "description": "JSON file with a 'rules' array in the same form."},
      "pack": {"type": "string", "enum": ["example_residential"]},
      "folder": {"type": "string"}
    }
    """;
    public string[] Required => [];
    public bool ModifiesModel => false;

    private const string ExamplePack = """
    [
      {"name": "Stair riser height", "category": "Stairs", "measure": "riser", "max": 180, "reference": "example value"},
      {"name": "Stair tread depth", "category": "Stairs", "measure": "tread", "min": 280, "reference": "example value"},
      {"name": "Door width", "category": "Doors", "measure": "door_width", "min": 850, "reference": "example value"},
      {"name": "Bedroom area", "category": "Rooms", "where": {"parameter": "Name", "contains": "Bed"}, "measure": "room_area", "min": 9, "reference": "example value"},
      {"name": "Room height", "category": "Rooms", "measure": "room_height", "min": 2400, "reference": "example value"},
      {"name": "Fire rating on walls marked fire", "category": "Walls", "where": {"parameter": "Type Name", "contains": "Fire"}, "parameter": "Fire Rating", "not_empty": true, "reference": "example value"}
    ]
    """;

    public ToolResult Execute(UIApplication app, ToolArgs args)
    {
        var doc = app.ActiveUIDocument.Document;
        var rules = new List<JsonElement>();
        rules.AddRange(args.Array("rules"));
        if (args.OptString("rule_file") is { } path)
        {
            using var file = JsonDocument.Parse(File.ReadAllText(path));
            var root = file.RootElement.ValueKind == JsonValueKind.Array ? file.RootElement : file.RootElement.GetProperty("rules");
            rules.AddRange(root.EnumerateArray().Select(r => r.Clone()));
        }
        if (args.OptString("pack") == "example_residential")
            rules.AddRange(JsonDocument.Parse(ExamplePack).RootElement.EnumerateArray().Select(r => r.Clone()));
        if (rules.Count == 0) return ToolResult.Error("Give rules, rule_file or pack.");

        var results = new List<object>();
        var rows = new StringBuilder("Rule,Reference,Element id,Element,Value,Result,Requirement\n");
        string Csv(string s) => s.IndexOfAny([',', '"', '\n']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        var failing = new HashSet<long>();
        foreach (var rule in rules)
        {
            var name = rule.ValueKind == JsonValueKind.Object && rule.TryGetProperty("name", out var nm) ? nm.ToString() : "rule";
            var reference = rule.ValueKind == JsonValueKind.Object && rule.TryGetProperty("reference", out var rf) ? rf.ToString() : "";
            try
            {
                var bic = RevitHelpers.ParseCategory(doc, rule.GetProperty("category").GetString() ?? "");
                var elements = new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType().ToList();
                if (rule.TryGetProperty("where", out var where) && where.TryGetProperty("parameter", out var wp) && where.TryGetProperty("contains", out var wc))
                    elements = elements.Where(e => (Text(doc, e, wp.GetString() ?? "") ?? "").IndexOf(wc.GetString() ?? "", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (bic == BuiltInCategory.OST_Rooms) elements = elements.Where(e => e is Room { Area: > 0 }).ToList();
                var unit = rule.TryGetProperty("unit", out var u) ? u.GetString() : null;
                double? min = rule.TryGetProperty("min", out var mn) ? mn.GetDouble() : null;
                double? max = rule.TryGetProperty("max", out var mx) ? mx.GetDouble() : null;
                var equals = rule.TryGetProperty("equals", out var eq) ? eq.ToString() : null;
                var notEmpty = rule.TryGetProperty("not_empty", out var ne) && ne.GetBoolean();
                var requirement = string.Join(" ", new[] { min is { } a ? $">= {a}" : null, max is { } b ? $"<= {b}" : null, equals is { } c ? $"= {c}" : null, notEmpty ? "filled" : null }.Where(x => x != null));
                int pass = 0, fail = 0, unknown = 0;
                var fails = new List<object>();
                foreach (var e in elements)
                {
                    var (number, text) = Value(doc, e, rule, unit);
                    bool? ok = null;
                    if (notEmpty) ok = !string.IsNullOrWhiteSpace(text);
                    if (equals != null) ok = (ok ?? true) && string.Equals(text?.Trim(), equals.Trim(), StringComparison.OrdinalIgnoreCase);
                    if (min != null || max != null)
                        ok = number is { } n ? (ok ?? true) && (min is null || n >= min - 1e-6) && (max is null || n <= max + 1e-6) : null;
                    var shown = number is { } nv ? Math.Round(nv, 2).ToString(CultureInfo.InvariantCulture) : text ?? "";
                    if (ok is null) { unknown++; continue; }
                    if (ok == true) pass++;
                    else
                    {
                        fail++; failing.Add(e.Id.Value);
                        if (fails.Count < 25) fails.Add(new { id = e.Id.Value, element = e.Name, value = shown });
                    }
                    rows.AppendLine(string.Join(",", Csv(name), Csv(reference), e.Id.Value, Csv(e.Name), Csv(shown), ok == true ? "pass" : "FAIL", Csv(requirement)));
                }
                results.Add(new { rule = name, reference, requirement, checkedCount = pass + fail, pass, fail, couldNotRead = unknown, fails });
            }
            catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException)
            {
                results.Add(new { rule = name, error = ex.Message });
            }
        }

        var folder = OutputPaths.Checked(args.OptString("folder")) ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SketchProMax");
        Directory.CreateDirectory(folder);
        var csv = Path.Combine(folder, $"{doc.Title} - Rules check {DateTime.Now:yyyy-MM-dd HHmm}.csv");
        File.WriteAllText(csv, rows.ToString(), new UTF8Encoding(true));
        return ToolResult.Ok(new { rules = results, failingElements = failing.Count, failingIds = failing.Take(500), file = csv, note = "A rules check against the values given, not code certification." });
    }

    /// <summary>A parameter's text, looked up on the instance then its type ('Type Name' and 'Family' work too).</summary>
    private static string? Text(Document doc, Element e, string name)
    {
        if (name.Equals("Type Name", StringComparison.OrdinalIgnoreCase)) return doc.GetElement(e.GetTypeId())?.Name;
        if (name.Equals("Name", StringComparison.OrdinalIgnoreCase) && e is Room room) return room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString();
        var p = e.LookupParameter(name) ?? doc.GetElement(e.GetTypeId())?.LookupParameter(name);
        return p is null ? null : p.StorageType == StorageType.String ? p.AsString() : p.AsValueString();
    }

    private static (double? number, string? text) Value(Document doc, Element e, JsonElement rule, string? unit)
    {
        double Mm(double ft) => ft * 304.8;
        if (rule.TryGetProperty("measure", out var m))
        {
            switch (m.GetString())
            {
                case "riser" when e is Stairs s: return (Mm(s.ActualRiserHeight), null);
                case "tread" when e is Stairs s: return (Mm(s.ActualTreadDepth), null);
                case "door_width":
                    var w = e.get_Parameter(BuiltInParameter.DOOR_WIDTH) ?? doc.GetElement(e.GetTypeId())?.get_Parameter(BuiltInParameter.DOOR_WIDTH)
                            ?? doc.GetElement(e.GetTypeId())?.get_Parameter(BuiltInParameter.FAMILY_WIDTH_PARAM);
                    return (w is null ? null : Mm(w.AsDouble()) / (unit == "m" ? 1000 : 1), null);
                case "room_area" when e is Room r: return (UnitUtils.ConvertFromInternalUnits(r.Area, UnitTypeId.SquareMeters), null);
                case "room_height" when e is Room r: return (Mm(r.UnboundedHeight) / (unit == "m" ? 1000 : 1), null);
                default: return (null, null);
            }
        }
        var name = rule.TryGetProperty("parameter", out var pn) ? pn.GetString() ?? "" : "";
        var p = e.LookupParameter(name) ?? doc.GetElement(e.GetTypeId())?.LookupParameter(name);
        if (p is null) return name.Equals("Type Name", StringComparison.OrdinalIgnoreCase) ? (null, doc.GetElement(e.GetTypeId())?.Name) : (null, null);
        if (p.StorageType != StorageType.Double) return (p.StorageType == StorageType.Integer ? p.AsInteger() : null, p.StorageType == StorageType.String ? p.AsString() : p.AsValueString());
        var spec = p.Definition.GetDataType();
        var raw = p.AsDouble();
        double value =
            spec == SpecTypeId.Length ? UnitUtils.ConvertFromInternalUnits(raw, unit == "m" ? UnitTypeId.Meters : UnitTypeId.Millimeters)
            : spec == SpecTypeId.Area ? UnitUtils.ConvertFromInternalUnits(raw, UnitTypeId.SquareMeters)
            : spec == SpecTypeId.Angle ? UnitUtils.ConvertFromInternalUnits(raw, UnitTypeId.Degrees)
            : raw;
        return (value, p.AsValueString());
    }
}
