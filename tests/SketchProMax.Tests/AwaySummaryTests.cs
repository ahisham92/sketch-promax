using SketchProMax.Chat;

/// <summary>"While you were away" (Chat.AwaySummary): what the jobs did while nobody used the PC. No Revit here.</summary>
internal static class AwaySummaryTests
{
    public static void Run(Action<string, bool, string> check)
    {
        AwaySummary.Reset();
        var left = new DateTime(2026, 12, 30, 8, 0, 0, DateTimeKind.Utc);
        var now = left.AddHours(2);
        ChatJob Job(int n, string title, string state, int endedMin, string summary = "") => new()
        {
            Number = n, Title = title, State = state, Summary = summary, Ended = endedMin < 0 ? default : left.AddMinutes(endedMin),
        };
        var jobs = new List<ChatJob>
        {
            Job(1, "Sheets for level 1", JobBoard.Done, -30, "Old work."),
            Job(2, "B4-6 to the 7-14 pattern", JobBoard.Done, 40, "Made 12 floors and 8 openings on B4 to B6. Checked each one in the model."),
            Job(3, "Tag the piles", JobBoard.Failed, 70, "Revit couldn't place tags in view A-101 because it is a dependent view."),
            Job(4, "Dimension the grids", JobBoard.Running, -1),
            Job(5, "Check of job 2", JobBoard.Done, 45, "All good.") ,
            new() { Number = 6, Title = "Big clash run", State = JobBoard.Stopped, OverBudget = true, Ended = left.AddMinutes(90) },
            Job(7, "Stopped by hand", JobBoard.Stopped, 50),
        };
        jobs[4].ReviewOf = 2;
        var popups = new List<string> { "Revit asked \"Discard the floor edit?\": answered Cancel." };
        var text = AwaySummary.Build(jobs, popups, "", left, now, t => t.AddHours(2)) ?? "";
        check("away summary: the heading says from when to when on his clock", text.StartsWith("While you were away (10:00 to 12:00)"), text);
        check("away summary: finished jobs with the first sentence of the report", text.Contains("Finished (1):") && text.Contains("Job 2 \"B4-6 to the 7-14 pattern\": Made 12 floors and 8 openings on B4 to B6")
            && !text.Contains("Checked each one"), text);
        check("away summary: a job that ended with a problem says why", text.Contains("Ended with a problem (1):") && text.Contains("Job 3 \"Tag the piles\": Revit couldn't place tags"), text);
        check("away summary: a job paused at its budget is listed, one stopped by hand is not", text.Contains("Paused (1):") && text.Contains("paused at its budget") && !text.Contains("Stopped by hand"), text);
        check("away summary: still working and the pop-ups answered", text.Contains("Still working: job 4") && text.Contains("Pop-ups answered (1):") && text.Contains("answered Cancel."), text);
        check("away summary: earlier work and a job's own check are left out", !text.Contains("Sheets for level 1") && !text.Contains("Check of job 2"), text);
        check("away summary: nothing happened, no card", AwaySummary.Build([Job(4, "Dimension the grids", JobBoard.Running, -1)], [], "", left, now) is null, "");
        var many = Enumerable.Range(1, 8).Select(i => $"Revit asked \"Question {i}\": answered OK.").ToList();
        var longText = AwaySummary.Build([], many, "", left, now) ?? "";
        check("away summary: long lists are cut with and N more", longText.Contains("Pop-ups answered (8):") && longText.Contains("and 3 more") && !longText.Contains("Question 6"), longText);
        var away = "While you were away: Revit asked \"Discard the floor edit?\": answered Cancel. Skipped a step only you can do (cut_slab): finish the sketch.";
        var merged = AwaySummary.Build([], popups, away, left, now) ?? "";
        check("away summary: away mode's list is folded in without saying a pop-up twice", merged.Contains("Also:") && merged.Contains("finish the sketch")
            && merged.Split("Discard the floor edit").Length == 2, merged);

        // Coming back: 15 quiet minutes, then the mouse moves.
        DateTime? back = null;
        void OnBack(DateTime t) => back = t;
        AwaySummary.Back += OnBack;
        var t0 = left;
        check("away summary: a short break shows nothing", !AwaySummary.Watch(TimeSpan.FromMinutes(10), t0) && !AwaySummary.Watch(TimeSpan.FromSeconds(1), t0.AddMinutes(10)) && back is null, "");
        AwaySummary.Watch(TimeSpan.FromMinutes(16), t0.AddMinutes(16));
        AwaySummary.Watch(TimeSpan.FromMinutes(40), t0.AddMinutes(40));
        var came = AwaySummary.Watch(TimeSpan.FromSeconds(1), t0.AddMinutes(41));
        check("away summary: back after a quiet stretch says when he left", came && back == t0, back?.ToString("o") ?? "null");
        check("away summary: only once per return", !AwaySummary.Watch(TimeSpan.FromSeconds(1), t0.AddMinutes(42)), "");
        check("away summary: input that can't be read never counts as away", !AwaySummary.Watch(TimeSpan.Zero, t0.AddMinutes(43)), "");
        AwaySummary.Back -= OnBack;

        AwaySummary.Popup("Job 2 (Sam): Revit asked \"Delete the view?\": answered Cancel.", left.AddMinutes(5));
        AwaySummary.Popup("Revit asked \"Old one\": answered OK.", left.AddMinutes(-5));
        var since = AwaySummary.PopupsSince(left);
        check("away summary: only pop-ups since he left", since.Count == 1 && since[0].StartsWith("Job 2 (Sam)"), string.Join(" | ", since));
        check("away summary: the activity log's pop-up kind is the one the dialogs write", AwaySummary.PopupKind == "popup_answered", "");
        check("away summary: a report's first sentence keeps short openings whole", AwaySummary.FirstSentence("Done. Made 3 sheets.") == "Done. Made 3 sheets"
            && AwaySummary.FirstSentence("**Made** 4 `levels` on the berth deck. Then checked.") == "Made 4 levels on the berth deck", AwaySummary.FirstSentence("Done. Made 3 sheets."));
        AwaySummary.Popup("Job 3: Revit asked \"Save the family?\": left for you.", left.AddMinutes(6), left: true);
        check("away summary: a pop-up left for the user is kept apart", AwaySummary.LeftSince(left).Count == 1 && AwaySummary.PopupsSince(left).Count == 1, "");
        var leftText = AwaySummary.Build([], AwaySummary.PopupsSince(left), "", left, now, leftForYou: AwaySummary.LeftSince(left)) ?? "";
        check("away summary: pop-ups left for him have their own group", leftText.Contains("Pop-ups left for you (1):") && leftText.Contains("Save the family"), leftText);
        var awayLine = "While you were away: Revit asked \"Delete the view?\": answered Cancel.";
        var once = AwaySummary.Build([], AwaySummary.PopupsSince(left), awayLine, left, now) ?? "";
        check("away summary: the same pop-up worded differently by away mode is said once", once.Split("Delete the view").Length == 2 && !once.Contains("Also:"), once);
        AwaySummary.Reset();
    }
}
