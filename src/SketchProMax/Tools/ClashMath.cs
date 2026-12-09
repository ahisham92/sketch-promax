using System.IO;
using System.Text;

namespace SketchProMax.Tools;

/// <summary>
/// The parts of find_clashes that need no Revit: category groups, unique file names (bug 146: two runs in the same minute
/// wrote the same file and one overwrote the other), by-design pairs (a pile in its own casing, a pile through blinding),
/// BCF files split in parts, and the Excel workbook with a sheet per check. Pure, so the tests run it.
/// </summary>
internal static class ClashMath
{
    /// <summary>Every model category with geometry (see <see cref="Expand"/>): links of other trades are checked whole.</summary>
    public const string All = "all";

    public static readonly IReadOnlyList<string> Structure =
        ["Structural Foundations", "Structural Columns", "Structural Framing", "Floors", "Walls"];

    public static readonly IReadOnlyList<string> Pipes = ["Pipes", "Pipe Fittings", "Pipe Accessories", "Flex Pipes"];

    /// <summary>
    /// The categories a set names, with the groups "structure" (foundations and piles, columns, framing, floors, walls),
    /// "pipes" (pipes, fittings, accessories, flex pipes) and "all" (every model category with geometry) opened up.
    /// Nothing given is "all". Each name once.
    /// </summary>
    public static List<string> Expand(IEnumerable<string> names)
    {
        var list = new List<string>();
        foreach (var raw in names)
        {
            var n = raw.Trim();
            if (n.Length == 0) continue;
            IEnumerable<string> add = n.ToLowerInvariant() switch
            {
                "structure" or "structural" or "my structure" => Structure,
                "pipes" or "piping" or "my pipes" => Pipes,
                "all" or "everything" or "*" => [All],
                _ => [n],
            };
            foreach (var a in add)
                if (!list.Contains(a, StringComparer.OrdinalIgnoreCase)) list.Add(a);
        }
        if (list.Count == 0 || list.Contains(All, StringComparer.OrdinalIgnoreCase)) return [All];
        return list;
    }

    /// <summary>A file name part without characters Windows refuses.</summary>
    public static string Safe(string s)
    {
        var bad = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        var t = new string(s.Select(ch => bad.Contains(ch) || ch < 32 ? '-' : ch).ToArray()).Trim().TrimEnd('.');
        return t.Length == 0 ? "Clashes" : t;
    }

    /// <summary>The name a run's files start with: model, check and the time to the second.</summary>
    public static string Stem(string model, string? check, DateTime when) =>
        Safe($"{model} - Clashes{(string.IsNullOrWhiteSpace(check) ? "" : " " + check!.Trim())} {when:yyyy-MM-dd HHmmss}");

    /// <summary>
    /// A path in the folder that no file has yet: the stem and extension, else "stem (2)", "stem (3)"... A run never
    /// writes over another run's results (bug 146).
    /// </summary>
    public static string UniqueFile(string folder, string stem, string extension, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        var ext = extension.StartsWith(".") ? extension : "." + extension;
        var path = Path.Combine(folder, stem + ext);
        for (var i = 2; exists(path); i++) path = Path.Combine(folder, $"{stem} ({i}){ext}");
        return path;
    }

    /// <summary>The clashes of each BCF file, perFile at most: (first index, count) per part. Nothing is left out.</summary>
    public static List<(int Start, int Count)> Parts(int total, int perFile)
    {
        if (perFile < 1) perFile = 1;
        var parts = new List<(int, int)>();
        for (var s = 0; s < total; s += perFile) parts.Add((s, Math.Min(perFile, total - s)));
        return parts;
    }

    /// <summary>One element of a clash pair, as the by-design rules see it: its plan box (x0, y0, x1, y1) and height (z0, z1).</summary>
    internal sealed record Side(string Category, string Family, string Type, long TypeId, string PairMark, string Model,
        double X0, double Y0, double X1, double Y1, double Z0 = 0, double Z1 = 0);

