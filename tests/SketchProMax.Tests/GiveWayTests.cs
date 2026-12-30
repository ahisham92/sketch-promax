using SketchProMax.Revit;

/// <summary>
/// Jobs give way to the user (bug 180): moving around the model never holds them; answering in the chat or editing the
/// model does; no job step freezes Revit more than 10 s while the user is at it.
/// </summary>
internal static class GiveWayTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var s = TimeSpan.FromSeconds;
        var away = s(600);
        check("give way: scrolling and clicking in the model don't hold the jobs", !GiveWayMath.Holding(true, away, false, true, s(0.2)), "");
        check("give way: typing or clicking in the chat holds them", GiveWayMath.Holding(true, s(1), false, true, s(1)), "");
        check("give way: a few seconds after the chat they go on", !GiveWayMath.Holding(true, GiveWayMath.Quiet, false, true, away), "");
        check("give way: editing the model by hand holds them", GiveWayMath.Holding(true, away, true, true, s(0.5)), "");
        check("give way: an edit tool left open with nobody at Revit doesn't", !GiveWayMath.Holding(true, away, true, true, s(30)), "");
        check("give way: an edit tool with Revit not in front doesn't", !GiveWayMath.Holding(true, away, true, false, s(0.5)), "");
        check("give way: off in Settings never holds", !GiveWayMath.Holding(false, s(0.5), true, true, s(0.5)), "");
        check("give way: auto sync waits while the user uses Revit at all", GiveWayMath.Present(true, s(1)) && !GiveWayMath.Present(true, s(10)) && !GiveWayMath.Present(false, s(1)), "");

        check("give way: a step under 10 s is never stopped", !GiveWayMath.StopStep(true, true, s(0.5), s(9)), "");
        check("give way: a step the user waited 10 s on stops", GiveWayMath.StopStep(true, true, s(0.5), s(10.5)), "");
        check("give way: input in the minute before the step started stops it too", GiveWayMath.StopStep(true, true, s(15), s(12)), "");
        check("give way: input over a minute before the step started doesn't stop it", !GiveWayMath.StopStep(true, true, s(80), s(12)), "");
        check("give way: a long step with nobody at Revit carries on", !GiveWayMath.StopStep(true, true, s(200), s(60)), "");
        check("give way: a long step with Revit not in front carries on", !GiveWayMath.StopStep(true, false, s(0.5), s(30)), "");

        check("give way: a batch keeps going while the user only looks around", !GiveWayMath.LeaveRest(true, false, true, s(0.3), s(5)), "");
        check("give way: a batch leaves the rest at 10 s while the user is at Revit", GiveWayMath.LeaveRest(true, false, true, s(0.3), s(10)), "");
        check("give way: a batch leaves the rest after 1 s while the user answers or edits", GiveWayMath.LeaveRest(true, true, true, s(0.3), s(1.5))
            && !GiveWayMath.LeaveRest(true, true, true, s(0.3), s(0.5)), "");

        check("give way: place, sketch and edit tabs count as editing", GiveWayMath.EditingTab("Modify | Place Wall") && GiveWayMath.EditingTab("Modify | Create Floor Boundary")
            && GiveWayMath.EditingTab("Modify | Edit Profile"), "");
        check("give way: a selection's tab doesn't", !GiveWayMath.EditingTab("Modify | Walls") && !GiveWayMath.EditingTab("Modify | Multi-Select") && !GiveWayMath.EditingTab(null), "");

        var text = GiveWayMath.StopText(10);
        check("give way: the stop says nothing was kept and to carry on smaller", text.Contains("10 s") && text.Contains("Nothing") && text.Contains("smaller steps"), text);
    }
}

/// <summary>Getting a moment in Revit (bug 182): an update pauses the jobs at work by itself after a few minutes.</summary>
internal static class FrontTurnTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var t0 = new DateTime(2026, 12, 30, 15, 0, 0, DateTimeKind.Utc);
        var after = t0 + SketchProMax.Chat.JobPause.UpdatePauseAfter;
        check("update: waits a little for the jobs at work", !SketchProMax.Chat.JobPause.UpdatePausesNow(false, 2, t0, t0.AddMinutes(1)), "");
        check("update: then pauses them at their next step end by itself", SketchProMax.Chat.JobPause.UpdatePausesNow(false, 2, t0, after), "");
        check("update: nothing to pause when no job is at work", !SketchProMax.Chat.JobPause.UpdatePausesNow(false, 0, t0, after), "");
        check("update: not again while already paused", !SketchProMax.Chat.JobPause.UpdatePausesNow(true, 2, t0, after), "");
        check("update: not before it started waiting", !SketchProMax.Chat.JobPause.UpdatePausesNow(false, 2, default, after), "");
        check("update: asked for (chat_jobs update), it pauses the jobs without the wait", SketchProMax.Chat.JobPause.UpdatePausesNow(false, 2, t0, t0.AddSeconds(30), t0)
            && !SketchProMax.Chat.JobPause.UpdatePausesNow(false, 2, t0, t0.AddSeconds(30), t0.AddHours(-2)), "");
    }
}
