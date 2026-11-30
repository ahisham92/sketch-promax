using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SketchProMax.Tools;

/// <summary>
/// The office's built-in drawing standard (Data/drawing-house-style.json), read from an issued port submission set the
/// user calls neat, so every project's drawings follow it without being taught: per kind of view, the colour each part
/// gets (concrete light grey, piles steel blue, sheet piles dark grey, fenders near black...), which parts a plan hides,
/// the text and dimension style, detail level, scales and the water, tidal, earth and seabed hatches. A part is known
/// by words in its Mark, Comments, Type or Family name. match_drawing_format applies it when no reference set was
/// learned (bug 142). No Revit here, so the tests run it.
/// </summary>
internal static class HouseStyle
{
    public sealed class Text
    {
        [JsonPropertyName("font")] public string Font { get; set; } = "Arial";
        [JsonPropertyName("size_mm")] public double SizeMm { get; set; } = 2.5;
        [JsonPropertyName("small_size_mm")] public double SmallSizeMm { get; set; } = 2.0;
        [JsonPropertyName("colour")] public string Colour { get; set; } = "0.0.0";
        [JsonPropertyName("transparent")] public bool Transparent { get; set; } = true;
    }

    public sealed class Dims
    {
        [JsonPropertyName("font")] public string Font { get; set; } = "Arial";
        [JsonPropertyName("size_mm")] public double SizeMm { get; set; } = 2.5;
        [JsonPropertyName("colour")] public string Colour { get; set; } = "255.0.0";
        [JsonPropertyName("tick")] public string Tick { get; set; } = "Diagonal";
    }

