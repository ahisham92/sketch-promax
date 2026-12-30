using SketchProMax.Settings;
using SketchProMax.Tools;

namespace SketchProMax.Revit;

/// <summary>
/// The jobs give way to the user working in Revit (<see cref="GiveWayMath"/>): Settings › Chat, on by default. Any thread;
/// only Win32 reads that never send a message to Revit's thread (GetLastInputInfo, GetForegroundWindow).
/// </summary>
internal static class GiveWay
{
    private static volatile bool _on = true;
    private static int _readAt = Environment.TickCount - 60_000;

    /// <summary>The setting, read again at most once a minute (and at once after Settings is saved).</summary>
    public static bool On
    {
        get
        {
            if (unchecked(Environment.TickCount - _readAt) >= 60_000) ReadSettings();
            return _on;
        }
    }

    /// <summary>Settings were saved: read the switch again.</summary>
    public static void ReadSettings()
    {
        _readAt = Environment.TickCount;
        try { _on = AgentSettings.Load().JobsGiveWay; }
        catch (Exception) { /* keeps the last value */ }
    }

    /// <summary>True while the user works in Revit: the jobs' next calls wait.</summary>
    public static bool Now()
    {
        try { return GiveWayMath.Working(On, SwitchGate.RevitInFront(), SwitchGate.SinceInput()); }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Off Revit's thread, between the steps of a read that goes on in steps (issue check, format check): waits while the
    /// user works in Revit, so those steps don't run back to back under their hand. Ends early when <paramref name="stopping"/>
    /// says so. Returns how long it waited.
    /// </summary>
    public static async Task<TimeSpan> WaitAsync(Func<bool>? stopping = null, string? what = null)
    {
        if (!Now()) return TimeSpan.Zero;
        var started = DateTime.UtcNow;
        while (Now() && stopping?.Invoke() != true) await Task.Delay(250).ConfigureAwait(false);
        var waited = DateTime.UtcNow - started;
        if (what is not null && waited.TotalSeconds >= 5) ActivityLog.Note("gave_way", GiveWayMath.Waited(what, (int)waited.TotalSeconds));
        return waited;
    }

    /// <summary>
    /// At an item boundary of a parallel job's batch (ItemBatch): true when the rest should be left for the next call
    /// because the user started working in Revit (the items done are kept; the next call waits for the user).
    /// </summary>
    public static bool LeaveRest(TimeSpan ran)
    {
        try { return Bridge.Jobs.Running is { Owner: not null } && GiveWayMath.LeaveRest(On, SwitchGate.RevitInFront(), SwitchGate.SinceInput(), ran); }
        catch (Exception) { return false; }
    }

    /// <summary>True when a job's code call that has run <paramref name="ran"/> should stop for the user.</summary>
    public static bool StopStep(TimeSpan ran)
    {
        try { return GiveWayMath.StopStep(On, SwitchGate.RevitInFront(), SwitchGate.SinceInput(), ran); }
        catch (Exception) { return false; }
    }
}
