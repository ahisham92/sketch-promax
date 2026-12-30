namespace SketchProMax.Revit;

/// <summary>
/// "You first" (bug 180, 30 Dec 2026). Revit runs all model work on one thread, so a chat job's Revit step freezes Revit
/// (and the chat pane, which lives on that thread) while it runs. Thinking and writing code happen outside Revit and never
/// wait. The owner's rule (17:15 Cairo): moving around the model (scroll, pan, click, open views) must NOT hold the jobs;
/// only answering in the chat or changing the model by hand does; and no job step may freeze Revit for more than
/// <see cref="MaxHold"/> while they are at it.
/// - <see cref="Holding"/>: no job step starts while the user types or clicks in the chat, or while a Revit command that
///   changes the model (a Modify | Place / Create / Edit ... tab) is open and they are using it.
/// - <see cref="StopStep"/>: a job's code step that has held Revit <see cref="MaxHold"/> while the user touched Revit is
///   stopped and rolled back; the job does it again in smaller steps.
/// - <see cref="LeaveRest"/>: a job's batch keeps the items done and leaves the rest for its next step at the same
///   10 s, or after <see cref="BatchGrace"/> while <see cref="Holding"/>.
/// - <see cref="Present"/>: auto sync (10-30 s, can't be cut short) waits while the user is using Revit at all.
/// The main chat shown in the pane is left alone: the user is waiting for it. Pure (the tests compile it).
/// </summary>
internal static class GiveWayMath
{
    /// <summary>No mouse or key for this long: the user paused.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(4);

    /// <summary>The longest one job step may freeze Revit while the user is at it.</summary>
    public static readonly TimeSpan MaxHold = TimeSpan.FromSeconds(10);

    /// <summary>A job's batch keeps at least this much work before it leaves the rest while <see cref="Holding"/>.</summary>
    public static readonly TimeSpan BatchGrace = TimeSpan.FromSeconds(1);

    /// <summary>Heavy work that can't be cut short (sync, link reload, a job's save) waits for this long without input (bug 186).</summary>
    public static readonly TimeSpan QuietMinute = TimeSpan.FromMinutes(1);

    /// <summary>The longest a job's link reload or save waits for <see cref="QuietMinute"/>; then it runs at the next pause.</summary>
    public static readonly TimeSpan HeavyCeiling = TimeSpan.FromMinutes(10);

    /// <summary>Tools a parallel job runs that hold Revit for long and can't be split: they wait for <see cref="QuietMinute"/>.</summary>
    public static bool Heavy(string tool) => tool is "reload_links" or "save_model";

    /// <summary>The user used this Revit (front window, mouse or keyboard) within <paramref name="span"/>.</summary>
    public static bool UsedWithin(bool? revitInFront, TimeSpan sinceInput, TimeSpan span) =>
        revitInFront == true && sinceInput >= TimeSpan.Zero && sinceInput < span;

    /// <summary>The time cap of one read: <paramref name="jobCap"/> for a parallel job's while the user used Revit lately, else <paramref name="cap"/>.</summary>
    public static int ReadCap(bool job, bool usedLately, int jobCap, int cap) => job && usedLately ? jobCap : cap;

    /// <summary>A heavy step that has waited <paramref name="waited"/> still waits for a quiet minute.</summary>
    public static bool HeavyWaits(bool on, bool usedLately, TimeSpan waited) => on && usedLately && waited < HeavyCeiling;

    /// <summary>How often a running code step looks for the user.</summary>
    public const int LookMs = 500;

    /// <summary>
    /// True while no job step should start: the user typed or clicked in the chat in the last <see cref="Quiet"/>, or a
    /// model-changing command of Revit's is open and they used the mouse or keyboard at Revit in the last <see cref="Quiet"/>.
    /// Scrolling, panning, clicking and opening views alone never hold.
    /// </summary>
    public static bool Holding(bool on, TimeSpan sinceChat, bool editing, bool? revitInFront, TimeSpan sinceInput) =>
        on && (sinceChat >= TimeSpan.Zero && sinceChat < Quiet || editing && Present(revitInFront, sinceInput));

    /// <summary>The user is using Revit at all (front window, mouse or keyboard in the last <see cref="Quiet"/>).</summary>
    public static bool Present(bool? revitInFront, TimeSpan sinceInput) =>
        revitInFront == true && sinceInput >= TimeSpan.Zero && sinceInput < Quiet;

    /// <summary>The user touched Revit while a step that has run <paramref name="ran"/> was running.</summary>
    public static bool TouchedDuring(bool? revitInFront, TimeSpan sinceInput, TimeSpan ran) =>
        revitInFront == true && sinceInput >= TimeSpan.Zero && sinceInput < ran;

    /// <summary>
    /// True when a job's code step should stop: it has held Revit <see cref="MaxHold"/> and the user used Revit during
    /// it or in the <see cref="QuietMinute"/> before it began (bug 186: steps of 11-21 s froze the model under their hand).
    /// </summary>
    public static bool StopStep(bool on, bool? revitInFront, TimeSpan sinceInput, TimeSpan ran) =>
        on && ran >= MaxHold && UsedWithin(revitInFront, sinceInput, ran + QuietMinute);

    /// <summary>True when a job's batch should leave its remaining items for its next step (the items done stay done).</summary>
    public static bool LeaveRest(bool on, bool holding, bool? revitInFront, TimeSpan sinceInput, TimeSpan ran) =>
        on && (holding && ran >= BatchGrace || StopStep(on, revitInFront, sinceInput, ran));

    /// <summary>A Revit ribbon tab title that means a command changing the model is open (not just a selection).</summary>
    public static bool EditingTab(string? title) =>
        title is not null && System.Text.RegularExpressions.Regex.IsMatch(title,
            @"\b(Place|Create|Edit|Sketch|Boundary|Profile|Path)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>What a code step stopped for the user says to the job's Claude.</summary>
    public static string StopText(int seconds) =>
        $"Stopped after {seconds} s: the user is working in Revit and a step may hold Revit at most {(int)MaxHold.TotalSeconds} s " +
        "while they are at it. Nothing it did was kept. Don't apologise or ask them anything. Carry on in smaller steps (each well " +
        "under 10 s: fewer elements per call).";

    /// <summary>The job card's line while a step waits for the user.</summary>
    public const string CardLine = "Waiting while you answer or edit";

    /// <summary>A step that waited this long for the user (one log line per wait).</summary>
    public static string Waited(string tool, int seconds) => $"{tool} waited {seconds} s while the user answered in the chat or edited the model";
}
