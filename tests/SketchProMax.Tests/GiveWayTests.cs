using SketchProMax.Revit;

/// <summary>Jobs give way while the user works in Revit (bug 180): when a job call waits and when a running code call stops.</summary>
internal static class GiveWayTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var s = TimeSpan.FromSeconds;
        check("give way: the user at Revit just now holds the jobs", GiveWayMath.Working(true, true, s(1)), "");
        check("give way: a pause of a few seconds lets them go", !GiveWayMath.Working(true, true, GiveWayMath.Quiet), "");
        check("give way: typing in another app doesn't hold them", !GiveWayMath.Working(true, false, s(0.2)), "");
        check("give way: a window that can't be read doesn't hold them", !GiveWayMath.Working(true, null, s(0.2)), "");
        check("give way: off in Settings never holds them", !GiveWayMath.Working(false, true, s(0.2)), "");

        check("give way: a short step is never stopped", !GiveWayMath.StopStep(true, true, s(0.5), s(3)), "");
        check("give way: a long step stops when the user starts working", GiveWayMath.StopStep(true, true, s(0.5), s(12)), "");
        check("give way: input from before the step started doesn't stop it", !GiveWayMath.StopStep(true, true, s(15), s(12)), "");
        check("give way: a long step with nobody at Revit carries on", !GiveWayMath.StopStep(true, true, s(30), s(60)), "");
        check("give way: a long step with Revit not in front carries on", !GiveWayMath.StopStep(true, false, s(0.5), s(30)), "");

        check("give way: a job's batch keeps its first second of work", !GiveWayMath.LeaveRest(true, true, s(0.3), s(0.5)), "");
        check("give way: then leaves the rest when the user works", GiveWayMath.LeaveRest(true, true, s(0.3), s(1.5)), "");
        check("give way: a batch with nobody at Revit carries on", !GiveWayMath.LeaveRest(true, true, s(20), s(30)), "");
        check("give way: a batch with the switch off carries on", !GiveWayMath.LeaveRest(false, true, s(0.3), s(30)), "");

        var text = GiveWayMath.StopText(12);
        check("give way: the stop says nothing was kept and to carry on smaller", text.Contains("12 s") && text.Contains("Nothing") && text.Contains("smaller steps"), text);
    }
}
