using System.Text.Json;
using SketchProMax.Chat;

/// <summary>
/// Bug 169 (30 Dec 2026, the owner: "I see always jobs are stopping although nothing is stopping them fix that"): a job
/// cut off by something nobody asked for (Revit or the chat closed, a run that ended by itself or got stuck) carries on by
/// itself; an update waits for the jobs at work instead of pausing them; every stop says why on the job's card. Only the
/// user's own Stop ends a job's work. No Revit here; the pane's wiring is checked in its source.
/// </summary>
internal static class JobCutOffTests
{
    public static void Run(Action<string, bool, string> check)
    {
        JobPause.Reset();
        JobPause.StoreFile = null;
        try { Board(check); Retry(check); Hold(check); }
        finally { JobPause.Reset(); }
    }

    private static void Board(Action<string, bool, string> check)
    {
        var now = new DateTime(2026, 12, 30, 11, 53, 13, DateTimeKind.Utc);
        var jobs = new List<ChatJob>();
        var board = new JobBoard(jobs);
        var slabs = board.Start("Remove approach slabs", "Remove the approach slabs of berths A to C", now, true, out _)!;
        var deck = board.Start("Deck pattern", "Build the decks like the reference berths", now, true, out _)!;
        var waiting = board.Start("Pipes and sleeves", "Add the pipes and sleeves", now, true, out _)!;
        board.ToStart(2, now);

        // ---- The chat opened again (not by an update): running jobs are cut off, not stopped
        var back = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(new Conversation { Key = "m", Title = "M", Id = "c1", Jobs = jobs }))!;
        var reloaded = new JobBoard(back.Jobs);
        reloaded.AfterReload(now);
        var a = back.Jobs.First(j => j.Number == slabs.Number);
        check("cut off: a job saved at work comes back set aside to carry on by itself, not stopped",
            a is { State: JobBoard.Stopped, Paused: true, PausedBy: JobPause.ForCutOff } && a.StopWhy.Length > 0, a.State + " " + a.PausedBy);
        check("cut off: its note says what happened and that it carries on by itself, never 'send it a message'",
            a.Items[^1].Text.StartsWith("Cut off:") && a.Items[^1].Text.Contains("carries on by itself") && !a.Items[^1].Text.Contains("Send it a message"), a.Items[^1].Text);
        check("cut off: a job waiting to start still waits", back.Jobs.First(j => j.Number == waiting.Number).State == JobBoard.Queued, "");
        check("cut off: the chat opened again carries it on by itself (with the update's paused jobs), recent ones only",
            reloaded.LeftPausedByUpdate(now.AddMinutes(2)).Select(j => j.Number).OrderBy(n => n).SequenceEqual(new[] { slabs.Number, deck.Number })
            && reloaded.LeftPausedByUpdate(now + JobBoard.UpdateResumeWithin).Count == 0, "");
        check("cut off: Continue's carry-on by itself includes it, and a job the user paused still waits",
            reloaded.PausedJobs(forUpdateOnly: true).Any(j => j.Number == slabs.Number), "");
        check("cut off: its card says why and that it carries on by itself", JobBoard.StoppedLine(a).Contains("the chat closed while it worked") && JobBoard.StoppedLine(a).Contains("by itself"), JobBoard.StoppedLine(a));
        reloaded.Message(slabs.Number, JobPause.CutOffCarryOn, now);
        check("cut off: sent on, it waits to start with no reason left", a is { State: JobBoard.Queued, Paused: false, PausedBy: "", StopWhy: "" }, a.StopWhy);
        check("cut off: what it is told says nobody asked it to stop and to read back its last change first",
            JobPause.CutOffCarryOn.Contains("nobody asked you to stop") && JobPause.CutOffCarryOn.Contains("read back") && JobPause.CutOffCarryOn.Contains("Don't do anything twice"), "");

