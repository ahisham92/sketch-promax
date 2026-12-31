using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using SketchProMax.Tools;

namespace SketchProMax.Revit;

/// <summary>Around a parallel job's tool call, on Revit's thread (<see cref="JobViewsMath"/>, bug 192).</summary>
internal static class JobViews
{
    internal sealed record Before(List<long> Open, long Active, string Watch, DateTime At);

    private static DateTime? _hintAt;
    private static readonly System.Diagnostics.Stopwatch Clock = new();

    public static Before? Start(UIApplication app, bool job)
    {
        if (!job) return null;
        ReaderCopy.LastJobStep = DateTime.UtcNow;
        try
        {
            var uidoc = app.ActiveUIDocument;
            if (uidoc is null) return null;
            ReaderCopy.Remember(uidoc.Document);
            var watch = "job-step";
            ChangeTracker.Watch(uidoc.Document, watch);
            return new Before(uidoc.GetOpenUIViews().Select(u => u.ViewId.Value).ToList(), uidoc.ActiveView?.Id.Value ?? 0, watch, DateTime.UtcNow);
        }
        catch (Exception) { return null; }
    }

    /// <summary>Puts the views back as they were, and adds to a change what it changed.</summary>
    public static ToolResult End(UIApplication app, Before? before, IRevitTool tool, ToolResult result)
    {
        if (before is null) return result;
        var text = "";
        try
        {
            var uidoc = app.ActiveUIDocument;
            if (uidoc is null) return result;
            var doc = uidoc.Document;
            var openNow = uidoc.GetOpenUIViews().Select(u => u.ViewId.Value).ToList();
            if (JobViewsMath.GoBack(before.Active, uidoc.ActiveView?.Id.Value ?? 0, openNow) is { } back && doc.GetElement(new ElementId(back)) is View prev)
                try { uidoc.ActiveView = prev; } catch (Exception) { /* left where it is */ }
            var closed = 0;
            var active = uidoc.ActiveView?.Id.Value ?? 0;
            foreach (var id in JobViewsMath.ToClose(before.Open, openNow, active))
                if (uidoc.GetOpenUIViews().FirstOrDefault(u => u.ViewId.Value == id) is { } ui)
                    try { ui.Close(); closed++; } catch (Exception) { /* Revit keeps its last view */ }
            var tabs = uidoc.GetOpenUIViews().Count;
            var changes = ChangeTracker.TakeFor(doc, before.Watch);
            if (tool.ModifiesModel && !result.IsError && changes is not null)
            {
                var changed = changes.Changed.Take(2000).Select(i => (i, doc.GetElement(new ElementId(i))?.Category?.Name ?? "")).ToList();
                text = JobViewsMath.Summary(changed, changes.Deleted.Count);
                // What it placed or moved that isn't clear, in the same answer, so the job fixes it before it calls the
                // work done and no check has to send it back for it (bug 205).
                if (AnnotationClear.Report(doc, changes.Changed) is { Length: > 0 } clear) text = text.Length > 0 ? text + "\n\n" + clear : clear;
            }
            var seconds = (DateTime.UtcNow - before.At).TotalSeconds;
            // A job step that held Revit 20 s or more, by tool: the next long hold is found in the log at once (bug 196).
            if (seconds >= 20) ActivityLog.Note("job_step_slow", $"{tool.Name}: held Revit {seconds:0} s in one call");
            if (tool.ModifiesModel || closed > 0)
                ActivityLog.Note("job_step_views", $"{tool.Name}: {seconds:0.0} s, {tabs} tabs open{(closed > 0 ? $", closed {closed} the step opened" : "")}" +
                                                   (changes is null ? "" : $", {changes.Changed.Count} changed"));
            if (JobViewsMath.Hint(tabs, true, _hintAt, DateTime.UtcNow))
            {
                _hintAt = DateTime.UtcNow;
                var main = $"{tabs} views are open in this model";
                var detail = "Revit redraws open views after every change the jobs make, which holds Revit longer each time. " +
                             "Closing the tabs you don't need makes every change quicker.";
                App.Dispatcher.Later(() => UI.CommandHint.Show(main, detail, () =>
                    App.Dispatcher.Later(() =>
                    {
                        try { app.PostCommand(RevitCommandId.LookupPostableCommandId(PostableCommand.CloseInactiveViews)); ActivityLog.Note("tabs_closed", "Close inactive views from the hint"); }
                        catch (Exception) { /* the user can close them by hand */ }
                    }), seconds: 20, never: "Close inactive views"));
            }
        }
        catch (Exception) { return result; }
        return text.Length > 0 ? result with { Text = result.Text + "\n\n" + text } : result;
    }
}
