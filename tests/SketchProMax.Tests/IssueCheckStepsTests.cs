using SketchProMax.Revit;
using SketchProMax.Tools;
using static SketchProMax.Tools.IssueGateMath;

/// <summary>
/// Bug 160: the chat's issue_check held Revit 4.5 minutes at a time, and every job ran the same whole-model checks again.
/// The kept results (Tools/IssueGateReuse), the freeze log naming our call (Revit/FreezeCause.OursInstead), and the wiring.
/// </summary>
internal static class IssueCheckStepsTests
{
    public static void Run(string repoRoot, Action<string, bool, string> check)
    {
        string Src(params string[] parts) => File.ReadAllText(Path.Combine([repoRoot, "src", "SketchProMax", .. parts])).Replace("\r\n", "\n");
        var t0 = new DateTime(2026, 12, 30, 13, 5, 0);
        var written = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

        // ---- Keys
        check("issue steps: nothing is kept while changes aren't watched", IssueGateReuse.Key("m1", null, "check_model", []) is null, "");
        var k5 = IssueGateReuse.Key("m1", 5, "check_model", []);
        check("issue steps: the key changes with the model's change number", k5 != IssueGateReuse.Key("m1", 6, "check_model", []), "");
        check("issue steps: the key changes with the model", k5 != IssueGateReuse.Key("m2", 5, "check_model", []), "");
        var spec = IssueGateReuse.Key("m1", 5, "spec_check", [("C:\\a\\spec.json", written)]);
        check("issue steps: the key changes when an input file is written again", spec != IssueGateReuse.Key("m1", 5, "spec_check", [("C:\\a\\spec.json", written.AddSeconds(1))]), "");
        check("issue steps: the key changes with another input file", spec != IssueGateReuse.Key("m1", 5, "spec_check", [("C:\\a\\other.json", written)]), "");
        check("issue steps: the key changes when an input file goes", spec != IssueGateReuse.Key("m1", 5, "spec_check", [("C:\\a\\spec.json", null)]), "");

        // ---- Keeping and finding
        var reuse = new IssueGateReuse();
        var found = new List<Finding> { new("check_model", "warnings", 7, "Floors", "Highlighted floors overlap.") };
        var kept = new IssueGateReuse.Kept("", found, "ran: 1 finding(s)", ["a note"], t0);
        check("issue steps: a check is kept when the model didn't change while it ran", reuse.Keep("m1", "check_model", k5, k5, kept), "");
        var again = reuse.Find("m1", "check_model", k5, t0.AddMinutes(4));
        check("issue steps: the next job on the unchanged model gets the same findings", again is not null && again.Findings.SequenceEqual(found) && again.Outcome == "ran: 1 finding(s)" && again.Notes.SequenceEqual(["a note"]), "");
        check("issue steps: another check's result is not given", reuse.Find("m1", "check_drawings", IssueGateReuse.Key("m1", 5, "check_drawings", []), t0) is null, "");
        check("issue steps: after any change to the model nothing kept is used", reuse.Find("m1", "check_model", IssueGateReuse.Key("m1", 6, "check_model", []), t0.AddMinutes(5)) is null, "");
        check("issue steps: and the old result is gone even for the old key", reuse.Find("m1", "check_model", k5, t0.AddMinutes(5)) is null, "");
        reuse.Keep("m1", "check_model", k5, k5, kept);
        check("issue steps: a kept result is dropped after two hours", reuse.Find("m1", "check_model", k5, t0 + IssueGateReuse.KeepFor + TimeSpan.FromMinutes(1)) is null, "");
        check("issue steps: a check during which the model changed is not kept", !reuse.Keep("m1", "check_model", k5, IssueGateReuse.Key("m1", 6, "check_model", []), kept)
            && reuse.Find("m1", "check_model", k5, t0) is null, "");
        check("issue steps: nothing is kept without a key", !reuse.Keep("m1", "check_model", null, null, kept), "");

        // ---- The freeze log names our call
        var line = FreezeCause.OursInstead("Open an existing project", "issue_check from the chat");
        check("issue steps: a freeze in our call is put down to it, Revit's last command only as context",
            line == "Sketch ProMax's issue_check from the chat (Revit's last command: Open an existing project)", line);
        var watch = Src("Revit", "FreezeWatch.cs");
        check("issue steps: the freeze watch remembers our call seen during the freeze, as the line is written when it ends",
            watch.Contains("if (kind == Kind.NotResponding && OursNow() is { } ours) _oursSeen = ours;") && watch.Contains("(OursNow() ?? _oursSeen) is { } ours"), "");

        // ---- Wiring
        var gate = Src("Tools", "IssueGate.cs");
        check("issue steps: issue_check from the chat hands on and runs in steps", gate.Contains("if (Bridge.Jobs.CanContinue(Name) is { } job)") && gate.Contains("var run = await IssueGate.InSteps("), "");
        check("issue steps: each step is named as the running Sketch ProMax call", gate.Contains("Revit.RunningCall.Begin(where, \"issue_check\""), "");
        check("issue steps: the overlap search goes in parts of a budget", gate.Contains("checking.Step(app, step, StepBudgetMs)") && gate.Contains("_overlaps.Advance(budgetMs)"), "");
        check("issue steps: a kept result is used before running a check", gate.Contains("Reuse.Find(Run.ModelKey, tool, _keyBefore, DateTime.Now)") && gate.Contains("Revit.ChangeTracker.Version(doc)"), "");
        check("issue steps: export_pdf's check before an export uses the same steps", Src("Tools", "SheetTools.cs").Contains("var run = await IssueGate.InSteps("), "");
        var boq = Src("Tools", "QuantityTools.cs");
        check("issue steps: boq_check's own double counting is the same search, run to the end", boq.Contains("DoubleCounting.Start(doc)") && boq.Contains("dc?.Advance(0);"), "");
        check("issue steps: elements deleted between parts are skipped", boq.Contains("if (!a.IsValidObject") && boq.Contains("if (!b.IsValidObject"), "");
        var tracker = Src("Revit", "ChangeTracker.cs");
        check("issue steps: every change of the model moves its change number", tracker.Contains("log.Version = ++_versions;\n                if (log.Overflow) return;"), "");
    }
}
