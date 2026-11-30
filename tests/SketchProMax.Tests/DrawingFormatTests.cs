using SketchProMax.Tools;
using F = SketchProMax.Tools.DrawingFormat;
using Std = SketchProMax.Tools.DrawingStandard;

/// <summary>
/// The drawing format of a reference set (bug 142): views paired with the reference view of their kind, what makes them
/// look different, issued PDF pages paired by drawing number, and the format kept with the drawing standard. No Revit
/// here: the looks are made up the way DrawingFormatTool reads them. Names are made up too.
/// </summary>
internal static class DrawingFormatTests
{
    private static F.ViewLook Section(long id, string name, int scale = 75, string template = "", params F.FilterLook[] filters) => new()
    {
        Id = id, Name = name, Kind = "section", Scale = scale, Template = template, DetailLevel = "Fine", PhaseFilter = "Show Complete",
        Filters = filters.ToList(), ViewportType = "Title w Line", TitleBlock = "A1 Sheet: Final", Sheet = "SC-301",
    };

    private static F.FilterLook Filter(string name, string over, bool visible = true) => new() { Name = name, Over = over, Visible = visible };

    public static void Run(Action<string, bool, string> check)
    {
        var reference = new F.Reference { Model = "Harbour A", Path = @"C:\models\Harbour A.rvt" };
        var armour = Filter("Rock armour", "cut Solid fill 120.120.120");
        var fill = Filter("Quarry fill", "cut Sand 200.180.120");
        F.Learn(reference, [
            Section(1, "BERTH 1 DESIGN SECTION 1 CROSS SECTION", 75, "", armour, fill),
            Section(2, "BERTH 1 PILE DETAIL", 20),
            new F.ViewLook { Id = 3, Name = "BERTH 1 OVERALL PLAN", Kind = "plan", Scale = 300 },
        ]);
        check("format: looks are kept per kind of view", reference.Looks["section"].Count == 2 && reference.Looks["plan"].Count == 1, "");
        F.Learn(reference, [Section(1, "BERTH 1 DESIGN SECTION 1 CROSS SECTION", 75, "", armour, fill)]);
        check("format: a view learned again replaces its look", reference.Looks["section"].Count(l => l.Id == 1) == 1, "");

        // Pairing: same kind, then scale, then words of the name.
        var target = Section(10, "ZONE Q SECTION 4 CROSS SECTION", 75);
        check("pair: a cross section pairs with the reference's cross section, not its pile detail", F.Pair(target, reference)?.Id == 1, F.Pair(target, reference)?.Name ?? "none");
        check("pair: a detail at 1:20 pairs with the detail at 1:20", F.Pair(Section(11, "CAPPING DETAIL", 20), reference)?.Id == 2, "");
        check("pair: no reference view of that kind", F.Pair(new F.ViewLook { Kind = "elevation", Name = "ELEVATION A" }, reference) is null, "");
        check("words: numbers and filler words are left out", F.Words("BERTH 12 - PILE LAYOUT PLAN (copy 1)").SetEquals(["PILE", "LAYOUT", "PLAN"]), string.Join(",", F.Words("BERTH 12 - PILE LAYOUT PLAN (copy 1)")));

        // A poor section: other template, grey (no filters), its own extra colour, shown categories, crop frame, other title.
        var poor = Section(12, "ZONE Q SECTION 2", 50, "Concept sections", Filter("Old check colours", "cut Solid fill 255.0.0"));
        poor.DetailLevel = "Medium";
        poor.PhaseFilter = "Show All";
        poor.Hidden = [];
        poor.ViewportType = "No Title";
        poor.CropShown = true;
        poor.TemporaryHide = true;
        poor.Categories["Floors"] = "cut Solid fill 0.255.0";
        var refLook = reference.Looks["section"].First(l => l.Id == 1);
        refLook.Hidden = ["Topography", "Grids"];
        var issues = F.Compare(poor, refLook);
        bool Says(string what, string fix = "") => issues.Any(i => i.What.Contains(what) && i.Fix.Contains(fix));
        check("compare: template, scale, detail level and phase filter", Says("View template is 'Concept sections'") == false && Says("Scale is 1:50", "set_scale") && Says("Detail level is Medium") && Says("Phase filter is 'Show All'", "stacks"),
            string.Join(" | ", issues.Select(i => i.What)));
        check("compare: the reference's filters missing, with their colours", Says("Filter 'Rock armour' (cut Solid fill 120.120.120) is not on this view", "action=apply") && Says("Filter 'Quarry fill'"), "");
        check("compare: this view's own colour filter is named, to keep only when mapped", Says("Filter 'Old check colours'", "filter_map"), "");
        check("compare: category colours the reference doesn't set", Says("Floors is overridden here"), "");
        check("compare: categories the reference hides that show here", Says("Shows Grids, Topography, which the reference view hides", "hides them"), "");
        check("compare: view title, crop frame and temporary hide", Says("View title on the sheet is 'No Title'") && Says("crop region frame") && Says("Temporary hide/isolate"), "");

        var templated = Section(13, "ZONE Q SECTION 3", 75, "Concept sections");
        var withTemplate = Section(14, "REF", 75, "Marine sections");
        check("compare: a template the reference uses is named with the fix", F.Compare(templated, withTemplate).Any(i => i.What.Contains("View template is 'Concept sections'; the reference view uses 'Marine sections'") && i.Fix.Contains("copies the template")), "");

        // Same look, but the copied filter's rule catches nothing here: the set comes out grey.
        var copied = Section(15, "ZONE Q SECTION 5", 75, "", armour, fill);
        copied.Hidden = ["Grids", "Topography"];
        check("compare: the same look matches", F.Compare(copied, refLook).Count == 0, string.Join(" | ", F.Compare(copied, refLook).Select(i => i.What)));
        var grey = F.Compare(copied, refLook, new Dictionary<string, int> { ["Rock armour"] = 0, ["Quarry fill"] = 12 });
        check("compare: a filter that catches nothing here is named, with how to colour this project's elements",
            grey.Count == 1 && grey[0].What.Contains("'Rock armour'") && grey[0].What.Contains("catches nothing") && grey[0].Fix.Contains("filter_map"), string.Join(" | ", grey.Select(i => i.What)));

        reference.ObjectStyles["Structural Framing"] = "proj 2, cut 5, colour 0.0.0, pattern Solid";
        var styles = F.CompareStyles(new Dictionary<string, string> { ["Structural Framing"] = "proj 1, cut 3, colour 0.0.0, pattern Solid", ["Walls"] = "x" }, reference);
        check("object styles: a category drawn otherwise is named", styles.Count == 1 && styles[0].What.Contains("Structural Framing"), "");

        // Issued PDFs: paired by drawing number, else the nearest in the same series.
        check("drawing number: from a long PDF name with its revision", F.DrawingNumber("P100-0100D-FD-HBA-05-SC-301-03.pdf") == "301", F.DrawingNumber("P100-0100D-FD-HBA-05-SC-301-03.pdf"));
        check("drawing number: from short sheet numbers", F.DrawingNumber("ZQ-SC-112") == "112" && F.DrawingNumber("S-12") == "12" && F.DrawingNumber("GA") == "", F.DrawingNumber("ZQ-SC-112"));
        var pages = new List<F.PageRef>
        {
            new() { File = "HBA-05-SC-100-02.pdf", Number = "100" },
            new() { File = "HBA-05-SC-301-03.pdf", Number = "301" },
            new() { File = "HBA-05-SC-302-03.pdf", Number = "302" },
            new() { File = "HBA-05-SC-401-03.pdf", Number = "401" },
        };
        check("page: the same drawing number", F.PairPage("ZQ-SC-301", pages)?.Number == "301", "");
        check("page: a section numbered 305 pairs with the nearest section, never a plan", F.PairPage("ZQ-SC-305", pages)?.Number == "302", F.PairPage("ZQ-SC-305", pages)?.Number ?? "none");
        check("page: no page of that series", F.PairPage("ZQ-SC-701", pages) is null && F.PairPage("GA", pages) is null, "");

        // Kept with the drawing standard, read back case-blind, and the format for every project.
        reference.Pages = pages;
        var standard = new Std.Standard { Name = "Harbour A", Format = reference, Models = ["m1"], Default = true };
        var other = new Std.Standard { Name = "Other", Models = ["m2"] };
        var all = Std.Parse(Std.Write(new Dictionary<string, Std.Standard> { [standard.Name] = standard, [other.Name] = other }));
        var back = all["harbour a"].Format;
        check("file: the format is written and read back with the standard",
            back is not null && back.Looks["SECTION"].Count == 2 && back.Looks["section"].First(l => l.Id == 1).Filters.Count == 2 && back.Pages.Count == 4 && back.ObjectStyles.ContainsKey("structural framing"), Std.Write(all).Length.ToString());
        check("file: a standard with no format reads back without one", all["Other"].Format is null, "");
        check("file: a model without a format of its own uses the one for all projects", Std.For(all, "m3")?.Name == "Harbour A" && Std.For(all, "m2")?.Name == "Other", "");
        check("file: an old file without formats still reads", Std.Parse("[{\"Name\":\"Old\",\"Models\":[\"m1\"]}]")["Old"].Format is null, "");
        check("file: a format with nulls is tidied", F.Tidy(new F.Reference { Looks = null!, Pages = null!, Materials = null!, ObjectStyles = null!, Copied = null! }) is { Looks.Count: 0, Pages.Count: 0, Copied.Count: 0 }, "");
        var summary = System.Text.Json.JsonSerializer.Serialize(F.Summary(back!));
        check("summary: per kind, the colours and the issued pages", summary.Contains("Rock armour: cut Solid fill 120.120.120") && summary.Contains("100, 301, 302, 401"), summary);
    }