    public const string PileCasing = "pile_casing", PileBlinding = "pile_blinding", PileEmbed = "pile_embed", DredgeLevel = "dredge_level";
    public static readonly IReadOnlyList<string> ByDesignRules = [PileCasing, PileBlinding, PileEmbed, DredgeLevel, "opening_tight"];

    private static bool Has(Side s, params string[] words) =>
        words.Any(w => s.Family.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0 || s.Type.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);

    private static readonly string[] PileCategories = ["Structural Foundations", "Structural Columns"];
    private static readonly string[] SlabCategories = ["Floors", "Structural Foundations"];

    /// <summary>
    /// A pile or its casing: a foundation or column named pile, or one at least three times taller than it is wide
    /// (piles are often placed as round concrete columns inside "Pipe-Column" casings, with no "pile" in the name).
    /// A pile cap is not a pile.
    /// </summary>
    public static bool IsPile(Side s) => PileCategories.Contains(s.Category, StringComparer.OrdinalIgnoreCase)
        && !Has(s, "pile cap", "pilecap", "pile_cap", "pile-cap")
        && (Has(s, "pile") || s.Z1 - s.Z0 >= 3 * Math.Max(s.X1 - s.X0, s.Y1 - s.Y0) && s.Z1 > s.Z0);

    /// <summary>
    /// A casing round a pile: a foundation or column named casing, liner or pipe, however short (a steel "Pipe-Column"
    /// casing is often only a few times its width tall, so it is not "three times taller than wide"; bug 147).
    /// </summary>
    public static bool IsCasing(Side s) => PileCategories.Contains(s.Category, StringComparer.OrdinalIgnoreCase)
        && !Has(s, "pile cap", "pilecap", "pile_cap", "pile-cap") && Has(s, "casing", "liner", "pipe");

    public static bool IsBlinding(Side s) => Has(s, "blinding", "lean concrete", "lean conc");

    /// <summary>A floor standing for a dredge or seabed level, not concrete.</summary>
    public static bool IsDredgeLevel(Side s) => Has(s, "dredg", "seabed", "sea bed");

    private static bool PlanInside(Side inner, Side outer, double tol) =>
        inner.X0 >= outer.X0 - tol && inner.Y0 >= outer.Y0 - tol && inner.X1 <= outer.X1 + tol && inner.Y1 <= outer.Y1 + tol;

    /// <summary>
    /// Why a pair overlaps by design, or null (rules in order):
    /// pile_casing: a pile in its own casing (same model, both piles, of different types so a duplicated pile still
    /// clashes, one inside the other in plan, and the same pair mark such as "Column Location Mark" or one named casing/pipe);
    /// pile_blinding: a pile or casing through the blinding;
    /// pile_embed: a pile or casing head up to embed into the slab above it (embed 0 = off);
    /// dredge_level: anything against a floor standing for a dredge or seabed level.
    /// </summary>
    public static string? ByDesign(Side a, Side b, IReadOnlyCollection<string> rules, double tol, double embed = 0)
    {
        // A casing counts as a pile here, so a pile in its own short casing and a casing head in the deck are by design (bug 147).
        bool pa = IsPile(a) || IsCasing(a), pb = IsPile(b) || IsCasing(b);
        if (rules.Contains(PileCasing) && pa && pb && a.Model == b.Model && a.TypeId != b.TypeId
            && (a.PairMark.Trim().Length > 0 && string.Equals(a.PairMark.Trim(), b.PairMark.Trim(), StringComparison.OrdinalIgnoreCase) || IsCasing(a) != IsCasing(b))
            && (PlanInside(a, b, tol) || PlanInside(b, a, tol)))
            return PileCasing;
        if (rules.Contains(PileBlinding) && (pa && IsBlinding(b) || pb && IsBlinding(a)))
            return PileBlinding;
        if (rules.Contains(PileEmbed) && embed > 0)
        {
            static bool Into(Side pile, Side slab, double embed, double tol) =>
                SlabCategories.Contains(slab.Category, StringComparer.OrdinalIgnoreCase) && !IsPile(slab)
                && pile.Z1 >= slab.Z0 - tol && pile.Z1 <= slab.Z0 + embed + tol && pile.Z0 < slab.Z0;
            if (pa && Into(a, b, embed, tol) || pb && Into(b, a, embed, tol)) return PileEmbed;
        }
        if (rules.Contains(DredgeLevel) && (IsDredgeLevel(a) || IsDredgeLevel(b)))
            return DredgeLevel;
        return null;
    }