        // ---- Revit closes or the chat is left: CutOff, the same
        var live = new JobBoard([]);
        var run = live.Start("Sheets", "Make the sheets", now, true, out _)!;
        live.ToStart(3, now);
        check("cut off: Revit closing sets a working job aside with its reason", live.CutOff(run.Number, now, "Revit closed while it worked") && run is { Paused: true, PausedBy: JobPause.ForCutOff, StopWhy: "Revit closed while it worked" }, run.StopWhy);
        check("cut off: a job that isn't working isn't cut off", !live.CutOff(run.Number, now, "again"), "");

        // ---- Every stop says why
        var stops = new JobBoard([]);
        var mine = stops.Start("Tags", "Tag the doors", now, true, out _)!;
        var main = stops.Start("Legend", "Make the legend", now, true, out _)!;
        var old = stops.Start("Old", "Old work", now, true, out _)!;
        stops.ToStart(3, now);
        stops.Stop(mine.Number, now, "you pressed Stop");
        stops.Stop(main.Number, now, "the main chat stopped it: you asked to drop the legend.");
        stops.Stop(old.Number, now);
        check("stop says why: your Stop is said on the card", mine.StopWhy == "you pressed Stop" && JobBoard.StoppedLine(mine).StartsWith("Stopped: you pressed Stop.")
            && mine.Items[^1].Text.StartsWith("Stopped: you pressed Stop."), JobBoard.StoppedLine(mine));
        check("stop says why: the main chat's stop says its reason", JobBoard.StoppedLine(main).Contains("the main chat stopped it: you asked to drop the legend") && !main.Paused, JobBoard.StoppedLine(main));
        check("stop says why: a stop with no reason still reads as before", JobBoard.StoppedLine(old) == "Stopped. Open the job and send it a message to carry on.", JobBoard.StoppedLine(old));
        check("stop says why: a stopped job is never carried on by itself", stops.LeftPausedByUpdate(now).Count == 0 && stops.PausedJobs().Count == 0, "");
        var paused = new ChatJob { State = JobBoard.Stopped, Paused = true, PausedBy = JobPause.ForUpdate };
        var user = new ChatJob { State = JobBoard.Stopped, Paused = true, PausedBy = JobPause.ForUser };
        check("stop says why: paused for an update or by Pause all says so", JobBoard.StoppedLine(paused) == JobBoard.PausedForUpdateNote && JobBoard.StoppedLine(user).Contains("Pause all"), "");
        check("stop says why: the reason is saved with the chat", JsonSerializer.Serialize(mine).Contains("\"StopWhy\":\"you pressed Stop\""), "");
    }

    private static void Retry(Action<string, bool, string> check)
    {
        var died = new ChatJob { State = JobBoard.Failed, Summary = "It stopped unexpectedly. exit code 3221225477 Send it a message to try again." };
        var again = Autopilot.RetryMessage(died, autopilot: false);
        check("carries on: a job whose run ended by itself is sent on by itself outside an autopilot run",
            again is not null && again.StartsWith("[Carrying on by itself, try 1 of") && !again.Contains("Autopilot"), again ?? "");
        check("carries on: an autopilot run's retry still says so", Autopilot.RetryMessage(died)?.StartsWith("[Autopilot, try 1 of") == true, "");
        var stuck = new ChatJob { State = JobBoard.Failed, Summary = "It showed no progress for 20 minutes, so it was stopped." };
        check("carries on: a job stopped for no progress is sent on by itself", Autopilot.RetryMessage(stuck, autopilot: false) is not null, "");
        check("carries on: not after its tries", Autopilot.RetryMessage(new ChatJob { State = JobBoard.Failed, Summary = "x", AutoRetries = Autopilot.MaxRetries }, false) is null, "");
        check("carries on: not at the usage limit, nor with the sign-in lost (those wait)",
            Autopilot.RetryMessage(new ChatJob { State = JobBoard.Failed, Summary = "Your plan's usage limit is reached: resets 5pm." }, false) is null
            && Autopilot.RetryMessage(new ChatJob { State = JobBoard.Failed, Summary = "Your sign-in expired. Press Sign in again in the chat, then send this job a message to carry on." }, false) is null, "");
        check("carries on: never a job that was stopped or finished", Autopilot.RetryMessage(new ChatJob { State = JobBoard.Stopped, Summary = "x" }, false) is null
            && Autopilot.RetryMessage(new ChatJob { State = JobBoard.Done, Summary = "x" }, false) is null, "");
    }

    private static void Hold(Action<string, bool, string> check)
    {
        var t0 = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        check("update waits: while it is staged and not too long, it waits", JobPause.UpdateHoldEnds("0.35.140", t0, t0.AddMinutes(5)) == JobPause.HoldGoes.Wait, "");
        check("update waits: once it went in, the waiting jobs start", JobPause.UpdateHoldEnds(null, t0, t0.AddMinutes(1)) == JobPause.HoldGoes.Gone, "");
        check("update waits: after its longest wait, the waiting jobs start without it", JobPause.UpdateHoldEnds("0.35.140", t0, t0 + JobPause.UpdateHoldMax) == JobPause.HoldGoes.GaveUp, "");
    }

    public static void RunSources(string root, Action<string, bool, string> check)
    {
        string Read(string path) => File.ReadAllText(Path.Combine(root, path)).Replace("\r\n", "\n");
        var jobs = Read("src/SketchProMax/Chat/ChatPane.Jobs.cs");
        var tick = jobs.Substring(jobs.IndexOf("private void UpdateTick(JobBoard board)", StringComparison.Ordinal));
        tick = tick.Substring(0, tick.IndexOf("\n    }\n", StringComparison.Ordinal));
        // Bug 182 changed this: the jobs at work are paused for an update only after it waited JobPause.UpdatePauseAfter,
        // at the end of their current step, and for the update only (they carry on by themselves once it is in).
        check("update waits: a newer version pauses the jobs at work only after waiting, and only for the update",
            tick.Contains("_s.UpdateHold = ready;") && tick.Contains("JobPause.UpdatePausesNow(") && !tick.Contains("PauseAll(JobPause.ForUser")
            && tick.Split("PauseAll(").Length == 2 && tick.Contains("PauseAll(JobPause.ForUpdate)"), "");
        check("update waits: the pane checks a held update every minute, also with no job at work", Read("src/SketchProMax/Chat/ChatPane.cs").Contains("UpdateHoldCheckAll()"), "");
        var endRuns = jobs.Substring(jobs.IndexOf("private void EndRuns(string why", StringComparison.Ordinal));
        endRuns = endRuns.Substring(0, endRuns.IndexOf("\n    }\n", StringComparison.Ordinal));
        check("cut off: Revit closing or the chat being left cuts the jobs off (to carry on), never stops them for good", endRuns.Contains("board.CutOff(") , "");
        check("cut off: the chat opened carries them on with the cut-off message", jobs.Contains("JobPause.ForCutOff ? JobPause.CutOffCarryOn : JobPause.CarryOn"), "");
        check("carries on: a job that ended with a problem is sent on by itself outside autopilot runs too",
            jobs.Contains("(autopilot || Run is null) && _board is { } retry && Autopilot.RetryMessage(job, autopilot)"), "");
        check("stop says why: the Stop buttons say the user stopped it", jobs.Contains("StopJob(n, ByStop)") && jobs.Contains("card.StopPressed += n => StopJob(n, ByStop);"), "");
        var tool = Read("src/SketchProMax/Tools/ChatJobsTool.cs");
        check("stop says why: the main chat must give a reason to stop a job, said on its card",
            tool.Contains("\"reason\"") && tool.Contains("Say why in 'reason'") && tool.Contains("\"the main chat stopped it: \""), "");
        check("cut off: Revit closing cuts the jobs off", Read("src/SketchProMax/Chat/ChatPane.cs").Contains("pane.EndRuns(\"Revit closed while it worked\", now: true);"), "");
    }
}
