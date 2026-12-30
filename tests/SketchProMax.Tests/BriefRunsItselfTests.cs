using SketchProMax.Chat;

/// <summary>
/// Bug 188: work sat on a plan card waiting for Run. The card's countdown lived only while the card was drawn, and a card
/// drawn again more than 10 minutes after it was made never ran. Now a pane-wide sweep, on a thread timer, runs due cards
/// in every chat the window holds, a Hold is kept with the card, and a message that adds to work under way gets no card.
/// </summary>
internal static class BriefRunsItselfTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var t0 = new DateTime(2026, 12, 30, 15, 0, 0, DateTimeKind.Utc);
        var plain = new PromptBrief { Request = "r", Prompt = "Do it" };
        check("brief runs itself: a card drawn again 40 minutes later (after an update) still runs",
            PromptBriefs.AutoRunAt(t0, plain, t0.AddMinutes(40)) == t0.AddSeconds(60), "");
        check("brief runs itself: only a card from another day (12 h) never runs by itself",
            PromptBriefs.AutoRunAt(t0, plain, t0.AddHours(13)) is null, "");
        check("no card while work is under way: a running, waiting or queued job, or an Autopilot run",
            PromptBriefs.WorkUnderWay([new ChatJob { State = JobBoard.Running }], false)
            && PromptBriefs.WorkUnderWay([new ChatJob { State = JobBoard.Queued }], false)
            && PromptBriefs.WorkUnderWay([], true), "");
        check("no card while work is under way: done or stopped jobs aren't work under way",
            !PromptBriefs.WorkUnderWay([new ChatJob { State = JobBoard.Done }, new ChatJob { State = JobBoard.Stopped }], false) && !PromptBriefs.WorkUnderWay(null, false), "");
    }

    public static void RunSources(string root, Action<string, bool, string> check)
    {
        string Read(string path) => File.ReadAllText(Path.Combine(root, path)).Replace("\r\n", "\n");
        var brief = Read("src/SketchProMax/Chat/ChatPane.Brief.cs");
        var pane = Read("src/SketchProMax/Chat/ChatPane.cs");
        check("brief runs itself: a thread timer (not Revit's dispatcher timer) wakes the sweep every few seconds",
            brief.Contains("new System.Threading.Timer(") && brief.Contains("Dispatcher.BeginInvoke(new Action(BriefSweep))") && pane.Contains("StartBriefSweep();"), "");
        var sweep = brief.Substring(brief.IndexOf("private void BriefSweep()", StringComparison.Ordinal));
        sweep = sweep.Substring(0, sweep.IndexOf("\n    }\n", StringComparison.Ordinal));
        check("brief runs itself: every chat the window has open, shown or not, only where this window holds the chat",
            sweep.Contains("foreach (var s in Sessions") && sweep.Contains("In(s,") && sweep.Contains("HoldsChat()") && sweep.Contains("!i.Held"), sweep);
        check("brief runs itself: it waits for a busy chat or a pause, then runs the brief and logs it",
            sweep.Contains("if (_turn is not null) return;") && sweep.Contains("JobPause.On") && sweep.Contains("BriefChoice.RunBrief") && sweep.Contains("brief_ran_itself"), sweep);
        check("brief runs itself: the old version stops its sweep when it hands over or Revit closes",
            pane.Contains("StopBriefSweep();\n        // Its jobs are cut off") && pane.Contains("_reportTimer?.Stop();\n            StopBriefSweep();"), "");
        check("brief runs itself: Hold is kept with the card (it survives an update and another window)",
            brief.Contains("var held = item.Held;") && brief.Contains("held = item.Held = true; Save();"), "");
        check("no card while work is under way: StartBrief runs such a message as typed",
            brief.Contains("if (PromptBriefs.WorkUnderWay(_conv.Jobs, Run is { Active: true })) return false;"), "");
    }
}
