using SketchProMax.Tools;

/// <summary>
/// Bug 164: the chat's submission_format check held a berths model 40 s to over a minute in one Revit call. Now it reads in
/// steps from the chat (also prepare_submission's status), and sheets read in full are kept while the model is unchanged.
/// </summary>
internal static class SubmissionFormatStepsTests
{
    public static void Run(string repoRoot, Action<string, bool, string> check)
    {
        string Src(params string[] parts) => File.ReadAllText(Path.Combine([repoRoot, "src", "SketchProMax", .. parts])).Replace("\r\n", "\n");
        var t0 = new DateTime(2026, 12, 30, 13, 42, 0);
        var kept = new SubmissionFormatKept();
        var k5 = IssueGateReuse.Key("tin", 5, "submission_format", []);
        var k6 = IssueGateReuse.Key("tin", 6, "submission_format", []);
        SubmissionFormat.Sheet S(string n) => new() { Number = n, Name = "PILES PLAN" };

        check("format steps: nothing kept yet", kept.Find("tin", k5, t0).Count == 0, "");
        check("format steps: kept when the model didn't change while it read", kept.Keep("tin", k5, k5, [S("X-01-SC-101")], t0) && kept.Find("tin", k5, t0.AddMinutes(1)).ContainsKey("x-01-sc-101"), "");
        kept.Keep("tin", k5, k5, [S("X-02-SC-101")], t0.AddMinutes(5));
        var both = kept.Find("tin", k5, t0.AddMinutes(6));
        check("format steps: a later check of another berth adds to what is kept", both.Count == 2, both.Count.ToString());
        check("format steps: a change in the model (new version) finds nothing", kept.Find("tin", k6, t0.AddMinutes(7)).Count == 0, "");
        check("format steps: and drops what was kept", kept.Find("tin", k5, t0.AddMinutes(8)).Count == 0, "");
        kept.Keep("tin", k5, k5, [S("X-01-SC-101")], t0);
        check("format steps: a model changed while reading keeps nothing", !kept.Keep("tin", k5, k6, [S("X-01-SC-102")], t0) && kept.Find("tin", k5, t0).Count == 0, "");
        kept.Keep("tin", k5, k5, [S("X-01-SC-101")], t0);
        check("format steps: kept two hours at most (from the first keep)", kept.Find("tin", k5, t0.AddHours(1)).Count == 1 && kept.Find("tin", k5, t0.AddHours(2).AddMinutes(1)).Count == 0, "");
        check("format steps: nothing kept while changes aren't watched", !kept.Keep("tin", null, null, [S("X-01-SC-101")], t0) && kept.Find("tin", null, t0).Count == 0, "");
        kept.Keep("tin", k5, k5, [S("X-01-SC-101")], t0);
        check("format steps: models are kept apart", kept.Find("apa", IssueGateReuse.Key("apa", 5, "submission_format", []), t0).Count == 0, "");

        var tool = Src("Tools", "SubmissionFormatTool.cs");
        var prep = Src("Tools", "PrepareSubmissionTool.cs");
        check("format steps: the chat's check hands on to a continuation", tool.Contains("Bridge.Jobs.CanContinue(Name) is { } job") && tool.Contains("job.Continuation = CheckInSteps("), "");
        check("format steps: each step is about the issue check's step budget", tool.Contains("reader.Step(IssueGate.StepBudgetMs)"), "");
        check("format steps: each step is named as the running call (freeze log)", tool.Contains("Revit.RunningCall.Begin(\"the chat\", tool,"), "");
        check("format steps: kept only when the model is unchanged after reading", tool.Contains("Kept.Keep(_model, _keyBefore, KeyNow(_doc), _readInFull"), "");
        check("format steps: the one-call read keeps its time budget", tool.Contains("new Reader(doc, berths, budgetMs)"), "");
        check("format steps: prepare_submission status checks in steps from the chat", prep.Contains("job.Continuation = StatusInSteps(") && prep.Contains("SubmissionFormatTool.ReadInSteps("), "");
    }
}
