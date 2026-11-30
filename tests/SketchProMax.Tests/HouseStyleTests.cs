using SketchProMax.Tools;
using H = SketchProMax.Tools.HouseStyle;

/// <summary>
/// The built-in office drawing standard (bug 142): the shipped file reads, a part is known by the words in its names in
/// priority order, each kind of view gets its own look, and the text, dimension and scale checks. No Revit here.
/// </summary>
internal static class HouseStyleTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var s = H.BuiltIn();
        check("house style: the built-in standard is in the add-in and reads", s.Roles.Count >= 10 && s.Regions.Count == 4 && s.Name.Length > 0, s.Name);
        check("house style: text Arial 2.5 mm, red dimensions with diagonal ticks, fine detail",
            s.Text.Font == "Arial" && s.Text.SizeMm == 2.5 && s.Dimensions.Colour == "255.0.0" && s.Dimensions.Tick == "Diagonal" && s.DetailLevel == "Fine" && s.GridsHalftone, "");
        check("house style: every colour in the file is r.g.b",
            s.Roles.SelectMany(r => new[] { r.Plan, r.Section, r.Elevation, r.PlanBackground, r.SectionBackground }).Where(c => c is not null).All(c => H.Rgb(c) is not null)
            && s.Regions.All(r => H.Rgb(r.Colour) is not null && H.Rgb(r.Background) is not null)
            && s.Categories.Values.SelectMany(v => v.Values).All(c => H.Rgb(c) is not null), "");
        check("house style: no client or firm names in the shipped file", s.From.IndexOf("Tin", StringComparison.OrdinalIgnoreCase) < 0, s.From);

        // Parts by their names, first role wins.
        string? Role(string cat, params string[] names) => H.RoleOf(s, cat, names)?.Name;
        check("role: a sheet pile wall is a sheet pile, not a concrete pile", Role("Walls", "AZ 26-700", "Basic Wall") == "Sheet piles" && Role("Structural Columns", "SHEET PILE AZ26") == "Sheet piles", Role("Structural Columns", "SHEET PILE AZ26") ?? "none");
        check("role: a steel tube pile before a concrete one", Role("Structural Columns", "STEEL PIPE PILE 1016") == "Steel tube piles", Role("Structural Columns", "STEEL PIPE PILE 1016") ?? "none");
        check("role: a bored pile is a concrete pile, by its type name", Role("Structural Columns", null!, "", "1200mm Bored Pile") == "Concrete piles", "");
        check("role: painted pile top is paint", Role("Structural Columns", "Pile paint") == "Paint", "");
        check("role: a fender by its family name, a ladder hidden in plan", Role("Generic Models", "SCN 1400 Fender") == "Fenders" && H.LookOf(H.RoleOf(s, "Generic Models", ["Ladder"])!, "plan").Hidden, "");
        check("role: a category the role doesn't cover isn't matched", Role("Doors", "FENDER") is null && Role("Floors", "Generic floor 300") is null, "");
        check("role: the crane stopper before the crane rail", Role("Generic Models", "CRANE STOPPER") == "Crane stoppers" && Role("Floors", "Crane rail A120") == "Crane rails", Role("Floors", "Crane rail A120") ?? "none");
        check("role: deck and beams by Mark or Comments", Role("Structural Framing", "B12", "Capping beam") == "Concrete deck and beams" && Role("Floors", "Deck slab 400") == "Concrete deck and beams", "");

        // Each kind of view gets its own look.
        var blinding = s.Roles.First(r => r.Name == "Blinding");
        check("look: blinding is red concrete hatch in sections, hidden in plans and elevations",
            H.LookOf(blinding, "section") is { Colour: "255.0.0", Pattern: "Concrete", Hidden: false } && H.LookOf(blinding, "plan").Hidden && H.LookOf(blinding, "elevation").Hidden, H.LookOf(blinding, "section").ToString());
        check("look: a detail draws like a section, a 3D view like an elevation, a legend gets nothing",
            H.KindFor("detail") == "section" && H.KindFor("3d") == "elevation" && H.KindFor("legend") == "" && H.LookOf(blinding, "legend").IsNothing, "");
        var armour = s.Roles.First(r => r.Name == "Rock armour and fill");
        check("look: rock armour is gravel on yellow, said plainly", H.LookOf(armour, "section").ToString() == "Gravel 128.0.0 on 255.255.0", H.LookOf(armour, "section").ToString());
        check("look: pits get a blue background in plan", H.LookOf(s.Roles.First(r => r.Name == "Pits"), "plan") is { Background: "0.128.255", IsNothing: false }, "");

        check("rgb: r.g.b reads, anything else doesn't", H.Rgb("190.195.200") == ((byte)190, (byte)195, (byte)200) && H.Rgb("300.0.0") is null && H.Rgb("") is null && H.Rgb(null) is null, "");
        check("revit colour: red + green*256 + blue*65536", DrawingFormatToolColour("255.0.0") == 255 && DrawingFormatToolColour("0.0.255") == 255 << 16 && DrawingFormatToolColour("x") == 0, "");
        check("text: Arial 2.5 and 2.0 are standard, Arial 3.0 and Calibri aren't",
            H.IsStandardText(s, "arial", 2.5) && H.IsStandardText(s, "Arial ", 2.02) && !H.IsStandardText(s, "Arial", 3.0) && !H.IsStandardText(s, "Calibri", 2.5), "");
        check("text: titles over 3.5 mm keep their size", H.IsBodyText(2.5) && H.IsBodyText(3.5) && !H.IsBodyText(5), "");
        check("scale: 1:75 section fine, 1:20 section named with the standard's", H.ScaleNote(s, "section", 75) == "" && H.ScaleNote(s, "section", 20).Contains("1:75 or 1:50") && H.ScaleNote(s, "legend", 20) == "", H.ScaleNote(s, "section", 20));

        var parsed = H.Parse("{\"name\":\"x\",\"roles\":[{\"role\":\"A\",\"words\":null,\"categories\":null}],\"scales\":null,\"categories\":null}");
        check("parse: nulls are tidied and keys are case-blind", parsed.Roles[0].Words.Count == 0 && parsed.Scales.Count == 0 && H.BuiltIn().Categories.ContainsKey("SECTION") && H.BuiltIn().Categories["section"].ContainsKey("floors"), "");
        var summary = System.Text.Json.JsonSerializer.Serialize(H.Summary(s));
        check("summary: the chat sees each part's look per kind of view", summary.Contains("Sheet piles") && summary.Contains("hidden") && summary.Contains("Waterside"), summary.Length.ToString());
    }

    /// <summary>The same sum DrawingFormatTool.RevitColour makes (that file needs Revit).</summary>
    private static int DrawingFormatToolColour(string rgb) => H.Rgb(rgb) is { } c ? c.R + (c.G << 8) + (c.B << 16) : 0;

    /// <summary>The tool routes to the built-in standard when nothing was learned, and the chat never asks which set to learn.</summary>
    public static void RunSources(string root, Action<string, bool, string> check)
    {
        string Read(string path) => File.ReadAllText(Path.Combine(root, path));
        var tool = Read("src/SketchProMax/Tools/DrawingFormatTool.cs");
        var house = Read("src/SketchProMax/Tools/DrawingFormatTool.House.cs");
        check("house: used when no reference set is learned", tool.Contains("is not { Format: not null }") && tool.Contains("HouseApply(doc, args)") && tool.Contains("HouseCheck(doc, args)"), "");
        check("house: one transaction, a sub-transaction per view, can be stopped",
            house.Contains("StartTransaction(doc, \"Apply the drawing standard\")") && house.Contains("new SubTransaction(doc)") && house.Contains("CancelPoint.ThrowIfRequested()"), "");
        check("house: the shipped file is embedded", Read("src/SketchProMax/SketchProMax.csproj").Contains("LogicalName=\"SketchProMax.drawing-house-style.json\""), "");
        check("house: the colour sum in the tool is the one tested", house.Contains("c.R + (c.G << 8) + (c.B << 16)"), "");
        check("prompt: no question about which set to learn when the built-in standard applies",
            Read("src/SketchProMax/Agent/SystemPrompt.cs").Contains("never ask which set to learn") && Read("src/SketchProMax/Chat/ClaudeCli.cs").Contains("never ask which set to learn"), "");
        var standardTool = Read("src/SketchProMax/Tools/DrawingStandardTool.cs");
        var prompts = Read("src/SketchProMax/Agent/SystemPrompt.cs") + standardTool + tool;
        check("bug 143: with nothing learned, drawing_standard show gives the built-in standard and nothing tells the chat to ask which sheets to learn",
            standardTool.Contains("HouseStyle.Summary(HouseStyle.BuiltIn())") && !prompts.Contains("Ask the user which issued sheets") && !prompts.Contains("ask once which issued sheets")
            && !prompts.Contains("Ask the user once which project's drawings") && prompts.Contains("never ask which sheets to learn from"), "");
    }
}
