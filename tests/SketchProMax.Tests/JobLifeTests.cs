using SketchProMax.Chat;

/// <summary>
/// Bug 189: jobs marked as running with no AI process behind them held every worker place, and a job's 20 s wait for a
/// syncing Revit ended its run. JobLife carries such jobs on (or frees their place); a job's wait for Revit is tried again.
/// </summary>
internal static class JobLifeTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var t0 = new DateTime(2026, 12, 30, 17, 0, 0, DateTimeKind.Utc);
        ChatJob Job(string state, DateTime moved) => new() { Number = 26, State = state, Started = t0, Moved = moved };
        var running = Job(JobBoard.Running, t0);
        check("job life: a job at work with no run in this window, quiet 3 minutes, is an orphan",
            JobLife.Verdict(running, hasRun: false, processAlive: false, null, t0.AddMinutes(3)) == JobLife.Orphan, "");
        check("job life: one just started (under 3 minutes) is left alone",
            JobLife.Verdict(running, false, false, null, t0.AddMinutes(2)) == JobLife.Fine, "");
        check("job life: a live process thinking for a long time is never touched here",
            JobLife.Verdict(running, true, true, null, t0.AddHours(2)) == JobLife.Fine, "");
        check("job life: a process seen ended for a minute is dead; just ended, not yet",
            JobLife.Verdict(running, true, false, t0, t0.AddMinutes(1)) == JobLife.Dead && JobLife.Verdict(running, true, false, t0, t0.AddSeconds(30)) == JobLife.Fine, "");
        check("job life: a paused, queued or finished job is not judged",
            JobLife.Verdict(new ChatJob { State = JobBoard.Stopped, Paused = true, Started = t0 }, false, false, null, t0.AddHours(1)) == JobLife.Fine
            && JobLife.Verdict(Job(JobBoard.Queued, t0), false, false, null, t0.AddHours(1)) == JobLife.Fine
            && JobLife.Verdict(Job(JobBoard.Done, t0), false, false, null, t0.AddHours(1)) == JobLife.Fine, "");
        check("job life: after 3 tries within an hour its place is freed; older tries don't count",
            JobLife.GiveUp([t0, t0.AddMinutes(10), t0.AddMinutes(20)], t0.AddMinutes(30)) && !JobLife.GiveUp([t0.AddHours(-2), t0, t0.AddMinutes(5)], t0.AddMinutes(30)), "");

        var syncing = Job(JobBoard.Running, t0);
        syncing.Activity = JobBoard.Syncing;
        check("job watch: a job waiting on a sync isn't judged for an hour, then it is (its call never ended)",
            JobWatch.Judge(syncing, t0.AddMinutes(50)) == JobWatch.Fine && JobWatch.Judge(syncing, t0.AddMinutes(61)) == JobWatch.Stopped, "");
        check("job wait for Revit: a job's call tries again for about three minutes, and is told to call again, not to end its run",
            SketchProMax.Bridge.RevitTargets.JobActivateRetries * SketchProMax.Bridge.RevitTargets.JobActivatePause.TotalSeconds >= 60
            && SketchProMax.Bridge.RevitTargets.JobRevitBusy.Contains("don't end your run") && SketchProMax.Bridge.RevitTargets.JobRevitBusy.Contains("Call the same tool again"), "");
    }

    public static void Merge(Action<string, bool, string> check)
    {
        var holder = new Conversation { Id = "c9" };
        holder.Jobs.Add(new ChatJob { Number = 26, Key = "k26", Title = "mine" });
        var other = new Conversation { Id = "c9" };
        other.Jobs.Add(new ChatJob { Number = 26, Key = "k26", Title = "theirs" });
        other.Jobs.Add(new ChatJob { Number = 31, Key = "k31", Title = "new" });
        other.Jobs.Add(new ChatJob { Number = 32, Key = "k32", Title = "new too" });
        ChatStore.MergeNewer(holder, other, jobsHeldByThem: false);
        check("two windows (bug 189): the window holding the chat keeps jobs 31-32 the other window added, and its own copy of the rest",
            holder.Jobs.Select(j => j.Number).SequenceEqual([26, 31, 32]) && holder.Jobs[0].Title == "mine", string.Join(",", holder.Jobs.Select(j => j.Number)));
        var taker = new Conversation { Id = "c9" };
        taker.Jobs.Add(new ChatJob { Number = 33, Key = "k33", Title = "only here" });
        ChatStore.MergeNewer(taker, other, jobsHeldByThem: true);
        check("two windows (bug 189): a window taking the holder's list never drops a job only it has",
            taker.Jobs.Select(j => j.Number).SequenceEqual([26, 31, 32, 33]), string.Join(",", taker.Jobs.Select(j => j.Number)));
    }

    public static void RunSources(string root, Action<string, bool, string> check)
    {
        string Read(string path) => File.ReadAllText(Path.Combine(root, path)).Replace("\r\n", "\n");
        var jobs = Read("src/SketchProMax/Chat/ChatPane.Jobs.cs");
        var pane = Read("src/SketchProMax/Chat/ChatPane.cs");
        var body = jobs.Substring(jobs.IndexOf("private void JobLifeCheck()", StringComparison.Ordinal));
        body = body.Substring(0, body.IndexOf("\n    }\n", StringComparison.Ordinal));
        check("job life: a thread timer wakes the check every 30 s, started with the pane and stopped on hand-over and close",
            jobs.Contains("new System.Threading.Timer(") && jobs.Contains("Dispatcher.BeginInvoke(new Action(JobLifeCheck))") && pane.Contains("StartJobLife();")
            && pane.Contains("pane.StopJobLife();") && pane.Contains("StopBriefSweep();\n            StopJobLife();"), "");
        check("job life: every chat, only where this window holds it, never while paused",
            body.Contains("foreach (var s in Sessions") && body.Contains("HoldsChat()") && body.Contains("JobPause.On"), body);
        check("job life: carried on from where it was (cut off + carry on), or its place freed and reported, and logged",
            body.Contains("board.CutOff(job.Number, now, JobLife.Why(verdict))") && body.Contains("JobPause.CutOffCarryOn")
            && body.Contains("board.RunEnded(mine, false") && body.Contains("Report(mine)") && body.Contains("job_revived") && body.Contains("job_freed"), body);
        var took = jobs.Substring(jobs.IndexOf("private void TookOver()", StringComparison.Ordinal));
        took = took.Substring(0, took.IndexOf("\n    }\n", StringComparison.Ordinal));
        check("two windows (bug 189): taking a chat always reads the newest saved list, also when this window saved in between",
            took.Contains("ChatStore.Read(file) is { } theirs") && !took.Contains("SavedStamp"), took);
        var targets = Read("src/SketchProMax/Bridge/RevitTargets.cs");
        check("job wait for Revit: the 20 s activate wait is retried for job calls before anything is returned",
            targets.Contains("retry < JobActivateRetries") && targets.Contains("return Text(JobRevitBusy, true);"), "");
    }
}
