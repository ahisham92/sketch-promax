using System.Text.Json;
using SketchProMax.Tools;

/// <summary>
/// Bug 135: the library holds each piece of work once (Merge), a code call that isn't built on kept code is given the
/// closest kept code to change a little (StartFrom, RevitTargets), a job like one done before gets its steps to replay
/// (JobRecipes), and a new job sees every ready-made tool. No Revit here.
/// </summary>
internal static class BuildOnTests
{
    private static string Slab(string extra) =>
        "var floors = new FilteredElementCollector(doc).OfClass(typeof(Floor)).Cast<Floor>().Where(f => f.Name.Contains(\"DECK\")).ToList();\n" +
        "foreach (var f in floors) { var bb = f.get_BoundingBox(null); log.AppendLine(f.Id + \" top \" + (bb.Max.Z * 304.8) + \" bottom \" + (bb.Min.Z * 304.8)); }\n" +
        extra + "return floors.Count;";

    private static string Walls =>
        "var walls = new FilteredElementCollector(doc, doc.ActiveView.Id).OfClass(typeof(Wall)).ToElements();\n" +
        "using (var t = new Transaction(doc, \"tag\")) { t.Start(); foreach (var w in walls) IndependentTag.Create(doc, doc.ActiveView.Id, new Reference(w), false, TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, XYZ.Zero); t.Commit(); }\n" +
        "return walls.Count;";