    /// <summary>One element of a clash row in the workbook.</summary>
    internal sealed record Item(string Category, string FamilyType, string Mark, string Level, string Value, string Source, long Id);

    /// <summary>One clash (or by-design pair) for the workbook. Note says why a pair was skipped.</summary>
    internal sealed record Row(string Kind, Item A, Item B, double Overlap, double X, double Y, double Z, string Note = "", string Opening = "");

    /// <summary>
    /// Pipes, conduits, ducts, cable trays and their fittings, and electrical/plumbing/mechanical equipment (manholes,
    /// handholes): through a slab or wall they are fine where it has an opening for them (asked 2026-12-09).
    /// </summary>
    public static readonly IReadOnlyList<string> Services =
    [
        "Pipes", "Pipe Fittings", "Pipe Accessories", "Flex Pipes", "Conduits", "Conduit Fittings", "Ducts", "Duct Fittings", "Duct Accessories",
        "Flex Ducts", "Cable Trays", "Cable Tray Fittings", "Electrical Equipment", "Mechanical Equipment", "Plumbing Fixtures",
    ];

    /// <summary>Elements a service runs through: these get the opening check.</summary>
    public static readonly IReadOnlyList<string> Hosts =
        ["Floors", "Walls", "Structural Foundations", "Structural Framing", "Roofs", "Ceilings"];

    public const string NoOpening = "no opening", VoidNotCutting = "opening void near, does not cut this element",
        OutsideOpening = "opening there, item runs outside it", TightOpening = "opening there, tight fit";

    /// <summary>
    /// What the opening check says about a service through a slab: openings cutting that slab near the clash (cut), others
    /// near it (near), and how deep the service still runs in concrete. The clash solids are already the cut slab, so a
    /// clash means concrete; a shallow one beside an opening is a tight fit.
    /// </summary>
    public static string OpeningResult(int cut, int near, double depth, double tight) =>
        cut > 0 ? (depth < tight ? TightOpening : OutsideOpening) : near > 0 ? VoidNotCutting : NoOpening;

    public const string OpeningTight = "opening_tight";

    /// <summary>A check's results for the workbook: its name, what it compared, its clashes, and the pairs skipped by design.</summary>
    internal sealed record Check(string Name, string Compared, IReadOnlyList<Row> Clashes, IReadOnlyList<Row> Skipped, string Notes);

    /// <summary>The words for an element in the workbook: "Category Family: Type (id N, mark M, in Link)".</summary>
    public static string Words(Item i) =>
        $"{i.Category} {i.FamilyType} (id {i.Id}" + (i.Mark.Length > 0 ? $", mark {i.Mark}" : "") + (i.Source is "this model" or "" ? "" : $", in {i.Source}") + ")";

    /// <summary>What is wrong, in a few words.</summary>
    public static string Problem(Row r) => r.Opening switch
    {
        NoOpening => "No opening in the " + Lower(r.B.Category),
        VoidNotCutting => "Opening void there but it does not cut this " + Lower(r.B.Category),
        OutsideOpening => "Opening there but the item runs outside it",
        _ => r.Kind switch
        {
            "clearance" => "Closer than the clearance",
            "void" => "Runs into a void that does not cut it",
            _ => $"{r.A.Category} overlaps {Lower(r.B.Category)}",
        },
    };

    private static string Lower(string category) => category.Length == 0 ? "element" : category.ToLowerInvariant().TrimEnd('s');

