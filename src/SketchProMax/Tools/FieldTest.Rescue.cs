using System.IO;
using Autodesk.Revit.UI;
using SketchProMax.Revit;

namespace SketchProMax.Tools;

/// <summary>The probes for the Rescue window's parts that can be checked without freezing Revit (Revit/FreezeWatch, Revit/HeavyCommands).</summary>
internal static partial class FieldTest
{
    /// <summary>Revit's journal is found and read while Revit writes it, and its last command is named. Off Revit's thread.</summary>
    private static (string, string) RescueCause()
    {
        var file = FreezeWatch.Journal;
        if (string.IsNullOrEmpty(file)) return Fail("Revit didn't say which journal it is writing");
        var tail = FreezeWatch.JournalTail(file);
        if (tail.Count == 0) return Fail($"the journal {file} couldn't be read while Revit writes it");
        var busy = FreezeCause.Read(tail);
        return Pass($"read {tail.Count} lines of {Path.GetFileName(file)}; the last command there: {busy.What}" +
                    (busy.CommandId is { } id ? $" ({id})" : "") + $"; Revit now: {FreezeWatch.Read(App.MainWindow)}");
    }

    /// <summary>Run systems analysis has its warning: the command is bound by Sketch ProMax. Revit's thread.</summary>
    private static (string, string) RescueWarn(UIApplication app)
    {
        const string id = "ID_RUN_SYSTEMS_ANALYSIS";
        if (!FreezeCause.Load().Any(w => w.Id == id)) return Pass("the warning for Run systems analysis was turned off on this PC (Don't warn me again)");
        if (HeavyCommands.BoundIds.Contains(id)) return Pass($"warned before: {string.Join(", ", HeavyCommands.BoundIds)}");
        var command = RevitCommandId.LookupCommandId(id);
        return command is null ? Fail($"Revit {app.Application.VersionNumber} has no command {id}")
            // Another add-in (on some PCs Revit's own systems analysis add-in) binds it first: left alone by design, since
            // binding over it would take its command away; the hint then can't show, which is said, not failed.
            : command.HasBinding ? Pass("another add-in on this PC has bound Run systems analysis, so Sketch ProMax leaves it alone and shows no hint before it (by design); the other commands on the list are bound: " + string.Join(", ", HeavyCommands.BoundIds))
            : Fail("Run systems analysis isn't bound: the warning won't show");
    }

    /// <summary>The tray icon is up and the working-or-stuck readout has figures (Revit's memory, processor). Off Revit's thread.</summary>
    private static (string, string) RescueActivity()
    {
        if (!UI.RescueTray.Running) return Fail("the Sketch ProMax tray icon isn't running, so the Rescue window can't be opened by hand");
        var a = FreezeWatch.Activity();
        return a.Memory > 0
            ? Pass($"tray icon up; Revit now: {FreezeCause.Verdict(a)} ({FreezeCause.Figures(a)})")
            : Fail("the readout has no figures: Revit's memory and processor time couldn't be read");
    }

    /// <summary>
    /// Bug 144: the Rescue and task windows' colours, made on a thread of their own, never become Revit's thread's
    /// colours. A palette made on another thread is all frozen copies, the SDK's own palette belongs to Revit's thread
    /// only, and the palette a pane gets is frozen. Revit's thread.
    /// </summary>
    private static (string, string) RescueThreads(UIApplication app)
    {
        static int NotFrozen(System.Windows.ResourceDictionary d) =>
            d.Values.Cast<object>().Count(v => v is System.Windows.Threading.DispatcherObject o && o.Dispatcher is not null);
        var dark = UI.Brand.IsDark;
        int other = -1, otherCount = 0;
        string? error = null;
        var thread = new Thread(() =>
        {
            try { var d = UI.Brand.Palette(dark); other = NotFrozen(d); otherCount = d.Count; }
            catch (Exception ex) { error = ex.GetType().Name + ": " + ex.Message; }
        }) { IsBackground = true, Name = "Sketch ProMax field test palette" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(20))) return Fail("a palette on a thread of its own took over 20 s");
        if (error is not null) return Fail("a palette on a thread of its own failed: " + error);
        if (other != 0) return Fail($"{other} of {otherCount} colours made on a thread of its own aren't frozen copies: Revit's panes would fail with them");
        var foreign = 0;
        foreach (var theme in new[] { CDT.Wpf.AppTheme.Light, CDT.Wpf.AppTheme.Dark })
            if (UI.CdtTheme.Styles is not null)
                foreach (System.Collections.DictionaryEntry e in CDT.Wpf.ThemeManager.GetPalette(theme, CDT.Wpf.ThemeBrand.Cdt))
                    if (e.Value is System.Windows.Threading.DispatcherObject o && !o.CheckAccess()) foreign++;
        if (foreign > 0) return Fail($"{foreign} of the SDK's palette colours belong to another thread: the chat tab would fail (bug 144)");
        var pane = new System.Windows.ResourceDictionary();
        UI.CdtTheme.WritePalette(pane, dark);
        var loose = NotFrozen(pane);
        return loose == 0
            ? Pass($"a window on its own thread got {otherCount} frozen colours; the SDK palette is Revit's thread's; a pane got {pane.Count} frozen SDK colours")
            : Fail($"{loose} of the SDK colours a pane gets aren't frozen copies");
    }
}