    public static void Run(Action<string, bool, string> check)
    {
        var now = new DateTime(2026, 11, 22, 8, 0, 0, DateTimeKind.Utc);
        WorkedCode.Entry Make(string code, string what, int uses, int minutes)
        {
            var shingles = WorkedCode.Shingles(CodeRepeats.Shape(code));
            return new WorkedCode.Entry
            {
                Id = Guid.NewGuid().ToString("N").Substring(0, 8), Description = what, Code = code, Tool = "run_revit_query_code", Uses = uses,
                First = now.AddMinutes(minutes), Last = now.AddMinutes(minutes), Sig = WorkedCode.Signature(shingles), Size = shingles.Count,
            };
        }

        // Merge: the same code written again folds into the most used one.
        var a = Make(Slab(""), "Read deck slab tops and bottoms", 4, 0);
        var b = Make(Slab("log.AppendLine(\"x\");\n"), "Read slab top and bottom of the deck", 1, 10);
        var c = Make(Walls, "Tag walls in the view", 2, 5);
        var lib = new List<WorkedCode.Entry> { b, a, c };
        var removed = WorkedCode.Merge(lib);
        check("library (bug 135): the same code kept twice is folded into the most used, with both uses and the latest date",
            lib.Count == 2 && lib.Contains(a) && lib.Contains(c) && removed.Single() == b && a.Uses == 5 && a.Last == b.Last, string.Join(", ", lib.Select(e => e.Description + " " + e.Uses)));
        check("library (bug 135): different code is never folded together",
            WorkedCode.Merge([Make(Slab(""), "Read deck slab tops", 1, 0), Make(Walls, "Read deck walls", 1, 1)]).Count == 0, "");

        // StartFrom: code not built on kept code, while kept code did this work.
        var fresh = "var list = new List<string>();\nforeach (Floor f in new FilteredElementCollector(doc).OfClass(typeof(Floor))) { var box = f.get_BoundingBox(null); list.Add(f.Id + \": \" + box.Max.Z + \"/\" + box.Min.Z); }\nreturn string.Join(\";\", list);";
        // Written for the same work in much the same way (some lines the same), but not adapted from it.
        var similar = "var floors = new FilteredElementCollector(doc).OfClass(typeof(Floor)).Cast<Floor>().Where(f => f.Name.Contains(\"DECK\")).ToList();\n" +
                      "var rows = new List<string>();\nforeach (var f in floors) { var top = f.get_Parameter(BuiltInParameter.STRUCTURAL_ELEVATION_AT_TOP).AsDouble(); rows.Add(f.Id + \" \" + top * 304.8); }\n" +
                      "log.AppendLine(string.Join(\"\\n\", rows));\nreturn rows.Count;";
        var start = WorkedCode.StartFrom(lib, "Read the deck slab tops and bottoms on Berth 9", similar, "run_revit_query_code");
        check("build on (bug 135): code that resembles kept code doing this work is pointed to that code, with how alike they are",
            start?.Entry == a && start.Value.Alike >= WorkedCode.StartFromAt && start.Value.Alike < WorkedCode.SameWork, start is null ? "none" : start.Value.Entry.Description + " " + start.Value.Alike);
        check("build on (bug 136): code written another way is not offered kept code on shared words alone (the 22 Nov offers taken once in 47)",
            WorkedCode.StartFrom(lib, "Read the deck slab tops and bottoms on Berth 9", fresh, "run_revit_query_code") is null, "");
        check("build on (bug 135): code built on kept code runs as written",
            WorkedCode.StartFrom(lib, "Read the deck slab tops and bottoms", Slab("log.AppendLine(\"Berth 9\");\n"), "run_revit_query_code") is null, "");
        check("build on (bug 135): work nothing kept did runs as written",
            WorkedCode.StartFrom(lib, "Export the drawing list to Excel", similar, "run_revit_query_code") is null
            && WorkedCode.StartFrom(lib, "Read the deck slab tops and bottoms", similar, "run_revit_code") is null, "");
        var text = WorkedCode.StartFromText(a, a.Code, 0.4);
        check("build on (bug 135): the held answer gives the kept code, how alike it is, and says to change only what differs, and that sending again runs",
            text.StartsWith("Not run yet") && text.Contains("40% the same") && text.Contains(a.Code) && text.Contains("change only") && text.Contains("send your own call again unchanged"), text);

        {
            static Dictionary<string, JsonElement> A(string what, string code) => new() { ["description"] = JsonSerializer.SerializeToElement(what), ["code"] = JsonSerializer.SerializeToElement(code) };
            var main = new SketchProMax.Bridge.RevitTargets(new SketchProMax.Bridge.ConnectorCaller(true, null, null, null, null));
            var mainCall = main.HoldFirstCode("run_revit_query_code", A("deck tops", fresh));
            var job = new SketchProMax.Bridge.RevitTargets(new SketchProMax.Bridge.ConnectorCaller(true, "job-9", null, null, null));
            var jobFirst = job.HoldFirstCode("run_revit_query_code", A("deck tops", fresh));
            var jobNext = job.HoldFirstCode("run_revit_query_code", A("deck tops", Slab("")));
            var desktop = new SketchProMax.Bridge.RevitTargets(new SketchProMax.Bridge.ConnectorCaller(false, null, null, null, null)).HoldFirstCode("run_revit_query_code", A("deck tops", fresh));
            check("build on (bug 179): code is never held after it was written to offer kept code; only a job's first code call is held once to look first",
                mainCall is null && jobFirst is not null && jobFirst.StartsWith("Not run yet. Sketch ProMax asks each job once") && jobNext is null && desktop is null, mainCall + " | " + jobFirst);
        }

        // Every ready-made tool goes to a new job.
        var tools = Enumerable.Range(1, 45).Select(i => new WorkedCode.ReadyTool("tool_" + i, "does " + i, i)).ToList();
        var all = WorkedCode.AllTools(tools);
        check("tools (bug 135): a new job sees every ready-made tool by name, most used first",
            all.Contains("tool_45 (does 45)") && all.Contains("tool_1 (does 1)") && all.IndexOf("tool_45", StringComparison.Ordinal) < all.IndexOf("tool_44", StringComparison.Ordinal)
            && !all.Contains("more") && WorkedCode.AllTools([]) == "", all);

        // Bug 191: the newest tools (used 0 times) came after the 40 most used and were cut off; now all, newest first, with inputs.
        var day = new DateTime(2026, 12, 30, 20, 0, 0);
        var toolLib = Enumerable.Range(1, 160).Select(i => new WorkedCode.ReadyTool("old_" + i, "does " + i, 100 + i, day.AddDays(-30))).ToList();
        toolLib.Add(new WorkedCode.ReadyTool("set_toes_by_mark", "Set the toe level of the given marks", 0, day.AddHours(-1), "berths, toes_mm"));
        toolLib.Add(new WorkedCode.ReadyTool("copy_spots_between_berths", "Copy spots from one berth's view to another's", 0, day.AddHours(-3), "src, dst, offset_mm"));
        var listed = WorkedCode.AllTools(toolLib, day);
        check("tools (bug 191): every tool up to 150 goes to a job, the ones saved this week first and newest first, each with its inputs",
            listed.IndexOf("set_toes_by_mark NEW", StringComparison.Ordinal) is >= 0 and var a1 && listed.IndexOf("copy_spots_between_berths NEW", StringComparison.Ordinal) > a1
            && listed.IndexOf("old_160", StringComparison.Ordinal) > listed.IndexOf("copy_spots_between_berths", StringComparison.Ordinal)
            && listed.Contains("[inputs: berths, toes_mm]") && listed.Contains("and 12 more") && listed.Contains("Before writing any code"), listed.Substring(0, Math.Min(600, listed.Length)));

        // Bug 191: a word few tools have counts for more, and a word in the name three times, so long descriptions don't win.
        var saved = new List<WorkedCode.ReadyTool>
        {
            new("set_pile_toes_by_legend", "Set the toe (base) level of piles in the given berths, picked by their legend mark, to a target elevation", 0, day, "berths, legend_toes_mm"),
            new("annotate_pile_section", "Bring a berth front king pile or rear pile design section view up to the submission standard: spot levels at pile head and toes (front: fill top, fill toe, steel pipe toe; rear: pile head and toe), legend mark tags with leaders, a vertical pile-length dimension chain and a title. Skips items already present. Annotation only", 40, default, "view_id"),
            new("tag_framing_via_part_view", "Tag elements through a dependent view", 3),
        };
        saved.AddRange(Enumerable.Range(1, 12).Select(i => new WorkedCode.ReadyTool("berth_pile_step_" + i, "Berth pile work number " + i + " on the berth's pile plan view", i)));
        var toolHint191 = WorkedCode.ToolHint(saved, "Lowered king pile toes to -44.5 for Berths 4-6");
        var pointer = WorkedCode.ToolPointer(saved, "Set B5 pile toes by legend mark to -44.5");
        check("tools (bug 191): a task is pointed at the tool whose name says the work first, with its inputs; a code call doing that work is told to use it",
            toolHint191.IndexOf("set_pile_toes_by_legend", StringComparison.Ordinal) is >= 0 and var h1 && (toolHint191.IndexOf("annotate_pile_section", StringComparison.Ordinal) is var h2 && (h2 < 0 || h2 > h1))
            && toolHint191.Contains("[inputs: berths, legend_toes_mm]") && pointer.StartsWith("A ready-made tool does this kind of work: set_pile_toes_by_legend")
            && WorkedCode.ToolPointer(saved, "Export the sheets to PDF") == "" && WorkedCode.ToolHint(saved, "export the sheets to PDF") == "", toolHint191 + " | " + pointer);

        // A job done before: its steps from its transcript, found by its words.
        string Use(string id, string name, object input) => JsonSerializer.Serialize(new { type = "assistant", message = new { content = new object[] { new { type = "tool_use", id, name, input } } } });
        string Result(string id, bool error, string text = "ok") => JsonSerializer.Serialize(new { type = "user", message = new { content = new object[] { new { type = "tool_result", tool_use_id = id, is_error = error, content = text } } } });
        var lines = new[]
        {
            Use("1", "mcp__sketch-promax__chat_jobs", new { action = "list" }), Result("1", false),
            Use("2", "mcp__sketch-promax__run_revit_query_code", new { description = "Read the pile heads", code = "return 1;" }), Result("2", false),
            Use("3", "mcp__sketch-promax__run_revit_code", new { description = "Lower the pile heads", code = "return 2;" }), Result("3", true),
            Use("4", "mcp__sketch-promax__run_revit_code", new { description = "Lower the pile heads to the soffit", code = "return 3;" }), Result("4", false),
            Use("5", "mcp__sketch-promax__tag_elements_in_view", new { view_id = 7 }), Result("5", false),
            Use("6", "Read", new { file_path = "x" }), Result("6", false),
            Use("7", "mcp__sketch-promax__run_revit_code", new { description = "again", code = "return 4;" }), Result("7", false, "Not run yet. Kept code"),
        };
        var steps = JobRecipes.FromTranscript(lines);
        check("replay (bug 135): a job's steps are its Sketch ProMax calls that worked, in order, without job chatter, failures or held calls",
            steps.Count == 3 && steps[0].What == "Read the pile heads" && steps[1].Input.Contains("return 3;") && steps[2].Tool == "tag_elements_in_view", string.Join(" | ", steps.Select(s => s.Tool + ":" + s.What)));
        var recipes = new List<JobRecipes.Recipe>
        {
            new() { Key = "k1", Title = "Berth 9 pile heads", Task = "Lower the Berth 9 king pile heads to the deck soffit and tag them on the pile plans", Ended = now, Steps = 3, Passed = true },
            new() { Key = "k2", Title = "Sheet list", Task = "Make the drawing list of the issue sheets with revision dates", Ended = now, Steps = 4 },
        };
        var best = JobRecipes.Best(recipes, "Berth 10 pile heads", "Lower the king pile heads to the deck soffit and tag them on the plans", null);
        check("replay (bug 135): a job worded like one done before finds it, and not an unrelated one, and never itself",
            best.Count == 1 && best[0].Recipe.Key == "k1" && JobRecipes.Best(recipes, "Berth 10 pile heads", "Lower the king pile heads to the deck soffit and tag them on the plans", "k1").Count == 0
            && JobRecipes.Best(recipes, "Fender colours", "Colour the fenders by type in the 3D view of Berth 10", null).Count == 0, string.Join(",", best.Select(x => x.Recipe.Key + " " + x.Score)));
        var hint = JobRecipes.Hint(recipes[0], steps);
        check("replay (bug 135): the hint names the earlier job, each step with its id, and says to replay with only what differs changed",
            hint.Contains("Berth 9 pile heads") && hint.Contains("passed its check") && hint.Contains("2. run_revit_code: Lower the pile heads to the soffit [id k1#2]")
            && hint.Contains("worked_code action=get") && hint.Contains("from=\"k1#N\"") && hint.Contains("only what differs"), hint);
        check("replay (bug 135): finished jobs are remembered as they end and from every saved chat once, and a new job gets the replay",
            File.ReadAllText(Path.Combine(Root(), "src/SketchProMax/Chat/ChatPane.Jobs.cs")).Contains("SketchProMax.Tools.JobRecipes.Remember(job.Key, job.Title, job.Task, JobSessions.Get(JobsFolder(_conv), job.Key), job.PassedAt > DateTime.MinValue, now, _conv.Key)")
            && File.ReadAllText(Path.Combine(Root(), "src/SketchProMax/Chat/ChatPane.Jobs.cs")).Contains("SketchProMax.Tools.JobRecipes.HintFor(job.Title, job.Task, job.Key, _conv.Key)")
            && File.ReadAllText(Path.Combine(Root(), "src/SketchProMax/Chat/ChatPane.cs")).Contains("Tools.JobRecipes.BackfillOnce(JobsFolder)")
            && File.ReadAllText(Path.Combine(Root(), "src/SketchProMax/Chat/ChatPane.cs")).Contains("Tools.WorkedCode.MergeDaily()")
            && !File.ReadAllText(Path.Combine(Root(), "src/SketchProMax/Bridge/BridgeServer.cs")).Contains("StartFromFor"), "");
    }

    internal static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "SketchProMax"))) dir = Path.GetDirectoryName(dir);
        return dir ?? ".";
    }
}
