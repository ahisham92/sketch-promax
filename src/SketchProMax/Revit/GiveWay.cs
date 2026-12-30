using SketchProMax.Settings;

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

    /// <summary>True when a job's code call that has run <paramref name="ran"/> should stop for the user.</summary>
    public static bool StopStep(TimeSpan ran)
    {
        try { return GiveWayMath.StopStep(On, SwitchGate.RevitInFront(), SwitchGate.SinceInput(), ran); }
        catch (Exception) { return false; }
    }
}
