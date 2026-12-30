using SketchProMax.Chat;

/// <summary>Autopilot's rules: what the coordinator is told, the answers given for the user, pausing at limits, the report.</summary>
internal static class AutopilotTests
{
    private static bool Test(Func<bool> f) => f();

    public static void Run(Action<string, bool, string> check)
    {
        var now = new DateTimeOffset(2026, 10, 29, 23, 0, 0, TimeSpan.Zero);
        var run = new AutopilotRun { Goal = "Tag every wall and make sheets for levels 1-6", State = AutopilotRun.Running, Started = now.UtcDateTime.AddHours(-2) };

        // What the coordinator is told: plan first, then work alone as a senior, with a final report that ends the run.
        var plan = Autopilot.PlanRequest(run.Goal);
        check("autopilot: the goal is planned after reading, with read-only jobs, so questions come now", plan.Contains(run.Goal) && plan.Contains("read-only jobs")
            && plan.Contains("can't change anything before the plan is approved"), plan);
        check("autopilot: the plan ends with every question at once, each with its assumed answer", plan.Contains(Autopilot.QuestionsHeading) && plan.Contains("one numbered list")
            && plan.Contains("answer you will assume") && plan.Contains("Ask nothing later"), plan);
        check("autopilot: while reading jobs are out, no plan yet", Autopilot.PlanReports(2).Contains("2 reading job(s) are still working") && Autopilot.PlanReports(2).Contains("without the plan"), "");
        check("autopilot: once they reported, the plan and the questions", Autopilot.PlanReports(0).Contains("Now answer with the plan") && Autopilot.PlanReports(0).Contains(Autopilot.QuestionsHeading), "");
        var approved = Autopilot.Approved(run);
        check("autopilot: approved, it never asks and takes the best way, not merely the safest", approved.Contains("Never ask the user") && approved.Contains("best way")
            && approved.Contains("change and delete whatever the goal needs") && approved.Contains(Autopilot.DoneMark), approved);
        check("autopilot: it never waits for a go-ahead, even where a brief says so", approved.Contains("Never stop to wait for the user's confirmation")
            && approved.Contains("even where an earlier message or a brief says to wait") && Autopilot.Review(run).Contains("Don't wait for the user's go-ahead")
            && Autopilot.Nudge(run).Contains("don't wait for their go-ahead"), approved);
        check("autopilot: every worker kept busy, nothing held back for a slow job", approved.Contains("Keep every worker busy") && approved.Contains("never hold parts back")
            && Autopilot.Review(run).Contains("stopped for no progress"), "");
        check("autopilot: the coordinator knows a review team checks the goal", approved.Contains("review team checks every item"), "");
        check("autopilot: a brief in a run never adds a wait", PromptBriefs.PlanMessage("yes please do so", [], [], autopilot: true).Contains("Never add a step, rule or assumption that makes it wait")
            && !PromptBriefs.PlanMessage("yes please do so", [], []).Contains("autopilot run"), "");
        check("autopilot: reports are reviewed against the goal, not just told", Autopilot.Review(run).Contains("review these reports") && Autopilot.Review(run).Contains(run.Goal), "");
        check("autopilot: a quiet turn gets a nudge that names the goal", Autopilot.Nudge(run).Contains("No job is open") && Autopilot.Nudge(run).Contains(run.Goal), "");
        // What the user writes after the start (how to do the plans, say) stays with the goal: every prompt, every job and
        // the review team carry it, in full (31 Oct 2026: comments were lost after their turn and the goal was cut at 400).
        var heard = new AutopilotRun { Goal = run.Goal + " " + new string('x', 600) + " END-OF-GOAL", State = AutopilotRun.Running, Started = run.Started };
        Autopilot.Heard(heard, "On the plans, put the grid bubbles at the top and left only");
        Autopilot.Heard(heard, "On the plans, put the grid bubbles at the top and left only");
        check("autopilot: a comment written mid-run is kept once", heard.Said.Count == 1, string.Join("|", heard.Said));
        check("autopilot: the full goal and the comment reach every prompt", new[] { Autopilot.Nudge(heard), Autopilot.Review(heard), Autopilot.Approved(heard),
            Autopilot.Resume(heard, "x"), GoalReview.SendBack(heard, "- sheets"), GoalReview.Task(heard, 0, "") }
            .All(t => t.Contains("END-OF-GOAL") && t.Contains("grid bubbles at the top and left only") && t.Contains("wins over the goal and the plan")), Autopilot.Nudge(heard));
        check("autopilot: the user's how-to is a requirement, copied into each job's task", Autopilot.Approved(heard).Contains("do it their way exactly")
            && Autopilot.Approved(heard).Contains("word for word"), "");
        check("autopilot: jobs get the user's words themselves", Autopilot.UserWords.Contains("grid bubbles") && Autopilot.JobWords().Contains("do it their way exactly"), Autopilot.JobWords());
        check("autopilot: the review team checks how the user said to do it", GoalReview.Task(heard, 1, "").Contains("including HOW they said to do it"), "");
        Autopilot.UserWords = "";
        check("autopilot: no run, no words added to jobs", Autopilot.JobWords() == "", "");
        check("autopilot: a run that hasn't started keeps nothing (its changes go into the goal)", Test(() => { var r = new AutopilotRun(); Autopilot.Heard(r, "x"); return r.Said.Count == 0; }), "");

        // A run from before the words were kept: what the user wrote in its chat since the start is gathered once.
        var old = new AutopilotRun { Goal = "Berth plans", State = AutopilotRun.Running, Started = run.Started };
        var items = new List<(DateTime, string, string)>
        {
            (run.Started.AddMinutes(-5), "user", "Berth plans"),
            (run.Started.AddHours(1), "user", "Plans at 1:200, north up"),
            (run.Started.AddHours(2), "assistant", "On it"),
            (run.Started.AddHours(3), "user", "Use the berth title block\n\n(from your phone)"),
        };
        check("autopilot: comments written before the update are gathered from the chat", Autopilot.Backfill(old, items)
            && old.Said.SequenceEqual(new[] { "Plans at 1:200, north up", "Use the berth title block" }), string.Join("|", old.Said));
        check("autopilot: gathered once only", !Autopilot.Backfill(old, items) && old.Said.Count == 2, "");
        check("autopilot: the coordinator rechecks the work against every comment", Autopilot.Recheck(old).Contains("one by one") && Autopilot.Recheck(old).Contains("north up"), "");
        Autopilot.UserWords = "";

        // A job that ends with a problem during a run is tried again by itself, twice at most, not for the usage limit.
        var failed = new ChatJob { Number = 117, State = JobBoard.Failed, Summary = "It stopped unexpectedly. Send it a message to try again." };
        check("autopilot: a failed job is tried again by itself", Autopilot.RetryMessage(failed) is { } m && m.Contains("try 1 of 2") && m.Contains("stopped unexpectedly")
            && m.Contains("smaller steps"), Autopilot.RetryMessage(failed) ?? "");
        failed.AutoRetries = Autopilot.MaxRetries;
        check("autopilot: twice at most", Autopilot.RetryMessage(failed) is null, "");
        check("autopilot: not for the usage limit (the run pauses) or a done job", Autopilot.RetryMessage(new ChatJob { State = JobBoard.Failed, Summary = "Your plan's usage limit is reached" }) is null
            && Autopilot.RetryMessage(new ChatJob { State = JobBoard.Done }) is null, "");

        // Lost access to the plan (1 Nov 2026): the run pauses and says so, instead of failing every job for hours.
        const string orgOff = "Your organization has disabled Claude subscription access for Claude Code · Use an Anthropic API key instead, or ask your admin to enable access";
        check("autopilot: an organisation turning subscription access off is lost access", Autopilot.LostAccess(orgOff) && Autopilot.LostAccess("Not logged in · Please run /login")
            && !Autopilot.LostAccess("The wall could not be joined."), "");
        check("autopilot: lost access is not retried job by job (the run pauses)", Autopilot.RetryMessage(new ChatJob { State = JobBoard.Failed, Summary = orgOff }) is null, "");
        check("autopilot: the pause says what happened and how to carry on", Autopilot.AccessNote(orgOff).Contains("Sign in") && Autopilot.AccessNote(orgOff).Contains("Nothing is lost")
            && Autopilot.AccessRetry == TimeSpan.FromMinutes(20), Autopilot.AccessNote(orgOff));

        check("review team: what was not done comes back as a checklist, each item read back", GoalReview.SendBack(run, "- x").Contains("give EVERY item to a job")
            && GoalReview.SendBack(run, "- x").Contains("reads the result back"), "");
        check("review team: what the user said to hold is not a gap", GoalReview.Task(run, 1, "").Contains("said to hold, skip or leave"), "");

        check("autopilot: the final mark ends the run", ("All done.\n" + Autopilot.DoneMark).Contains(Autopilot.DoneMark), "");

        // Answering for the user: every approval is given (a backup was saved), dialogs get Cancel, No or OK.
        check("autopilot: approvals are given while the user is away", Autopilot.Allows("It deletes elements, and other elements go with them.").Allow, "");
        check("autopilot: a dialog with Cancel is cancelled", Autopilot.SafeResult(-1) == 2 && Autopilot.SafeResult(1) == 2 && Autopilot.SafeResult(3) == 2, "");
        check("autopilot: Yes/No gets No, OK only gets OK", Autopilot.SafeResult(4) == 7 && Autopilot.SafeResult(0) == 1 && Autopilot.ResultName(7) == "No", "");

        // Pop-ups raised by our own work are answered whether or not the user is there (30 Dec 2026).
        var discardText = "Do you want to discard the changes made in this edit mode?";
        check("pop-ups: our own failed edit is discarded so the job carries on", PopupAnswer.Choices(-1, "", discardText, false)[0] == PopupAnswer.Yes, "");
        check("pop-ups: an edit the user had open is never discarded", !PopupAnswer.Choices(-1, "", discardText, true).Contains(PopupAnswer.Yes)
            && !PopupAnswer.Choices(-1, "", discardText, true).Contains(PopupAnswer.Ok) && PopupAnswer.Choices(-1, "", discardText, true)[0] == PopupAnswer.Cancel, "");
        check("pop-ups: other task dialogs get Cancel, then No, Close, OK", PopupAnswer.Choices(-1, "TaskDialog_Something", "Elements were changed.", false).SequenceEqual([2, 7, 8, 1]), "");
        const string notSynced = "Your model N1-RVT-X_someone.rvt contains changes that have not been synchronized with the central model. What do you want to do?";
        const string notSaved = "You have made changes to model N1-RVT-X_someone.rvt that have not been saved.  What do you want to do?";
        check("bug 168: the close question is known by text or id, and names its model", PopupAnswer.AsksToSaveOnClose("", notSaved)
            && PopupAnswer.AsksToSaveOnClose("TaskDialog_Changes_Not_Saved", "") && !PopupAnswer.AsksToSaveOnClose("TaskDialog_Project_Not_Saved_Recently", "You have not saved your project recently.  What do you want to do?")
            && !PopupAnswer.AsksToSyncOnClose("TaskDialog_Changes_Not_Saved", notSaved)
            && PopupAnswer.ModelIn(notSaved) == "N1-RVT-X_someone.rvt" && PopupAnswer.ModelIn(notSynced) == "N1-RVT-X_someone.rvt" && PopupAnswer.ModelIn("Elements were changed.") == "", "");
        check("bug 168: Changes Not Synchronized with Central is known by text or id", PopupAnswer.AsksToSyncOnClose("", notSynced)
            && PopupAnswer.AsksToSyncOnClose("TaskDialog_Changes_Not_Synchronized_With_Central", "") && PopupAnswer.AsksToSyncOnClose("TaskDialog_Local_Changes_Not_Synchronized_With_Central", "")
            && !PopupAnswer.AsksToSyncOnClose("", "Synchronize with central completed.") && !PopupAnswer.AsksToSyncOnClose("TaskDialog_Something", "Elements were changed.")
            && !PopupAnswer.AsksToSyncOnClose("Dialog_Revit_AccessingFile", ""), "");
        check("bug 168: it is answered with Synchronize with central (the first option), never one that drops the changes", PopupAnswer.SyncWithCentral == 1001, "");
        PopupAnswer.ForgetSyncTries();
        var syncAt = new DateTime(2026, 12, 30, 14, 31, 0);
        check("bug 168: a sync that can't go through is answered twice, then waits for a click", PopupAnswer.TakeSyncTry("A", syncAt) && PopupAnswer.TakeSyncTry("A", syncAt.AddSeconds(30))
            && !PopupAnswer.TakeSyncTry("A", syncAt.AddMinutes(1)) && PopupAnswer.TakeSyncTry("B", syncAt.AddMinutes(1)) && PopupAnswer.TakeSyncTry("A", syncAt.AddMinutes(11)), "");
        PopupAnswer.ForgetSyncTries();
        check("pop-ups: a message box gets its safe button", PopupAnswer.Choices(4, "", "Continue?", false).SequenceEqual([7]) && PopupAnswer.Choices(0, "", "Done.", false).SequenceEqual([1]), "");
        check("pop-ups: discard questions are known by text or id", PopupAnswer.AsksToDiscard("", "Quit editing the sketch?") && PopupAnswer.AsksToDiscard("TaskDialog_Discard_Edits", "")
            && !PopupAnswer.AsksToDiscard("", "Line in Sketch is slightly off axis") && !PopupAnswer.AsksToDiscard("", ""), "");
        check("pop-ups: the job hears what was asked and answered", PopupAnswer.Line("Discard edits?", 6, false, true).Contains("answered Yes")
            && PopupAnswer.Line("Discard edits?", 2, true, true).Contains("kept, not discarded") && PopupAnswer.Name(1002) == "option 2", "");

        // Usage: pause at 90 %, carry on when the limit resets; a weekly pause waits for Resume when the setting says so.
        PlanUsage Usage(string key, double used, DateTimeOffset? reset) => new() { Windows = [new UsageWindow(key, used, reset, now)] };
        check("autopilot: under 90 % it keeps going", !Autopilot.ShouldPause(Usage(PlanUsage.FiveHour, 0.85, now.AddHours(1)), now, true).Pause, "");
        var five = Autopilot.ShouldPause(Usage(PlanUsage.FiveHour, 0.92, now.AddHours(1)), now, resumeWeekly: false);
        check("autopilot: at 90 % of the 5-hour limit it pauses until the reset", five.Pause && five.Until == now.AddHours(1), five.Why);
        var week = Autopilot.ShouldPause(Usage(PlanUsage.Weekly, 0.95, now.AddDays(2)), now, resumeWeekly: true);
        check("autopilot: a weekly limit carries on at its reset by default", week.Pause && week.Until == now.AddDays(2), "");
        check("autopilot: with weekly resume off it waits for Resume", Autopilot.ShouldPause(Usage(PlanUsage.Weekly, 0.95, now.AddDays(2)), now, resumeWeekly: false).Until is null, "");
        check("autopilot: a limit that already reset doesn't pause", !Autopilot.ShouldPause(Usage(PlanUsage.FiveHour, 0.99, now.AddMinutes(-1)), now, true).Pause, "");
        check("autopilot: extra usage doesn't pause", !Autopilot.ShouldPause(Usage(PlanUsage.Extra, 0.99, now.AddHours(1)), now, true).Pause, "");

        // Settings > Chat > Autopilot: its own 5-hour maximum, and its share of the week.
        var at80 = Autopilot.ShouldPause(Usage(PlanUsage.FiveHour, 0.81, now.AddHours(2)), now, true, 0.80, 0.25, 0);
        check("autopilot: a 5-hour maximum of 80 % pauses at 81 % until the reset", at80.Pause && at80.Until == now.AddHours(2) && !at80.WeekCap && at80.Why.Contains("80%"), at80.Why);
        check("autopilot: under its 5-hour maximum it keeps going", !Autopilot.ShouldPause(Usage(PlanUsage.FiveHour, 0.92, now.AddHours(2)), now, true, 0.95, 0.25, 0.1).Pause, "");
        var share = Autopilot.ShouldPause(Usage(PlanUsage.Weekly, 0.40, now.AddDays(3)), now, true, 0.90, 0.25, 0.26);
        check("autopilot: its share of the week used pauses it until the week resets", share.Pause && share.WeekCap && share.Until == now.AddDays(3) && share.Why.Contains("25%"), share.Why);
        check("autopilot: its share of the week waits for Resume when weekly resume is off",
            Autopilot.ShouldPause(Usage(PlanUsage.Weekly, 0.40, now.AddDays(3)), now, false, 0.90, 0.25, 0.26) is { Pause: true, Until: null, WeekCap: true }, "");
        check("autopilot: under its share of the week it keeps going", !Autopilot.ShouldPause(Usage(PlanUsage.Weekly, 0.40, now.AddDays(3)), now, true, 0.90, 0.25, 0.20).Pause, "");
        check("autopilot: no share of the week (0) never pauses for it", !Autopilot.ShouldPause(Usage(PlanUsage.Weekly, 0.40, now.AddDays(3)), now, true, 0.90, 0, 0.9).Pause, "");

        // The report: how it ended, its own jobs (not the chat's earlier ones), what was answered for the user.
        run.JobsBefore = 1;
        run.State = AutopilotRun.Done;
        run.Ended = now.UtcDateTime;
        run.Backup = @"C:\Models\Tower autopilot backup 2026-10-29 2100.rvt";
        run.Log.Add(new AutopilotEntry { Time = now.UtcDateTime, Kind = AutopilotEntry.Popup, Text = "Revit asked \"Delete the level?\": answered Cancel." });
        List<ChatJob> jobs = [new() { Number = 1, Title = "Earlier", State = JobBoard.Done }, new() { Number = 2, Title = "Tag walls", State = JobBoard.Done }, new() { Number = 3, Title = "Sheets", State = JobBoard.Failed }];
        var report = Autopilot.Report(run, jobs, now.UtcDateTime);
        check("autopilot: the report says it is met, how long, and the backup", report.Contains("the goal is met") && report.Contains("2 h 0 min") && report.Contains("autopilot backup"), report);
        check("autopilot: the report lists its own jobs only", report.Contains("Job 2 \"Tag walls\": done") && report.Contains("Job 3 \"Sheets\": ended with a problem") && !report.Contains("Earlier"), report);
        check("autopilot: the report lists the popups answered", report.Contains("Popups answered for you** (1)") && report.Contains("answered Cancel"), report);

        check("autopilot: met without a review round says so plainly", !report.Contains("review team"), report);
        run.ReviewRound = 1;
        check("autopilot: met after the review team says it was checked", Autopilot.Report(run, jobs, now.UtcDateTime).Contains("the goal is met, checked by the review team"), "");
        var short_ = new AutopilotRun { Goal = run.Goal, State = AutopilotRun.Stopped, PauseWhy = "the review team still found work not done after 5 rounds", Started = run.Started, Ended = run.Ended,
            Gaps = "Modelling:\n- PVC pipes: none modelled; place PVC-01 to PVC-04" };
        var shortReport = Autopilot.Report(short_, jobs, now.UtcDateTime);
        check("autopilot: stopped short, the report never says met and lists what is still not done", !shortReport.Contains("goal is met") && shortReport.Contains("Still not done")
            && shortReport.Contains("PVC pipes: none modelled"), shortReport);

        // Bug 141: answers typed while the plan is made are added to the goal, never put in its place.
        var asked = new AutopilotRun { Goal = "Detailed design package for the quay: demolition sequence sheets, pile repair details", State = AutopilotRun.Planning };
        asked.Goal = Autopilot.AddToGoal(asked, "1- Project number X100 2- Part A is the left part 5. 16m is the spacing");
        check("autopilot: answers while planning keep the goal and add the answers", asked.Goal.StartsWith("Detailed design package") && asked.Goal.Contains("demolition sequence")
            && asked.Goal.Contains("More from the user (answers and details): 1- Project number X100"), asked.Goal);
        asked.State = AutopilotRun.Approval;
        asked.Goal = Autopilot.AddToGoal(asked, "3- grids named 1-A 2-A");
        check("autopilot: a change at approval is added too, the first words still there", asked.Goal.StartsWith("Detailed design package") && asked.Goal.Contains("16m is the spacing")
            && asked.Goal.EndsWith("Change from the user: 3- grids named 1-A 2-A"), asked.Goal);
        check("autopilot: the first message is the goal, the same words twice are kept once", Autopilot.AddToGoal(new AutopilotRun(), " Model the deck ") == "Model the deck"
            && Autopilot.AddToGoal(asked, "3- grids named 1-A 2-A") == asked.Goal, "");
        // The review team: two reviewers side by side, read-only, met only when both say so; else it goes back.
        var goal = new AutopilotRun { Goal = "Berths 7-11 package: existing model, PVC pipes, sheets Rev 0 dated 05-11\nChange from the user: TL is inside the Revit model", Plan = "Stage 1 ...\n## When the goal is met\nEvery sheet passes the issue check.", State = AutopilotRun.Running, ReviewRound = 1 };
        var task0 = GoalReview.Task(goal, 0, "Done: 110 sheets.");
        var task1 = GoalReview.Task(goal, 1, "Done: 110 sheets.");
        check("review team: one reviewer for the modelling, one for the drawings and files", GoalReview.Parts.Length == 2 && task0.Contains("the modelling") && task1.Contains("drawings and deliverables")
            && task1.Contains("list_revit_models"), task1);
        check("review team: each gets the user's goal with their answers, the plan's checks and the claims", task0.Contains("TL is inside the Revit model") && task0.Contains("When the goal is met")
            && task0.Contains("claims to check, not proof") && task0.Contains("Done: 110 sheets."), task0);
        check("review team: items come from the user's words, checked in the model, not the reports", task0.Contains("from the goal, their answers and what they wrote since") && task0.Contains("(not from the plan or the report)")
            && task0.Contains("A report saying it is done is not proof"), task0);
        check("review team: left for later or 'to confirm' counts as not done unless the user allowed it", task0.Contains("left for later") && task0.Contains("when the user didn't allow that"), task0);
        check("review team: they never change anything and end with the verdict line", task0.Contains("Don't change anything") && task0.Contains(GoalReview.MetWord) && task0.Contains(GoalReview.NotMetWord), task0);
        ChatJob Reviewer(int n, string title, string summary, string state = JobBoard.Done) => new() { Number = n, Title = title, State = state, Summary = summary, GoalCheck = 1, ReadOnly = true };
        var met = Reviewer(30, "Review: modelling", "Checked 12 items, all there.\n**GOAL MET**");
        var notMet = Reviewer(31, "Review: drawings and files", "Checked 9 items.\nGOAL NOT MET:\n- PDF set: not exported\n- Berths 7-11 sheets: Rev 0 missing on 6 of 30");
        check("review team: a GOAL MET line is met", GoalReview.Verdict(met).Met, "");
        var v = GoalReview.Verdict(notMet);
        check("review team: GOAL NOT MET is not met (never read as MET), with its list", !v.Met && v.Gaps.Contains("PDF set: not exported") && v.Gaps.Contains("6 of 30"), v.Gaps);
        check("review team: a reviewer with no verdict is not taken as met", !GoalReview.Verdict(Reviewer(32, "Review: modelling", "I looked around.")).Met, "");
        check("review team: a reviewer that couldn't finish is not taken as met", GoalReview.Verdict(Reviewer(33, "Review: modelling", "", JobBoard.Failed)) is { Met: false } f && f.Gaps.Contains("couldn't finish"), "");
        check("review team: met only when every reviewer says so", GoalReview.Combine([met, Reviewer(34, "Review: drawings and files", "GOAL MET")]).Met && !GoalReview.Combine([met, notMet]).Met
            && !GoalReview.Combine([]).Met, "");
        var gaps = GoalReview.Combine([met, notMet]).Gaps;
        check("review team: the gaps say which side they come from", gaps.StartsWith("drawings and files:") && gaps.Contains("PDF set"), gaps);
        var back = GoalReview.SendBack(goal, gaps);
        check("review team: the gaps go back to the coordinator to carry on, without stopping or asking", back.Contains("NOT met yet") && back.Contains("PDF set") && back.Contains("Don't stop")
            && back.Contains("round 1 of " + GoalReview.MaxRounds) && back.Contains(Autopilot.DoneMark), back);
        check("review team: rounds with no progress are limited", GoalReview.MoreRounds(new AutopilotRun { ReviewRound = 9, StuckRounds = GoalReview.MaxRounds - 1 })
            && !GoalReview.MoreRounds(new AutopilotRun { ReviewRound = 9, StuckRounds = GoalReview.MaxRounds })
            && !GoalReview.MoreRounds(new AutopilotRun { ReviewRound = GoalReview.HardMaxRounds }), "");
        var progress = new AutopilotRun();
        GoalReview.Counted(progress, 30); GoalReview.Counted(progress, 20); GoalReview.Counted(progress, 12);
        check("review team: rounds that leave fewer items don't count toward the limit", progress.StuckRounds == 0, progress.StuckRounds.ToString());
        GoalReview.Counted(progress, 12);
        check("review team: a round with no fewer items counts", progress.StuckRounds == 1, "");
        goal.Gaps = gaps;
        check("review team: the next round checks last round's gaps first", GoalReview.Task(goal, 0, "").Contains("check them first") && GoalReview.Task(goal, 0, "").Contains("PDF set"), "");
        var board = new JobBoard([]);
        var rev = board.StartGoalCheck("Review: modelling", task0, 1, now.UtcDateTime);
        check("review team: a reviewer is a read-only job of its round, not checked itself by a teammate", rev.GoalCheck == 1 && rev.ReadOnly && rev.State == JobBoard.Queued
            && !JobReview.Wanted(JobReview.Always, true, new ChatJob { State = JobBoard.Done, GoalCheck = 1 }), "");

        // Reading before the plan is approved: read-only; approval lets those jobs change the model, never a reviewer.
        var reading = board.Start("Read as-built drawings", "Read the as-built folder", now.UtcDateTime, force: true, out _)!;
        board.ReadOnlyUntilStarted();
        check("autopilot: jobs started before approval may only read", board.Find(reading.Number)!.ReadOnly, "");
        board.AllowChanges();
        check("autopilot: approved, the reading jobs may change the model, reviewers still can't", !board.Find(reading.Number)!.ReadOnly && board.Find(rev.Number)!.ReadOnly, "");

        // The banner says where it is.
        var paused = new AutopilotRun { State = AutopilotRun.Paused, PausedUntil = now.AddHours(1), PauseWhy = "The current session (5-hour limit) is nearly used up." };
        check("autopilot: paused, the banner says until when", Autopilot.Banner(paused, 0, now).Contains("paused until"), Autopilot.Banner(paused, 0, now));
        check("autopilot: waiting for approval, the banner says so", Autopilot.Banner(new AutopilotRun { State = AutopilotRun.Approval }, 0, now).Contains("approve"), "");
    }
}
