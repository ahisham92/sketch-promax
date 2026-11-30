using System.Text.RegularExpressions;

namespace SketchProMax.Tools;

/// <summary>
/// The drawing format of a reference set (another project whose drawings the user calls neat, such as an earlier port
/// project), so any project's drawings come out the same: per kind of view, how its example views look (view template,
/// filters and their colours, category colours, hidden categories, detail level, scale, viewport type, title block),
/// the model's object styles (line weights and colours per category) and materials' cut and surface patterns. It is
/// kept with the drawing standard (DrawingStandard.Standard.Format), which already holds the annotation types, so one
/// "learn" gives both. A target view is paired with the reference view of its kind that fits best and compared with it.
/// No Revit here, so the tests run it; DrawingFormatTool reads and changes the models (bug 142).
/// </summary>
internal static class DrawingFormat
{
    /// <summary>A view filter on a view: its name, whether it shows, and its overrides in words (DescribeOverrides).</summary>
    public sealed class FilterLook
    {
        public string Name { get; set; } = "";
        public bool Visible { get; set; } = true;
        public string Over { get; set; } = "";
    }

    /// <summary>How one view looks, in names and words that mean the same in any model.</summary>
    public sealed class ViewLook
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Sheet { get; set; } = "";
        public int Scale { get; set; }
        public string Template { get; set; } = "";
        public string DetailLevel { get; set; } = "";
        public string PhaseFilter { get; set; } = "";
        public List<FilterLook> Filters { get; set; } = [];
        /// <summary>Model categories this view overrides, with the override in words.</summary>
        public Dictionary<string, string> Categories { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Model categories this view hides (only those with elements in the model).</summary>
        public List<string> Hidden { get; set; } = [];
        public string ViewportType { get; set; } = "";
        public string TitleBlock { get; set; } = "";
        public bool CropShown { get; set; }
        public bool TemporaryHide { get; set; }
        /// <summary>The picture of the view (reference views only): kept on this PC for the side-by-side check.</summary>
        public string Image { get; set; } = "";
        /// <summary>The picture of the sheet the view is on (reference views only).</summary>
        public string SheetImage { get; set; } = "";
    }

    /// <summary>The reference set: where it came from and how its views look, per kind of view.</summary>
    public sealed class Reference
    {
        public string Path { get; set; } = "";
        public string Model { get; set; } = "";
        public string Learned { get; set; } = "";
        public string From { get; set; } = "";
        public Dictionary<string, List<ViewLook>> Looks { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Category line weights, colours and patterns ("proj 1, cut 3, colour 0.0.0, pattern Solid").</summary>
        public Dictionary<string, string> ObjectStyles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Materials seen in the example views, with their cut and surface patterns in words.</summary>
        public Dictionary<string, string> Materials { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Issued sheets kept as pictures (a PDF set such as a submission folder), for the side-by-side check.</summary>
        public List<PageRef> Pages { get; set; } = [];
        /// <summary>View templates already copied into a model ("model key|template"), so a second apply reuses them.</summary>
        public List<string> Copied { get; set; } = [];
    }

    /// <summary>One issued sheet from a PDF set: its file, its drawing number in the series ("301") and its picture on this PC.</summary>
    public sealed class PageRef
    {
        public string File { get; set; } = "";
        public string Number { get; set; } = "";
        public string Image { get; set; } = "";
    }

    private static readonly Regex Numbers = new(@"\d+", RegexOptions.Compiled);

    /// <summary>
    /// The drawing's number in its series, from a sheet number or a PDF's name: the last group of digits, or the one before
    /// it when the last is a revision ("N25185-0100D-FD-TIN-05-SC-301-03" is 301; "ZNY-SC-301" is 301; "S-12" is 12).
    /// </summary>
    public static string DrawingNumber(string sheet)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(sheet ?? "");
        var groups = Numbers.Matches(name).Cast<Match>().Select(m => m.Value).ToList();
        if (groups.Count == 0) return "";
        var last = groups[^1];
        // A revision is the short group after the drawing number ("-03", "-2"), with a longer number before it.
        if (groups.Count >= 2 && last.Length <= 2 && groups[^2].Length >= 3 && Regex.IsMatch(name, @"\d{3,}\D+\d{1,2}\D*$")) return groups[^2].TrimStart('0').PadLeft(1, '0');
        return last.TrimStart('0').PadLeft(1, '0');
    }