    public sealed class Region
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("pattern")] public string Pattern { get; set; } = "";
        [JsonPropertyName("colour")] public string Colour { get; set; } = "";
        [JsonPropertyName("background")] public string Background { get; set; } = "";
        [JsonPropertyName("use")] public string Use { get; set; } = "";
    }

    /// <summary>One part of a structure and how it is drawn in each kind of view.</summary>
    public sealed class Role
    {
        [JsonPropertyName("role")] public string Name { get; set; } = "";
        [JsonPropertyName("words")] public List<string> Words { get; set; } = [];
        [JsonPropertyName("categories")] public List<string> Categories { get; set; } = [];
        [JsonPropertyName("plan")] public string? Plan { get; set; }
        [JsonPropertyName("plan_pattern")] public string? PlanPattern { get; set; }
        [JsonPropertyName("plan_background")] public string? PlanBackground { get; set; }
        [JsonPropertyName("plan_hidden")] public bool PlanHidden { get; set; }
        [JsonPropertyName("section")] public string? Section { get; set; }
        [JsonPropertyName("section_pattern")] public string? SectionPattern { get; set; }
        [JsonPropertyName("section_background")] public string? SectionBackground { get; set; }
        [JsonPropertyName("elevation")] public string? Elevation { get; set; }
        [JsonPropertyName("elevation_hidden")] public bool ElevationHidden { get; set; }
        [JsonPropertyName("note")] public string? Note { get; set; }
    }

    public sealed class Style
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("from")] public string From { get; set; } = "";
        [JsonPropertyName("text")] public Text Text { get; set; } = new();
        [JsonPropertyName("dimensions")] public Dims Dimensions { get; set; } = new();
        [JsonPropertyName("detail_level")] public string DetailLevel { get; set; } = "Fine";
        [JsonPropertyName("grids_halftone")] public bool GridsHalftone { get; set; } = true;
        [JsonPropertyName("scales")] public Dictionary<string, List<int>> Scales { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        [JsonPropertyName("view_title")] public string ViewTitle { get; set; } = "";
        [JsonPropertyName("regions")] public List<Region> Regions { get; set; } = [];
        [JsonPropertyName("tide_lines")] public List<string> TideLines { get; set; } = [];
        /// <summary>Per kind of view, the colour a whole category gets (the parts no role names).</summary>
        [JsonPropertyName("categories")] public Dictionary<string, Dictionary<string, string>> Categories { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>In priority order: the first role whose words match a part wins.</summary>
        [JsonPropertyName("roles")] public List<Role> Roles { get; set; } = [];
    }

    /// <summary>How a part is drawn in a view: its fill colour and pattern ("" = solid), a background colour, or hidden.</summary>
    public sealed record Look(string? Colour, string Pattern, string? Background, bool Hidden)
    {
        public bool IsNothing => !Hidden && Colour is null && Background is null;
        public override string ToString() => Hidden ? "hidden" : string.Join(" ", new[] { Pattern.Length > 0 ? Pattern : "solid", Colour ?? "", Background is null ? "" : "on " + Background }.Where(x => x.Length > 0));
    }

    /// <summary>The kinds a role or category colour is given for: a detail or drafting view draws like a section.</summary>
    public static string KindFor(string viewKind) => viewKind switch
    {
        "plan" => "plan",
        "elevation" or "3d" => "elevation",
        "section" or "detail" => "section",
        _ => "",
    };

    public static Look LookOf(Role role, string viewKind) => KindFor(viewKind) switch
    {
        "plan" => new(role.Plan, role.PlanPattern ?? "", role.PlanBackground, role.PlanHidden),
        "elevation" => new(role.Elevation, "", null, role.ElevationHidden),
        "section" => new(role.Section, role.SectionPattern ?? "", role.SectionBackground, false),
        _ => new(null, "", null, false),
    };

    /// <summary>
    /// The role of a part from the words in its names (Mark, Comments, type, family, material), in priority order; null when no
    /// role's words are in them or its category isn't one the role covers.
    /// </summary>
    public static Role? RoleOf(Style style, string category, IEnumerable<string?> names)
    {
        var text = " " + string.Join(" | ", names.Where(n => !string.IsNullOrWhiteSpace(n))).ToUpperInvariant() + " ";
        return style.Roles.FirstOrDefault(r =>
            r.Categories.Contains(category, StringComparer.OrdinalIgnoreCase) && r.Words.Any(w => w.Length > 0 && text.Contains(w.ToUpperInvariant())));
    }

    /// <summary>"r.g.b" as three bytes; null when it isn't one.</summary>
    public static (byte R, byte G, byte B)? Rgb(string? text)
    {
        var parts = (text ?? "").Split('.');
        if (parts.Length != 3) return null;
        return byte.TryParse(parts[0], out var r) && byte.TryParse(parts[1], out var g) && byte.TryParse(parts[2], out var b) ? (r, g, b) : null;
    }

    /// <summary>Whether a text style is the standard's: its font and one of its two sizes, within 0.05 mm.</summary>
    public static bool IsStandardText(Style style, string font, double sizeMm) =>
        string.Equals(font?.Trim(), style.Text.Font, StringComparison.OrdinalIgnoreCase)
        && (Math.Abs(sizeMm - style.Text.SizeMm) < 0.05 || Math.Abs(sizeMm - style.Text.SmallSizeMm) < 0.05);

    /// <summary>Text that is a title or a big label (over 3.5 mm) keeps its size; smaller text takes the standard's.</summary>
    public static bool IsBodyText(double sizeMm) => sizeMm <= 3.5;

    /// <summary>Whether the view's scale is one the standard uses for its kind ("" when fine), else what it uses.</summary>
    public static string ScaleNote(Style style, string viewKind, int scale)
    {
        if (!style.Scales.TryGetValue(viewKind, out var scales) || scales.Count == 0 || scale <= 0 || scales.Contains(scale)) return "";
        return $"Scale is 1:{scale}; the standard draws {viewKind} views at {string.Join(" or ", scales.Select(s => "1:" + s))}.";
    }

    private static Style? _builtIn;

    /// <summary>The built-in standard (embedded in the add-in), read once.</summary>
    public static Style BuiltIn()
    {
        if (_builtIn is { } s) return s;
        using var stream = typeof(HouseStyle).Assembly.GetManifestResourceStream("SketchProMax.drawing-house-style.json");
        if (stream is null) return _builtIn = new Style { Name = "none" };
        using var reader = new StreamReader(stream);
        return _builtIn = Parse(reader.ReadToEnd());
    }

    public static Style Parse(string json)
    {
        var style = JsonSerializer.Deserialize<Style>(json) ?? new Style();
        style.Scales = new Dictionary<string, List<int>>(style.Scales ?? [], StringComparer.OrdinalIgnoreCase);
        style.Categories = (style.Categories ?? []).ToDictionary(k => k.Key, k => new Dictionary<string, string>(k.Value ?? [], StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        style.Roles ??= [];
        style.Regions ??= [];
        style.TideLines ??= [];
        foreach (var r in style.Roles) { r.Words ??= []; r.Categories ??= []; }
        return style;
    }

    /// <summary>The standard in a few lines, for the chat.</summary>
    public static object Summary(Style s) => new
    {
        standard = s.Name,
        from = s.From,
        text = $"{s.Text.Font} {s.Text.SizeMm} mm (small {s.Text.SmallSizeMm} mm), black, transparent",
        dimensions = $"{s.Dimensions.Font} {s.Dimensions.SizeMm} mm, red ({s.Dimensions.Colour}), {s.Dimensions.Tick} ticks",
        detail_level = s.DetailLevel,
        grids = s.GridsHalftone ? "halftone" : "normal",
        scales = s.Scales.Select(k => $"{k.Key} " + string.Join(" or ", k.Value.Select(v => "1:" + v))),
        view_title = s.ViewTitle,
        parts = s.Roles.Select(r => new
        {
            part = r.Name,
            plan = LookOf(r, "plan") is { IsNothing: false } p ? p.ToString() : null,
            section = LookOf(r, "section") is { IsNothing: false } x ? x.ToString() : null,
            elevation = LookOf(r, "elevation") is { IsNothing: false } e ? e.ToString() : null,
            note = r.Note,
        }),
        hatches = s.Regions.Select(r => $"{r.Name}: {r.Pattern} {r.Colour} on {r.Background} ({r.Use})"),
        tide_lines = s.TideLines,
    };
}