    /// <summary>The tool changes the model in one undo, is in the registry, and the chat is told to use it on every drawing.</summary>
    public static void RunSources(string root, Action<string, bool, string> check)
    {
        string Read(string path) => File.ReadAllText(Path.Combine(root, path));
        var tool = Read("src/SketchProMax/Tools/DrawingFormatTool.cs");
        check("match_drawing_format: one transaction, a sub-transaction per view, and can be stopped",
            tool.Contains("StartTransaction(doc, \"Match drawing format\")") && tool.Contains("new SubTransaction(doc)") && tool.Contains("CancelPoint.ThrowIfRequested()"), "");
        check("match_drawing_format: the reference model is opened detached and closed without saving",
            tool.Contains("DetachAndPreserveWorksets") && tool.Contains("reference.Close(false)"), "");
        check("match_drawing_format: a same-named template of this model is kept, renamed", tool.Contains("(before format)"), "");
        check("match_drawing_format: registered", Read("src/SketchProMax/Tools/ToolRegistry.cs").Contains("new DrawingFormatTool()"), "");
        check("prompt: drawings follow the reference set and every picture pair is looked at",
            Read("src/SketchProMax/Agent/SystemPrompt.cs").Contains("match_drawing_format action=show") && Read("src/SketchProMax/Chat/ClaudeCli.cs").Contains("match_drawing_format action=apply")
            && Read("src/SketchProMax/Chat/JobChecks.cs").Contains("match_drawing_format action=check"), "");
    }
}