    /// <summary>
    /// The issued page a sheet is compared with: the same drawing number ("301" with "301"), else the same series and the
    /// nearest number in it (a "305" section with the "301" or "302" sections, never with a "101" plan). Null when none fits.
    /// </summary>
    public static PageRef? PairPage(string sheetNumber, IReadOnlyList<PageRef> pages)
    {
        var mine = DrawingNumber(sheetNumber);
        if (mine.Length == 0 || pages.Count == 0) return null;
        var same = pages.Where(p => p.Number == mine).OrderBy(p => p.File, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (same is not null) return same;
        if (mine.Length < 3 || !int.TryParse(mine, out var n)) return null;
        return pages.Where(p => p.Number.Length == mine.Length && p.Number[0] == mine[0] && int.TryParse(p.Number, out _))
            .OrderBy(p => Math.Abs(int.Parse(p.Number) - n)).ThenBy(p => p.File, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
    }

    /// <summary>The most example views kept per kind of view.</summary>
    public const int MaxLooksPerKind = 8;

    /// <summary>Adds views to the reference (a view learned again replaces its earlier look).</summary>
    public static void Learn(Reference reference, IEnumerable<ViewLook> looks)
    {
        foreach (var look in looks)
        {
            if (look.Kind.Length == 0) continue;
            if (!reference.Looks.TryGetValue(look.Kind, out var list)) reference.Looks[look.Kind] = list = [];
            list.RemoveAll(l => l.Id == look.Id);
            list.Add(look);
            if (list.Count > MaxLooksPerKind) list.RemoveRange(0, list.Count - MaxLooksPerKind);
        }
    }

    private static readonly Regex Word = new("[A-Za-z]{3,}", RegexOptions.Compiled);
    private static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase) { "the", "and", "view", "copy", "sheet", "zone", "berth" };

    /// <summary>The words of a view name that say what it shows ("SECTION", "PLAN", "PILES"), without numbers or filler.</summary>
    public static HashSet<string> Words(string name) =>
        new(Word.Matches(name ?? "").Cast<Match>().Select(m => m.Value.ToUpperInvariant()).Where(w => !Common.Contains(w)), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The reference view a target view is compared with: the same kind, then the same scale, then the most words of its name in
    /// common (a "PILE LAYOUT PLAN" with the reference's pile layout). Null when the reference has no view of that kind.
    /// </summary>
    public static ViewLook? Pair(ViewLook target, Reference reference)
    {
        if (!reference.Looks.TryGetValue(target.Kind, out var list) || list.Count == 0) return null;
        var words = Words(target.Name);
        return list
            .OrderByDescending(r => (r.Scale == target.Scale ? 3 : 0) + Words(r.Name).Count(words.Contains))
            .ThenBy(r => Math.Abs(Math.Log(Math.Max(1, r.Scale)) - Math.Log(Math.Max(1, target.Scale))))
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    /// <summary>
    /// What makes the target view look different from its reference view, each with what to do. <paramref name="hits"/> is the
    /// number of elements each of the target's filters catches in the view (null when not counted): a filter copied from the
    /// reference whose rule catches nothing here gives no colour, which is how a set ends up grey.
    /// </summary>
    public static List<DrawingStandard.Issue> Compare(ViewLook target, ViewLook reference, IReadOnlyDictionary<string, int>? hits = null)
    {
        var issues = new List<DrawingStandard.Issue>();
        void Add(string what, string fix) => issues.Add(new DrawingStandard.Issue(what, fix));
        var apply = $"match_drawing_format action=apply view_ids [{target.Id}]";

        if (reference.Template.Length > 0 && !string.Equals(target.Template, reference.Template, StringComparison.OrdinalIgnoreCase))
            Add(target.Template.Length == 0 ? $"No view template; the reference view uses '{reference.Template}'." : $"View template is '{target.Template}'; the reference view uses '{reference.Template}'.",
                apply + " (copies the template across and applies it).");
        if (reference.Scale > 0 && target.Scale > 0 && target.Scale != reference.Scale)
            Add($"Scale is 1:{target.Scale}; the reference view is 1:{reference.Scale}.", "Keep it when the sheet needs this scale; else set_scale=true in apply.");
        if (reference.DetailLevel.Length > 0 && !string.Equals(target.DetailLevel, reference.DetailLevel, StringComparison.OrdinalIgnoreCase))
            Add($"Detail level is {target.DetailLevel}; the reference view is {reference.DetailLevel}.", apply + ".");
        if (reference.PhaseFilter.Length > 0 && target.PhaseFilter.Length > 0 && !string.Equals(target.PhaseFilter, reference.PhaseFilter, StringComparison.OrdinalIgnoreCase))
            Add($"Phase filter is '{target.PhaseFilter}'; the reference view uses '{reference.PhaseFilter}'.", "Show only this view's phase the way the reference does (a phase filter showing everything stacks existing and new).");

        // Filters: the colours of the set. Same filter, same look; the reference's missing; this view's own extra.
        var mine = target.Filters.ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var f in reference.Filters)
        {
            if (!mine.TryGetValue(f.Name, out var have))
                Add($"Filter '{f.Name}' ({Look(f)}) is not on this view.", apply + ".");
            else if (have.Visible != f.Visible || !string.Equals(have.Over, f.Over, StringComparison.OrdinalIgnoreCase))
                Add($"Filter '{f.Name}' shows {Look(have)} here; the reference shows {Look(f)}.", apply + ".");
            else if (hits is not null && hits.TryGetValue(f.Name, out var n) && n == 0 && f.Visible && f.Over.Length > 0)
                Add($"Filter '{f.Name}' ({Look(f)}) catches nothing in this view: its rule fits the reference project's elements, not this one's.",
                    $"Say which elements here are '{f.Name}' (a parameter value, type or family) and colour them the same: create_view_filter with that rule, then match_drawing_format action=apply view_ids [{target.Id}] filter_map {{\"{f.Name}\": \"<new filter>\"}}.");
        }
        var theirs = new HashSet<string>(reference.Filters.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var f in target.Filters.Where(f => !theirs.Contains(f.Name) && f.Visible && f.Over.Length > 0))
            Add($"Filter '{f.Name}' ({Look(f)}) is not in the reference view.",
                "Keep it only when it gives this project's elements one of the reference's colours (then map it with filter_map); else remove it from the view.");

        // Category colours and lines the reference sets in the view itself.
        foreach (var c in reference.Categories)
        {
            if (!target.Categories.TryGetValue(c.Key, out var have) || !string.Equals(have, c.Value, StringComparison.OrdinalIgnoreCase))
                Add($"{c.Key}: {(have is null or "" ? "not overridden" : have)} here; the reference shows {c.Value}.", apply + ".");
        }
        foreach (var c in target.Categories.Where(c => !reference.Categories.ContainsKey(c.Key) && c.Value.Length > 0))
            Add($"{c.Key} is overridden here ({c.Value}); the reference view leaves it as is.", apply + ".");

        var hiddenThere = new HashSet<string>(reference.Hidden, StringComparer.OrdinalIgnoreCase);
        var hiddenHere = new HashSet<string>(target.Hidden, StringComparer.OrdinalIgnoreCase);
        var shown = hiddenThere.Where(h => !hiddenHere.Contains(h)).OrderBy(h => h, StringComparer.OrdinalIgnoreCase).ToList();
        if (shown.Count > 0) Add($"Shows {Names(shown)}, which the reference view hides.", apply + " (hides them).");
        var hidden = hiddenHere.Where(h => !hiddenThere.Contains(h)).OrderBy(h => h, StringComparer.OrdinalIgnoreCase).ToList();
        if (hidden.Count > 0) Add($"Hides {Names(hidden)}, which the reference view shows.", apply + " (shows them), unless the user hid them on purpose.");

        if (reference.ViewportType.Length > 0 && target.ViewportType.Length > 0 && !string.Equals(target.ViewportType, reference.ViewportType, StringComparison.OrdinalIgnoreCase))
            Add($"View title on the sheet is '{target.ViewportType}'; the reference uses '{reference.ViewportType}'.", apply + ".");
        if (reference.TitleBlock.Length > 0 && target.TitleBlock.Length > 0 && !string.Equals(target.TitleBlock, reference.TitleBlock, StringComparison.OrdinalIgnoreCase))
            Add($"Title block is '{target.TitleBlock}'; the reference sheet uses '{reference.TitleBlock}'.", "Keep this project's own title block unless the user asks for the reference's (apply title_block=true).");
        if (target.CropShown && !reference.CropShown)
            Add("The crop region frame shows; the reference hides it.", apply + ".");
        if (target.TemporaryHide)
            Add("Temporary hide/isolate is on, so the view prints differently from what it shows.", "Reset temporary hide/isolate, or make it permanent where the user wants it.");
        return issues;
    }

    /// <summary>Object styles (project-wide line weights and colours) that differ from the reference's, as category: theirs.</summary>
    public static List<DrawingStandard.Issue> CompareStyles(IReadOnlyDictionary<string, string> target, Reference reference)
    {
        var issues = new List<DrawingStandard.Issue>();
        foreach (var s in reference.ObjectStyles.OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase))
            if (target.TryGetValue(s.Key, out var have) && !string.Equals(have, s.Value, StringComparison.OrdinalIgnoreCase))
                issues.Add(new DrawingStandard.Issue($"Object style {s.Key}: {have}; the reference: {s.Value}.", "match_drawing_format action=apply (object_styles is on by default)."));
        return issues;
    }

    private static string Look(FilterLook f) => !f.Visible ? "hidden" : f.Over.Length == 0 ? "no override" : f.Over;

    private static string Names(List<string> names) =>
        string.Join(", ", names.Take(6)) + (names.Count > 6 ? $" and {names.Count - 6} more" : "");

    /// <summary>
    /// Overrides in words from their parts, the same way in any model: pattern names rather than ids. Each part is
    /// (what, value) such as ("cut fill", "Solid fill 128.128.128"); empty parts are left out, the order is kept.
    /// </summary>
    public static string Describe(IEnumerable<(string What, string Value)> parts) =>
        string.Join("; ", parts.Where(p => !string.IsNullOrWhiteSpace(p.Value)).Select(p => $"{p.What} {p.Value.Trim()}"));

    /// <summary>The reference in a few lines per kind of view, for the chat.</summary>
    public static object Summary(Reference r) => new
    {
        reference = r.Model,
        path = r.Path,
        learned = r.Learned,
        from = r.From,
        kinds = r.Looks.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Select(k => new
        {
            kind = k.Key,
            views = k.Value.Select(v => new
            {
                view = v.Name,
                sheet = v.Sheet.Length > 0 ? v.Sheet : null,
                scale = v.Scale > 0 ? "1:" + v.Scale : null,
                template = v.Template.Length > 0 ? v.Template : null,
                detail = v.DetailLevel,
                colours = v.Filters.Where(f => f.Visible && f.Over.Length > 0).Select(f => $"{f.Name}: {f.Over}")
                    .Concat(v.Categories.Select(c => $"{c.Key}: {c.Value}")).Take(20),
                hides = v.Hidden.Take(12),
                view_title = v.ViewportType.Length > 0 ? v.ViewportType : null,
                title_block = v.TitleBlock.Length > 0 ? v.TitleBlock : null,
            }),
        }),
        materials = r.Materials.OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase).Take(30).Select(m => $"{m.Key}: {m.Value}"),
        object_styles = r.ObjectStyles.Count,
        issued_pages = r.Pages.Count == 0 ? null : string.Join(", ", r.Pages.Select(p => p.Number).Distinct().OrderBy(n => n.PadLeft(6, '0'), StringComparer.Ordinal)),
    };

