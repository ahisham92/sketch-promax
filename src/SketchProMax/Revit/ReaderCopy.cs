using System.Diagnostics;
using System.Runtime.InteropServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using SketchProMax.Bridge;
using SketchProMax.Settings;
using SketchProMax.Tools;

namespace SketchProMax.Revit;

/// <summary>
/// The reader copy (<see cref="ReaderCopyMath"/>, bug 195). In the user's Revit: starts a second, minimized Revit when
/// jobs work on a workshared model and the PC has the memory for it, and notes each sync. In that second Revit: opens a
/// detached copy of the central (worksets kept, so views look the same), answers read-only calls only, opens the copy again after the user's
/// window synchronizes, answers its own dialogs, and closes itself when the user's Revit closes. Off by default.
/// </summary>
internal static class ReaderCopy
{
    // ---- Both sides ------------------------------------------------------------------------------------------------

    /// <summary>The setting (Settings › Chat), read again at most once a minute.</summary>
    public static bool SettingOn
    {
        get
        {
            if (unchecked(Environment.TickCount - _readAt) >= 60_000)
            {
                _readAt = Environment.TickCount;
                try { _on = AgentSettings.Load().JobsReaderCopy; } catch (Exception) { }
            }
            return _on;
        }
    }
    private static volatile bool _on;
    private static int _readAt = Environment.TickCount - 60_000;

    /// <summary>This Revit is a reader copy.</summary>
    public static readonly string? Source = Environment.GetEnvironmentVariable(ReaderCopyMath.SourceVar) is { Length: > 0 } s ? s : null;
    public static bool IsReader => Source is not null;

    // ---- The reader Revit ------------------------------------------------------------------------------------------

    /// <summary>When the copy now open was opened from central (UTC), and whether it is open.</summary>
    public static DateTime OpenedUtc { get; private set; }
    public static bool Ready { get; private set; }
    private static Document? _copy;
    private static Timer? _watch;
    private static volatile bool _reopening;

    /// <summary>What the reader adds to its ping, so the user's window can route reads to it.</summary>
    public static object? PingInfo() => IsReader ? new { source = Source, openedUtc = OpenedUtc.Ticks, ready = Ready && !_reopening } : null;

    /// <summary>In the reader Revit, once the core runs: open the copy at the first quiet moment, and watch for syncs and the parent.</summary>
    public static void StartReader(UIApplication ui)
    {
        if (!IsReader) return;
        try { ui.DialogBoxShowing += OnDialog; } catch (Exception) { }
        App.Dispatcher.Later(() => _ = App.Dispatcher.InvokeFromEventAsync(app => { Open(app); return true; }));
        _watch = new Timer(_ => Tick(), null, 60_000, 60_000);
    }

    private static void Open(UIApplication app)
    {
        var started = DateTime.UtcNow;
        try
        {
            var path = ModelPathUtils.ConvertUserVisiblePathToModelPath(Source!);
            var options = new OpenOptions { DetachFromCentralOption = DetachFromCentralOption.DetachAndPreserveWorksets, Audit = false };
            var old = _copy;
            var opened = app.OpenAndActivateDocument(path, options, false);
            _copy = opened.Document;
            OpenedUtc = started;
            Ready = true;
            if (old is not null && old.IsValidObject) try { old.Close(false); } catch (Exception) { /* closes with Revit */ }
            ActivityLog.Note("reader_copy_opened", $"{_copy.Title} from {Source}: {(DateTime.UtcNow - started).TotalSeconds:0} s");
        }
        catch (Exception ex)
        {
            ActivityLog.Note("reader_copy_failed", $"{Source}: {ex.GetType().Name}: {ex.Message}");
            if (_copy is null) Exit();
        }
        finally { _reopening = false; }
    }

    private static void Tick()
    {
        try
        {
            if (Environment.GetEnvironmentVariable(ReaderCopyMath.ParentVar) is { } p && int.TryParse(p, out var pid) && !Alive(pid)) { Exit(); return; }
            if (!SettingOn) { Exit(); return; }
            if (_reopening || !Ready || ReaderCopyMath.Fresh(OpenedUtc, ReaderCopyMath.LastSync(Source!))) return;
            if (Bridge.Jobs.Running is not null) return;
            // Opening the newer copy before closing the old one needs room for both.
            if (FreeMb() < ReaderCopyMath.NeededMb(Process.GetCurrentProcess().WorkingSet64 / 1048576)) return;
            _reopening = true;
            _ = App.Dispatcher.InvokeFromEventAsync(app => { Open(app); return true; });
        }
        catch (Exception) { _reopening = false; }
    }

