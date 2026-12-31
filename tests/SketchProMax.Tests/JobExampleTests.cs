using System.Text.Json;
using SketchProMax.Tools;
using static SketchProMax.Tools.JobExample;

/// <summary>Every new job starts from the closest finished example and is held to it (bug 207). Made-up projects.</summary>
internal static class JobExampleTests
{
    private static IDictionary<string, JsonElement> Args(object o) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(o))!;

    public static void Run(Action<string, bool, string> check)
    {
        var berths = For("B4-6 piles plan sheets like B7", "Make the Berth 4, 5 and 6 piles plans like finished Berth 7.", null, null);
        check("example (bug 207): berth sheets like a finished berth start with the berth copy, check only, every target berth",
            berths is { Tool: FromBerth } && berths.Arguments.Contains("\"source_berth\": 7") && berths.Arguments.Contains("[4,5,6]") && berths.Arguments.Contains("check_only"), berths?.Call ?? "none");
        var named = For("Tags on 06-SC-101 like 07-SC-101", "Copy the tags of 07-SC-101 to Berth 6.", null, null);
        check("example (bug 207): the sheets the task names are the ones copied", named is { Tool: FromBerth } && named.Arguments.Contains("SC-101") && !named.Arguments.Contains("\"all\""), named?.Call ?? "none");
        var sheets = For("Dimension A-201 and A-202 like A-101", "Dimension the two new floor plans like A-101.", null, null);
        check("example (bug 207): any sheets like a finished sheet start with copy_sheet_like, one source per target",
            sheets is { Tool: Like } && sheets.Arguments.Contains("\"source_sheets\": [\"A-101\",\"A-101\"]") && sheets.Arguments.Contains("\"target_sheets\": [\"A-201\",\"A-202\"]"), sheets?.Call ?? "none");
        var zone = For("Zone B plans", "Annotate the Zone B plans like Zone A: tags, dimensions and grid heads.", null, null);
        check("example (bug 207): a zone, level or building like a finished one starts with copy_sheet_like by swapping its name",
            zone is { Tool: Like } && zone.Arguments.Contains("\"from\": \"ZONE A\"") && zone.Arguments.Contains("\"to\": \"ZONE B\""), zone?.Call ?? "none");
        var tools = new[] { new WorkedCode.ReadyTool("hide_grid_heads_inside_crop", "In one plan view hide every grid head whose end lies inside the crop", 4, default, "view_id (number)") };
        var tool = For("Hide grid heads inside crop on the slab plan", "Hide the grid heads inside the crop of the slab plan.", tools, null);
        check("example (bug 207): work a saved tool does starts with that tool", tool is { Tool: "hide_grid_heads_inside_crop" } && tool.Counts.Contains("run_learned_tool:hide_grid_heads_inside_crop") && tool.Arguments.Contains("view_id"), tool?.Call ?? "none");
        var recipe = (new JobRecipes.Recipe { Key = "k1", Title = "Pile marks by legend", Ended = new DateTime(2026, 12, 1) }, new JobRecipes.Step("run_revit_code", "marks", "{}"));
        var done = For("Pile marks by legend for the new berth", "Set the pile marks from the legend.", null, recipe);
        check("example (bug 207): work an earlier job did starts with its first step, by id", done is { Tool: "run_revit_code" } && done.Arguments.Contains("k1#1") && Counts(done, "run_revit_code", Args(new { from = "k1#1" })), done?.Call ?? "none");
        check("example (bug 207): nothing finished close: no first step", For("Answer a question", "How many piles are there?", tools, null) is null, "");
        check("example (bug 207): a check job's step is the copy (its one check); a check of other work has none",
            For("Check: B4-6 piles plans", "Check the Berth 4-6 piles plan sheets against Berth 7.", null, null, check: true) is { Tool: FromBerth } && For("Check: pile marks", "Check the pile marks.", tools, recipe, check: true) is null, "");
        check("example (bug 207): the first step survives being saved with its job", FirstStep.FromJson(berths!.ToJson()) == berths with { } || FirstStep.FromJson(berths.ToJson())?.Call == berths.Call, "");

        var step = berths;
        check("example (bug 207): before the first step, code and changes are refused with the ready call",
            Gate(step, "run_revit_code", Args(new { code = "x" }), false, out _) == Verdict.Refuse && Gate(step, "run_revit_query_code", null, false, out _) == Verdict.Refuse
            && Gate(step, "tag_elements_in_view", null, true, out _) == Verdict.Refuse && Refusal(step, "run_revit_code").Contains(step.Call), "");
        check("example (bug 207): looks and the step's own call run; the step counts as done",
            Gate(step, "sheet_readback", null, false, out _) == Verdict.Run && Gate(step, "list_types", null, false, out _) == Verdict.Run
            && Gate(step, FromBerth, null, true, out _) == Verdict.RunAndDone && Gate(step, Like, null, true, out _) == Verdict.RunAndDone, "");
        check("example (bug 207): a job that says why the example doesn't fit goes on, and the reason is kept; a word or two is not enough",
            Gate(step, "run_revit_code", Args(new { not_like_example = "these sheets have no berth 7 counterpart at all" }), false, out var why) == Verdict.RunSkipped && why!.StartsWith("these")
            && Gate(step, "run_revit_code", Args(new { not_like_example = "no" }), false, out _) == Verdict.Refuse
            && Without(Args(new { code = "x", not_like_example = "y" }))!.ContainsKey(NotLike) == false, "");

        var a = "var v = doc.GetElement(new ElementId(3409005)) as View;\nint hid = 0;\nforeach (var g in new FilteredElementCollector(doc, v.Id).OfClass(typeof(Grid)).Cast<Grid>())\n{\n  var crv = g.GetCurvesInView(DatumExtentType.ViewSpecific, v);\n  if (crv.Count == 0) continue;\n  if (g.IsBubbleVisibleInView(DatumEnds.End0, v)) { g.HideBubbleInView(DatumEnds.End0, v); hid++; }\n}\nreturn \"hidden bubbles=\" + hid + \" in BERTH 4\";";
        var b = a.Replace("3409005", "3411288").Replace("BERTH 4", "BERTH 5");
        var c = "var walls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).ToElements();\nvar total = 0.0;\nforeach (var w in walls) { var p = w.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED); if (p != null) total += p.AsDouble(); }\nreturn new { count = walls.Count, area = total * 0.092903, note = \"walls area in square metres for the whole model\" };";
        var steps = new Steps();
        steps.Worked(a);
        var once = steps.Repeats(b);
        steps.Worked(b);
        var twice = steps.Repeats(a.Replace("3409005", "3411372").Replace("BERTH 4", "BERTH 6"));
        check("example (bug 207): the same code with only ids and names changed is one step; after two runs the third is for all the rest",
            once is { Runs: 1 } && twice is { Runs: 2 } && twice.Value.FirstCode == a && steps.Repeats(c) is null && steps.Repeats("return 1;") is null
            && SameStepRefusal("run_revit_code", KeptRun.Ran.IdOf(a), 2).Contains("each=") && KeptRun.Ran.IdOf(a).StartsWith("r") && IdOf(a) == KeptRun.Ran.IdOf(a), $"{once} {twice}");

        var sw = BerthSheetCopyMath.Swap.Of([("ZONE A", "ZONE B"), ("-A-", "-B-")]);
        check("names (bug 207): words swap where they stand alone, upper case kept, several at once",
            sw.Apply("ZONE A - LEVEL 1 PLAN") == "ZONE B - LEVEL 1 PLAN" && sw.Apply("ZONE AB PLAN") == "ZONE AB PLAN" && sw.Apply("P-A-101") == "P-B-101"
            && BerthSheetCopyMath.Swap.Of([("A", "B"), ("B", "C")]).Apply("GRID A TO B") == "GRID B TO C" && BerthSheetCopyMath.Swap.Berths(7, 6).Apply("BERTH 7 PLAN") == "BERTH 6 PLAN"
            && BerthSheetCopyMath.Swap.Of([]).IsEmpty, sw.Apply("ZONE A - LEVEL 1 PLAN"));
        var pairs = BerthSheetCopyMath.Pair([new(1, "ZONE A - FLOOR PLAN", "1", "plan"), new(2, "ZONE A - SECTION", "2", "section")],
            [new(12, "ZONE B - SECTION", "5", "section"), new(11, "ZONE B - FLOOR PLAN", "3", "plan")], BerthSheetCopyMath.Swap.Of([("ZONE A", "ZONE B")]));
        check("names (bug 207): views pair by their names with the words swapped", pairs[0].Target?.ViewId == 11 && pairs[1].Target?.ViewId == 12 && pairs.All(p => p.How == "name"), "");
    }
}
