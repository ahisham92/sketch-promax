using SketchProMax.Chat;

/// <summary>
/// Take over and Hand back of one job (JobPause.Hold, JobBoard.TakeOver/HandBack, HandEdits): only that job stops, nothing
/// sends it on meanwhile, the user's own changes are kept (not other jobs' or a sync's) and it carries on from them. No Revit.
/// </summary>
internal static class TakeoverTests
{
    public static void Run(Action<string, bool, string> check)
    {
        JobPause.Reset();
        HandEdits.Reset();
        JobPause.StoreFile = null;
        try { Board(check); Edits(check); }
        finally
        {
            JobPause.Reset();
            HandEdits.Reset();
        }
    }

    private static void Board(Action<string, bool, string> check)
    {
        var now = new DateTime(2026, 12, 30, 10, 0, 0, DateTimeKind.Utc);
        var jobs = new List<ChatJob>();
        var board = new JobBoard(jobs);
        var a = board.Start("Tag doors", "Tag every door on levels 1 to 3.", now, true, out _)!;
        var b = board.Start("Wall warnings", "List the wall warnings.", now, true, out _)!;
        var c = board.Start("Sheet list", "Make the sheet list.", now, true, out _)!;
        board.ToStart(2, now);
        check("takeover: offered on a working or waiting job", JobBoard.CanTakeOver(a) && JobBoard.CanTakeOver(c), "");

        // A running job: held, its next call is refused, the others still run.
        check("takeover: a running job is set aside once its process ends", board.TakeOver(a.Number, now) == false, "");
        JobPause.Hold(a.Key);
        check("takeover: its next call runs nothing and tells it to stop; another job's call runs",
            JobPause.Enter(a.Key) is { } refused && refused.Contains("took this job over") && JobPause.Enter(b.Key) is null, "");
        JobPause.Exit(b.Key);
        check("takeover: its card says it is being handed over", JobBoard.StateLabel(a) == "Handing over to you…", JobBoard.StateLabel(a));
        check("takeover: once its run ends it is the user's", board.Pause(a.Number, now, JobPause.ForTakeover) && JobBoard.TakenOver(a)
            && JobBoard.StateLabel(a) == "Taken over by you" && a.Items.Last().Text == JobBoard.TakenOverNote, JobBoard.StateLabel(a));
        check("takeover: its place goes to the next job, which starts", board.ToStart(2, now).Select(s => s.Job).SequenceEqual([c]), "");

        // A waiting job: set aside at once.
        var d = board.Start("Grid dims", "Dimension the grids.", now, true, out _)!;
        check("takeover: a job waiting to start is the user's at once", board.TakeOver(d.Number, now) == true && JobBoard.TakenOver(d), "");
        check("takeover: a finished job can't be taken over", board.TakeOver(b.Number, now) is null || b.Active, "");

        // Nothing sends it on meanwhile.
        board.Message(a.Number, "Carry on with your task from where you stopped.", now);
        board.Message(a.Number, "use the 3 mm tag", now, fromUser: true);
        check("takeover: the coordinator's or the user's messages wait for it; it stays the user's",
            JobBoard.TakenOver(a) && a.Inbox.Count == 2 && board.ToStart(6, now).All(s => s.Job != a), string.Join(" | ", a.Inbox));
        check("takeover: Pause all's Continue and an update leave it alone",
            board.PausedJobs().All(j => j != a && j != d) && board.PausedJobs(forUpdateOnly: true).All(j => j != a) && board.LeftPausedByUpdate(now).All(j => j != a), "");
        check("takeover: still listed with the open jobs", JobBoard.ForSwitcher(jobs, false, null).Jobs.Contains(a), "");
        check("takeover: the coordinator is told not to redo it", board.Describe(3).Contains("took it over"), board.Describe(3));

        // Hand back (its session was kept: the pane sets HasSession when it first ran).
        a.HasSession = true;
        JobPause.Release(a.Key);
        check("takeover: Hand back opens it again with what the user changed first, then the messages that waited",
            board.HandBack(a.Number, "HANDBACK", now.AddMinutes(5)) && a.State == JobBoard.Queued && !a.Paused && a.Inbox.Count == 3 && a.Inbox[0] == "HANDBACK"
            && a.Items.Last().Text == JobBoard.HandedBackNote, string.Join(" | ", a.Inbox));
        check("takeover: Hand back on a job not taken over does nothing", !board.HandBack(b.Number, "x", now), "");
        check("takeover: its session is kept (it carries on, not from scratch)", board.ToStart(6, now).FirstOrDefault(s => s.Job == a) is { } go && go.Message.Text.Contains("HANDBACK")
            && !go.Message.Text.StartsWith("Your job (number"), "");
        check("takeover: a released job's calls run again", JobPause.Enter(a.Key) is null, "");
        JobPause.Exit(a.Key);
    }

    private static void Edits(Action<string, bool, string> check)
    {
        var from = new DateTime(2026, 12, 30, 10, 0, 0, DateTimeKind.Utc);
        string Cat(long id) => id < 100 ? "Doors" : "Walls";
        HandEdits.Record("Berth_detached", [1], [], [], ["Door"], Cat);
        check("hand edits: nothing is kept while no job is taken over", HandEdits.Take("k1") is null, "");
        HandEdits.Start("k1", from);
        HandEdits.Record("Berth_detached", [11, 12], [], [], ["Door", "Door"], Cat);
        HandEdits.Record("Berth_detached", [], [200], [], ["Move"], Cat);
        HandEdits.ToolStarted();
        HandEdits.Record("Berth_detached", [13], [201], [], ["Tag"], Cat);
        HandEdits.ToolEnded();
        HandEdits.Record("Berth_detached", [], [202], [], ["Synchronize with Central"], Cat);
        HandEdits.Record("Berth_detached", [], [203], [], ["Sketch ProMax: keep a copy"], Cat);
        HandEdits.Record("Berth_detached", [14], [], [], ["Door"], Cat);
        HandEdits.Record("Berth_detached", [], [], [14, 300], ["Delete"], Cat);
        check("hand edits: kept since Take over", HandEdits.Since("k1") == from, "");
        var text = HandEdits.Take("k1") ?? "";
        check("hand edits: the user's adds, changes and deletes with ids, categories and Revit commands",
            text.Contains("\"Berth_detached\"") && text.Contains("2 element(s) added (ids 11, 12)") && text.Contains("1 changed (ids 200)")
            && text.Contains("1 deleted (ids 300)") && text.Contains("Doors") && text.Contains("Door ×") && text.Contains("Move"), text);
        check("hand edits: another job's call, a sync and Sketch ProMax's own work are left out; added then deleted is nothing",
            !text.Contains("13") && !text.Contains("201") && !text.Contains("202") && !text.Contains("203") && !text.Contains("14"), text);
        check("hand edits: taken once", HandEdits.Take("k1") is null && !HandEdits.Watching, "");
        HandEdits.Start("k2", from);
        check("hand edits: nothing changed by hand says so", HandEdits.Take("k2") == "", "");
        var msg = HandEdits.HandBackMessage("In \"M\": 1 element(s) added (ids 5).", from, from.AddMinutes(12));
        check("hand back: the job reads the user's changes back, keeps them and does only what is left",
            msg.Contains("12 minutes") && msg.Contains("ids 5") && msg.Contains("never undo") && msg.Contains("only what is still left"), msg);
        check("hand back: unknown changes after a restart: it reads the model back first",
            HandEdits.HandBackMessage(null, from, from).Contains("couldn't be listed") && HandEdits.HandBackMessage("", from, from).Contains("no change"), "");
    }
}