    /// <summary>A reference read from a file gets case-blind dictionaries again, and no nulls.</summary>
    public static Reference? Tidy(Reference? r)
    {
        if (r is null) return null;
        r.Path ??= ""; r.Model ??= ""; r.Learned ??= ""; r.From ??= "";
        var looks = new Dictionary<string, List<ViewLook>>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in r.Looks ?? [])
        {
            var list = (k.Value ?? []).Where(v => v is not null).ToList();
            foreach (var v in list)
            {
                v.Name ??= ""; v.Kind ??= k.Key; v.Sheet ??= ""; v.Template ??= ""; v.DetailLevel ??= ""; v.PhaseFilter ??= "";
                v.ViewportType ??= ""; v.TitleBlock ??= ""; v.Image ??= ""; v.SheetImage ??= "";
                v.Filters = (v.Filters ?? []).Where(f => f is { Name.Length: > 0 }).ToList();
                foreach (var f in v.Filters) f.Over ??= "";
                v.Categories = new Dictionary<string, string>(v.Categories ?? [], StringComparer.OrdinalIgnoreCase);
                v.Hidden ??= [];
            }
            looks[k.Key] = list;
        }
        r.Looks = looks;
        r.ObjectStyles = new Dictionary<string, string>(r.ObjectStyles ?? [], StringComparer.OrdinalIgnoreCase);
        r.Materials = new Dictionary<string, string>(r.Materials ?? [], StringComparer.OrdinalIgnoreCase);
        r.Pages = (r.Pages ?? []).Where(p => p is { File.Length: > 0 }).ToList();
        foreach (var p in r.Pages) { p.Number ??= DrawingNumber(p.File); p.Image ??= ""; }
        r.Copied = (r.Copied ?? []).Where(c => !string.IsNullOrEmpty(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return r;
    }
}
