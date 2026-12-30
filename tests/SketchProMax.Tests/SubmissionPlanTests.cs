using SketchProMax.Tools;

/// <summary>
/// "Prepare the submission" as one fixed plan (SubmissionPlan, bug 158): the same stages for every berth, the first berth
/// alone and then the rest, one progress list that agrees with the format check, and a run that carries on. No Revit here.
/// </summary>
internal static class SubmissionPlanTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 10, 0, 0, DateTimeKind.Utc);

    public static void Run(Action<string, bool, string> check)
    {
        check("submission plan: the fixed stages, in order, end with the final check",
            SubmissionPlan.Stages.Select(s => s.Key).SequenceEqual(["sheets", "look", "tags", "dims", "schedules", "titleblock", "notes", "review"]), "");
        var known = new HashSet<string> { "Sheets", "Completeness", "Names", "Views", "Scale", "Fit", "Tags", "Dimensions", "Schedules", "Key plan", "Title block", "Cross-references", "*" };
        check("submission plan: every stage's check lines are lines the format check gives",
            SubmissionPlan.Stages.SelectMany(s => s.Checks).All(known.Contains), "");

        var run = SubmissionPlan.Start(null, [4, 5, 6], null, Now);
        check("submission plan: the first berth asked is done first", run.First == 4 && run.Berths.SequenceEqual([4, 5, 6]), "");
        var rows = SubmissionPlan.Progress(run, null);
        var next = SubmissionPlan.Next(run, rows, false);
        check("submission plan: at the start only the first berth starts, alone",
            next.Contains("Start Berth 4 alone") && next.Contains("Don't start the other berths yet"), next);

        var task4 = SubmissionPlan.Task(run, 4);
        var task5 = SubmissionPlan.Task(run, 5);
        check("submission plan: a berth's task has every stage, marks each, and builds on what is there",
            SubmissionPlan.Stages.All(s => task4.Contains($"stage={s.Key}")) && task4.Contains("action=mark") && task4.Contains("never delete and redo")
            && task4.Contains("worked_code") && task4.Contains("never stop to ask"), task4);
        check("submission plan: the other berths replay the first berth's steps; the first doesn't",
            task5.Contains("Berth 4 was done first") && task5.Contains("replay") && !task4.Contains("was done first"), "");

        // The first berth marked done on every stage, and the check finds one untagged pile on its piles plan.
        foreach (var s in SubmissionPlan.Stages) SubmissionPlan.SetMark(run, 4, s.Key, "done", "", Now);
        var untagged = new List<SubmissionFormat.Issue> { new("PRJ1-FD-AAA-04-SC-101", "Tags", "2 of 40 piles inside the matchlines have no tag.", "Tag them.") };
        rows = SubmissionPlan.Progress(run, untagged);
        check("submission plan: a stage marked done is open while the check still lists a line for it",
            rows.Single(r => r.Berth == 4 && r.Stage == "tags").State == "open" && rows.Single(r => r.Berth == 4 && r.Stage == "review").State == "open"
            && rows.Single(r => r.Berth == 4 && r.Stage == "schedules").State == "done" && !SubmissionPlan.BerthDone(rows, 4), "");
        check("submission plan: the first berth not finished keeps the rest waiting",
            SubmissionPlan.Next(run, rows, true).Contains("being prepared first"), "");

        rows = SubmissionPlan.Progress(run, []);
        next = SubmissionPlan.Next(run, rows, false);
        check("submission plan: once the first berth is finished it is shown and the rest start at once, with no wait",
            SubmissionPlan.BerthDone(rows, 4) && next.Contains("show it to the user") && next.Contains("jobs.rest") && next.Contains("Don't wait for an answer"), next);
        var notRead = SubmissionPlan.Progress(run, [], new HashSet<int> { 4 });
        check("submission plan: the final check isn't done while the berth's views aren't read yet",
            notRead.Single(r => r.Berth == 4 && r.Stage == "review").State == "checking", "");

        var lines = SubmissionPlan.Lines(run, rows);
        check("submission plan: one progress list, a line per berth (first one first) and the total",
            lines.Count == 4 && lines[0].StartsWith("Berth 4 (first): 8 of 8") && lines[1].StartsWith("Berth 5: 0 of 8") && lines[3].StartsWith("Overall: 8 of 24"), string.Join(" | ", lines));

        check("submission plan: a mark for a stage or berth that isn't there is refused",
            SubmissionPlan.SetMark(run, 4, "colours", "done", "", Now) is not null && SubmissionPlan.SetMark(run, 9, "tags", "done", "", Now) is not null
            && SubmissionPlan.SetMark(run, 5, "Tags", "failed", "no tag family", Now) is null && run.MarkOf(5, "tags")?.State == "failed", "");
        check("submission plan: a failed stage shows as failed with why",
            SubmissionPlan.Lines(run, SubmissionPlan.Progress(run, []))[1].Contains("✗ Tags (no tag family)"), "");

        // Saved and asked again: the marks carry on, a new berth joins, the first stays.
        var again = SubmissionPlan.Start(SubmissionPlan.Load(SubmissionPlan.Save(run)), [5, 6, 7], null, Now.AddDays(1));
        check("submission plan: asking again carries on with every mark and adds the new berth",
            again.First == 4 && again.Berths.SequenceEqual([4, 5, 6, 7]) && again.MarkOf(4, "tags")?.State == "done" && again.MarkOf(5, "tags")?.State == "failed", "");
        check("submission plan: an unreadable saved run is no run", SubmissionPlan.Load("{not json") is null && SubmissionPlan.Load("") is null, "");

        foreach (var b in new[] { 5, 6, 7 }) foreach (var s in SubmissionPlan.Stages) SubmissionPlan.SetMark(again, b, s.Key, "done", "", Now);
        next = SubmissionPlan.Next(again, SubmissionPlan.Progress(again, []), false);
        check("submission plan: when every berth is finished it says ready and gives the files", next.Contains("submission is ready") && next.Contains("PDF"), next);

        check("submission plan: an issue gives its berth from the sheet or the berth line",
            SubmissionPlan.BerthOf(new("PRJ1-FD-AAA-06-SC-301", "Names", "", "")) == 6 && SubmissionPlan.BerthOf(new("Berth 7", "Sheets", "", "")) == 7
            && SubmissionPlan.BerthOf(new("PRJ1-FD-AAA-00-SC-203", "Dimensions", "", "")) == 0, "");
    }

    /// <summary>The tool reads only, and the chat, the brief and the job check are told to use it.</summary>
    public static void RunSources(string root, Action<string, bool, string> check)
    {
        string Read(string path) => File.ReadAllText(Path.Combine(root, path)).Replace("\r\n", "\n");
        var tool = Read("src/SketchProMax/Tools/PrepareSubmissionTool.cs");
        check("submission plan: the tool changes nothing in the model and has show, plan, mark and status",
            tool.Contains("ModifiesModel => false") && !tool.Contains("new Transaction") && new[] { "show", "plan", "mark", "status" }.All(a => tool.Contains($"case \"{a}\"") || tool.Contains($"action == \"{a}\"")), "");
        check("submission plan: the tool is registered", Read("src/SketchProMax/Tools/ToolRegistry.cs").Contains("new PrepareSubmissionTool()"), "");
        check("submission plan: the chat, the coordinator, the brief and the job check use it",
            Read("src/SketchProMax/Agent/SystemPrompt.cs").Contains("prepare_submission (action=plan, berths)")
            && Read("src/SketchProMax/Chat/ClaudeCli.cs").Contains("prepare_submission (action=plan, berths)")
            && Read("src/SketchProMax/Chat/PromptBrief.cs").Contains("prepare_submission (action=plan)")
            && Read("src/SketchProMax/Chat/JobChecks.cs").Contains("prepare_submission \" +\n        \"(action=status, berths)"), "");
        check("submission plan: the code names no project, firm or person",
            !System.Text.RegularExpressions.Regex.IsMatch(tool + Read("src/SketchProMax/Tools/SubmissionPlanMath.cs"), @"N\d{5}|-TIN-|\bDar\b|Apapa|Tin ?Can"), "");
    }
}
