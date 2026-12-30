using SketchProMax.Tools;

/// <summary>A job's format check reads its own berths, and reads in steps let other jobs' calls in between (bug 176).</summary>
internal static class StepReadTests
{
    private static string Read(string path) => File.ReadAllText(Path.Combine(BuildOnTests.Root(), path));

    public static void Run(Action<string, bool, string> check)
    {
        check("step reads: a job's berths come from its title (B1&2 submission: 1, 2)",
            JobRecipes.BerthsOf("B1&2 submission sheets") is { Count: 2 } b && b.Contains(1) && b.Contains(2), "");
        var format = Read("src/SketchProMax/Tools/SubmissionFormatTool.cs");
        check("step reads: submission_format check defaults to the job's own berths, all=true for the whole set",
            format.Contains("Chat.ChatJobs.BerthsOf(owner)") && format.Contains("!args.OptBool(\"all\", false)") && format.Contains("\"all\": {\"type\": \"boolean\""), "");
        check("step reads: general sheets in a check of some berths skip drawing their views; progress counts only sheets it reads",
            format.Contains("_light = parsed.Berth == 0 && _berths.Count > 0;") && format.Contains("of {_toRead}"), "");
        check("step reads: the format, submission status and issue checks read in steps that let other calls in",
            format.Contains("job.ReadsInSteps = true;") && Read("src/SketchProMax/Tools/IssueGate.cs").Contains("job.ReadsInSteps = true;")
            && Read("src/SketchProMax/Tools/PrepareSubmissionTool.cs").Contains("job.ReadsInSteps = true;"), "");
        var jobs = Read("src/SketchProMax/Bridge/Jobs.cs");
        check("step reads: a read in steps neither holds Revit nor stands in the way once its first call ended",
            jobs.Contains("if (j.ReadsInSteps && j.Continuation is not null && j.Started is not null) return false;")
            && Read("src/SketchProMax/Bridge/BridgeServer.cs").Contains("else if (!tool.ModifiesModel) Jobs.LetOthersIn(job);"), "");
        var gate = Read("src/SketchProMax/Tools/IssueGate.cs");
        check("step reads (bug 177): the issue check's double counting looks in the sheets' plan areas, and its kept result is per sheet set",
            gate.Contains("DoubleCounting.Start(doc, DoubleCounting.SheetAreas(doc, Run.Sheets.Select(s => s.Id)))") && gate.Contains("(\"sheets:\" + string.Join(")
            && Read("src/SketchProMax/Tools/QuantityTools.cs").Contains("if (!v.CropBoxActive || v.CropBox is not { } crop) return null;"), "");
    }
}