    /// <summary>
    /// The workbook asked for (2026-12-09: "just an excel sheet with everything in it"): ONE sheet, one row per real
    /// clash. A pipe, conduit or manhole through several slab pieces is one row listing them all, with its deepest overlap.
    /// By-design pairs are not in it (the tool's answer counts them). Columns: check, problem, element, what it clashes
    /// with, level, the where parameter, overlap, location.
    /// </summary>
    public static List<OfficeXlsx.Sheet> Workbook(IReadOnlyList<Check> checks, string valueColumn, string unit, string title)
    {
        var lines = new List<(string check, string problem, Item a, List<Item> with, double overlap, Row at)>();
        foreach (var c in checks)
        {
            foreach (var g in c.Clashes.Where(r => r.Opening.Length > 0).GroupBy(r => (r.A.Source, r.A.Id, r.Opening)))
                lines.Add((c.Name, Problem(g.First()), g.First().A, g.Select(r => r.B).ToList(), g.Max(r => r.Overlap), g.First()));
            foreach (var r in c.Clashes.Where(r => r.Opening.Length == 0))
                lines.Add((c.Name, Problem(r), r.A, [r.B], r.Overlap, r));
        }
        var many = checks.Count > 1;
        var v = valueColumn.Length > 0 ? valueColumn : "";
        var cols = new List<string> { "No" };
        if (many) cols.Add("Check");
        cols.AddRange(["Problem", "Element", "Clashes with", "Level"]);
        if (v.Length > 0) cols.Add(v);
        cols.AddRange([$"Overlap ({unit})", "X", "Y", "Z"]);
        var rows = lines.Select((l, i) =>
        {
            var cells = new List<object?> { i + 1 };
            if (many) cells.Add(l.check);
            cells.AddRange([l.problem, Words(l.a), string.Join("; ", l.with.Select(Words)), l.a.Level.Length > 0 ? l.a.Level : l.with[0].Level]);
            if (v.Length > 0) cells.Add(l.a.Value.Length > 0 ? l.a.Value : l.with.Select(w => w.Value).FirstOrDefault(x => x.Length > 0) ?? "");
            cells.AddRange([l.overlap, l.at.X, l.at.Y, l.at.Z]);
            return new OfficeXlsx.Row(cells);
        }).ToList();
        var formats = cols.Select(c => c == "No" ? "integer" : c.StartsWith("Overlap") || c is "X" or "Y" or "Z" ? "decimal" : "text").ToList();
        var widths = cols.Select(c => c switch { "Element" or "Clashes with" => 60.0, "Problem" => 40, "Check" => 20, _ => 0 }).ToList();
        return [new OfficeXlsx.Sheet("Clashes", title, cols, rows, formats, widths, Landscape: true)];
    }

    /// <summary>The words for a by-design rule.</summary>
    public static string Reason(string rule) => rule switch
    {
        PileCasing => "pile in its own casing",
        PileBlinding => "pile through blinding",
        PileEmbed => "pile head embedded in the slab",
        DredgeLevel => "dredge or seabed level floor",
        OpeningTight => "service in its opening, tight fit",
        _ => rule,
    };

    /// <summary>A CSV line per clash, as earlier versions wrote (kept for the csv option).</summary>
    public static string Csv(Check c, string valueColumn)
    {
        static string Q(string s) => s.IndexOfAny([',', '"', '\n']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        static string N(double d) => Math.Round(d, 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var v = valueColumn.Length > 0 ? valueColumn : "Filter value";
        var sb = new StringBuilder($"No,Kind,Opening,Overlap,Category A,Family: Type A,Mark A,Level A,{Q(v)} A,Model A,Id A,Category B,Family: Type B,Mark B,Level B,{Q(v)} B,Model B,Id B,X,Y,Z\n");
        var i = 0;
        foreach (var r in c.Clashes)
            sb.AppendLine(string.Join(",", ++i, r.Kind, Q(r.Opening), N(r.Overlap),
                Q(r.A.Category), Q(r.A.FamilyType), Q(r.A.Mark), Q(r.A.Level), Q(r.A.Value), Q(r.A.Source), r.A.Id,
                Q(r.B.Category), Q(r.B.FamilyType), Q(r.B.Mark), Q(r.B.Level), Q(r.B.Value), Q(r.B.Source), r.B.Id,
                N(r.X), N(r.Y), N(r.Z)));
        return sb.ToString();
    }
}