    /// <summary>Every dialog in the reader is answered by itself (nobody looks at it): Cancel, which never saves.</summary>
    private static void OnDialog(object? sender, DialogBoxShowingEventArgs e)
    {
        try
        {
            ActivityLog.Note("reader_copy_dialog", e.DialogId);
            if (e is TaskDialogShowingEventArgs) e.OverrideResult((int)TaskDialogResult.Cancel);
            else if (e is MessageBoxShowingEventArgs) e.OverrideResult(2); // IDCANCEL
            else e.OverrideResult(0);
        }
        catch (Exception) { /* Revit shows it */ }
    }

    private static void Exit()
    {
        ActivityLog.Note("reader_copy_closed", Source ?? "");
        try { Process.GetCurrentProcess().Kill(); } catch (Exception) { }
    }

    // ---- The user's Revit ------------------------------------------------------------------------------------------

    /// <summary>A parallel job's step ran at this time (JobViews), so jobs are working.</summary>
    public static DateTime LastJobStep;
    private static readonly Dictionary<string, Process> Readers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, DateTime> Tried = new(StringComparer.OrdinalIgnoreCase);
    private static Timer? _launch;

    /// <summary>Each open model's central path by title, read on Revit's thread, for routing on the connection's thread.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> CentralByTitle = new(StringComparer.OrdinalIgnoreCase);

    public static void Remember(Document? doc)
    {
        try { if (doc is not null && Central(doc) is { } c) CentralByTitle[doc.Title] = c; } catch (Exception) { }
    }

    public static void StartLive(UIApplication ui)
    {
        if (IsReader) return;
        var own = Process.GetCurrentProcess().Id;
        Bridge.RevitTargets.Central = (pid, title) => pid == own && CentralByTitle.TryGetValue(title, out var c) ? c : null;
        try { ui.Application.DocumentSynchronizedWithCentral += OnSynced; } catch (Exception) { }
        _launch = new Timer(_ => { if (!SettingOn) return; try { _ = App.Dispatcher.InvokeAsync(app => { Consider(app); return true; }); } catch (Exception) { } }, null, 120_000, 120_000);
    }

    private static void OnSynced(object? sender, DocumentSynchronizedWithCentralEventArgs e)
    {
        try { if (Central(e.Document) is { } c) ReaderCopyMath.NoteSync(c, DateTime.UtcNow); } catch (Exception) { }
    }

    private static string? Central(Document doc) =>
        doc.IsWorkshared && doc.GetWorksharingCentralModelPath() is { } mp ? ModelPathUtils.ConvertModelPathToUserVisiblePath(mp) : null;

    /// <summary>On Revit's thread, every two minutes: start a reader for the active workshared model when it pays and fits.</summary>
    private static void Consider(UIApplication app)
    {
        Remember(app.ActiveUIDocument?.Document);
        if (!SettingOn || app.ActiveUIDocument?.Document is not { IsFamilyDocument: false } doc || Central(doc) is not { } central) return;
        lock (Readers)
        {
            if (Readers.TryGetValue(central, out var running))
            {
                if (!running.HasExited) return;
                Readers.Remove(central);
                Tried[central] = DateTime.UtcNow; // it closed by itself: wait before the next try
            }
            var liveMb = Process.GetCurrentProcess().WorkingSet64 / 1048576;
            var jobs = DateTime.UtcNow - LastJobStep <= ReaderCopyMath.JobsRecent;
            if (!ReaderCopyMath.ShouldStart(true, true, jobs, FreeMb(), liveMb, false, Tried.TryGetValue(central, out var t) ? t : null, DateTime.UtcNow)) return;
            Tried[central] = DateTime.UtcNow;
            // Its sync mark starts at the user's last open or sync, so a copy opened now is fresh.
            if (ReaderCopyMath.LastSync(central) is null) ReaderCopyMath.NoteSync(central, DateTime.UtcNow.AddMinutes(-1));
            try
            {
                var exe = Process.GetCurrentProcess().MainModule!.FileName;
                var start = new ProcessStartInfo(exe, "/nosplash") { UseShellExecute = false, WindowStyle = ProcessWindowStyle.Minimized };
                start.EnvironmentVariables[ReaderCopyMath.SourceVar] = central;
                start.EnvironmentVariables[ReaderCopyMath.ParentVar] = Process.GetCurrentProcess().Id.ToString();
                Readers[central] = Process.Start(start)!;
                ActivityLog.Note("reader_copy_started", $"{central}: {FreeMb():N0} MB free, this Revit {liveMb:N0} MB");
            }
            catch (Exception ex) { ActivityLog.Note("reader_copy_failed", $"{central}: {ex.Message}"); }
        }
    }

    /// <summary>Stops the readers this Revit started (Revit closing, or the setting turned off).</summary>
    public static void StopLive()
    {
        _launch?.Dispose();
        lock (Readers) foreach (var r in Readers.Values) try { if (!r.HasExited) r.Kill(); } catch (Exception) { }
    }

    private static bool Alive(int pid)
    {
        try { return !Process.GetProcessById(pid).HasExited; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    public static long FreeMb()
    {
        var m = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref m) ? (long)(m.AvailPhys / 1048576) : 0;
    }
}
