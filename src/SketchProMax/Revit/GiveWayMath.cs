namespace SketchProMax.Revit;

/// <summary>
/// "You first" (bug 180, 30 Dec 2026): Revit runs all model work on one thread, so while a chat job's call runs the user
/// can't pan, click or type in Revit. The jobs give way to the user instead: while they are working in Revit (Revit is
/// the window in front and the mouse or keyboard was used in the last <see cref="Quiet"/>) no job starts a call, auto
/// sync waits, and a job's code call that is still running <see cref="StepGrace"/> after it started, when the user starts
/// working, stops at its next loop step and is rolled back (nothing kept; the job carries on in smaller steps once the
/// user pauses). The main chat shown in the pane is left alone: the user is waiting for it. Pure (the tests compile it).
/// </summary>
internal static class GiveWayMath
{
    /// <summary>No mouse or key at Revit for this long: the user paused, and the jobs may take a call.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(4);

    /// <summary>A job's running code call is stopped for the user only once it has held Revit at least this long.</summary>
    public static readonly TimeSpan StepGrace = TimeSpan.FromSeconds(8);

    /// <summary>How often a running code call looks for the user.</summary>
    public const int LookMs = 500;

    /// <summary>
    /// True when the user is working in Revit now. <paramref name="revitInFront"/> null (can't be read) counts as not in
    /// front, so a broken read never holds the jobs.
    /// </summary>
    public static bool Working(bool on, bool? revitInFront, TimeSpan sinceInput) =>
        on && revitInFront == true && sinceInput >= TimeSpan.Zero && sinceInput < Quiet;

    /// <summary>
    /// True when a job's code call that has held Revit for <paramref name="ran"/> should stop for the user: they used the
    /// mouse or keyboard at Revit after it started, just now, and it has run past <see cref="StepGrace"/>.
    /// </summary>
    public static bool StopStep(bool on, bool? revitInFront, TimeSpan sinceInput, TimeSpan ran) =>
        Working(on, revitInFront, sinceInput) && ran >= StepGrace && sinceInput < ran;

    /// <summary>A job's batch keeps at least this much work before it leaves the rest for the user (its items are kept).</summary>
    public static readonly TimeSpan BatchGrace = TimeSpan.FromSeconds(1);

    /// <summary>
    /// True when a parallel job's batch that has run <paramref name="ran"/> should leave its remaining items for the next
    /// call: the user is working in Revit and the batch did at least <see cref="BatchGrace"/> of work. Unlike a code call
    /// nothing is rolled back: the items done stay done.
    /// </summary>
    public static bool LeaveRest(bool on, bool? revitInFront, TimeSpan sinceInput, TimeSpan ran) =>
        Working(on, revitInFront, sinceInput) && ran >= BatchGrace;

    /// <summary>What a code call stopped for the user says to the job's Claude.</summary>
    public static string StopText(int seconds) =>
        $"Stopped after {seconds} s because the user started working in Revit: while one call runs they can't use Revit. Nothing " +
        "it did was kept. Don't apologise or ask them anything. Carry on in smaller steps (each under about 5 s: fewer elements per " +
        "call); the next call waits by itself until they pause.";

    /// <summary>The job card's line while a call waits for the user.</summary>
    public const string CardLine = "Waiting while you work in Revit";

    /// <summary>A call that waited this long for the user tells its Claude so (one log line per wait either way).</summary>
    public static string Waited(string tool, int seconds) => $"{tool} waited {seconds} s while the user worked in Revit";
}
