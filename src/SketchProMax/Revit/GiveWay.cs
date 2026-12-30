using SketchProMax.Settings;
using SketchProMax.Tools;

namespace SketchProMax.Revit;

/// <summary>
/// The jobs give way to the user answering in the chat or changing the model (<see cref="GiveWayMath"/>): Settings › Chat,
/// on by default. Any thread; only Win32 reads that never send a message to Revit's thread (GetLastInputInfo,
/// GetForegroundWindow) and flags set on Revit's thread (chat input, the ribbon at idle moments).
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

    private static int _chatAt = Environment.TickCount - 600_000, _editingAt = Environment.TickCount - 600_000, _lookedAt;
    private static volatile bool _editing, _hooked;

    /// <summary>The user typed, clicked or scrolled in the chat (its pane or a job window). Revit's thread.</summary>
    public static void ChatTouched() => _chatAt = Environment.TickCount;

    /// <summary>At Revit's idle moments: whether a model-changing command's ribbon tab shows (read twice a second).</summary>
    public static void Start()
    {
        if (_hooked) return;
        _hooked = true;
        RevitDispatcher.Idle += OnIdle;
    }

    public static void Stop()
    {
        if (!_hooked) return;
        _hooked = false;
        RevitDispatcher.Idle -= OnIdle;
    }

    private static void OnIdle(Autodesk.Revit.UI.UIApplication app)
    {
        var now = Environment.TickCount;
        if (unchecked(now - _lookedAt) < 500) return;
        _lookedAt = now;
        _editing = SwitchGate.ContextualTabTitles().Any(GiveWayMath.EditingTab);
        if (_editing) _editingAt = now;
    }

    /// <summary>A model-changing command was open at Revit's last idle moments (a second's grace: Idling pauses inside some).</summary>
    private static bool Editing => _editing || unchecked(Environment.TickCount - _editingAt) < 1500;

    private static TimeSpan SinceChat => TimeSpan.FromMilliseconds(unchecked(Environment.TickCount - _chatAt));

    /// <summary>True while the user answers in the chat or changes the model by hand: no job step starts.</summary>
    public static bool Now()
    {
        try { return GiveWayMath.Holding(On, SinceChat, Editing, SwitchGate.RevitInFront(), SwitchGate.SinceInput()); }
        catch (Exception) { return false; }
    }

    /// <summary>True while the user is using Revit at all: auto sync (which can't be cut short) waits.</summary>
    public static bool Present()
    {
        try { return On && GiveWayMath.Present(SwitchGate.RevitInFront(), SwitchGate.SinceInput()); }
        catch (Exception) { return false; }
    }

    /// <summary>The user used this Revit within <paramref name="span"/> (any thread; false when the setting is off).</summary>
    public static bool UsedWithin(TimeSpan span)
    {
        try { return On && GiveWayMath.UsedWithin(SwitchGate.RevitInFront(), SwitchGate.SinceInput(), span); }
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
        try { return Bridge.Jobs.Running is { Owner: not null } && GiveWayMath.LeaveRest(On, Now(), SwitchGate.RevitInFront(), SwitchGate.SinceInput(), ran); }
        catch (Exception) { return false; }
    }

    /// <summary>True when a job's code call that has run <paramref name="ran"/> should stop for the user.</summary>
    public static bool StopStep(TimeSpan ran)
    {
        try { return GiveWayMath.StopStep(On, SwitchGate.RevitInFront(), SwitchGate.SinceInput(), ran); }
        catch (Exception) { return false; }
    }
}
