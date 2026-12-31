using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace SketchProMax.Tools;

/// <summary>
/// copy_sheet_like (bug 207, 31 Dec 2026): copy_sheet_from_berth for any finished sheet or view and any similar one: another
/// zone, level, building, phase or part, not only a berth. The owner: "fix its code not for just the berth things but any
/// new job". Same steps and the same one list of what still differs; only how the two are found and named differs.
/// </summary>
public sealed class CopySheetLikeTool : IRevitTool
{
    public const string ToolName = "copy_sheet_like";

    public string Name => ToolName;
    public string Description =>
        "Make sheets or views like a finished example, in one run with no code, in any project: another zone, level, " +
        "building, phase or part (for berths, copy_sheet_from_berth finds the sheets by the berth number). Give the " +
        "finished sheets and either the sheets to make like them (target_sheets, same order) or which words differ " +
        "(swap, e.g. [{from:'ZONE A', to:'ZONE B'}] or [{from:'LEVEL 02', to:'LEVEL 03'}]), which also names the views " +
        "and texts; or give views not on a sheet (source_views and target_views). For each pair of views: the view " +
        "template or filters, colours, categories, linked-model display, title, crop display and hidden elements; grid " +
        "heads; the viewport's type, title and place; schedule places. Then every tag, dimension, spot level, text and " +
        "detail line, moved by the motion fitted between the two views and put on the matching elements (linked models " +
        "too); ones already there are moved, not made twice; nothing is deleted. Answers one list of only what still " +
        "differs. check_only=true lists it without changing anything: that is the one check at the end of a job too.";
    public string PropertiesJson => """
    {
      "source_sheets": {"type": "array", "items": {"type": "string"}, "description": "The finished sheets: numbers (or their ends) or ids."},
      "target_sheets": {"type": "array", "items": {"type": "string"}, "description": "The sheets to make like them, in the same order. Or leave out and give swap."},
      "swap": {"type": "array", "items": {"type": "object", "properties": {"from": {"type": "string"}, "to": {"type": "string"}}, "required": ["from", "to"]}, "description": "Words of the finished one that read differently on the other one (sheet number, sheet and view names, texts), e.g. [{from:'ZONE A', to:'ZONE B'}, {from:'-A-', to:'-B-'}]."},
      "source_views": {"type": "array", "items": {"type": "string"}, "description": "Finished views (ids or names), when they are not compared by sheet."},
      "target_views": {"type": "array", "items": {"type": "string"}, "description": "The views to make like them, in the same order."},
      "check_only": {"type": "boolean", "description": "true: change nothing, only list what differs."},
      "parts": {"type": "array", "items": {"type": "string", "enum": ["settings", "grids", "viewports", "tags", "dimensions", "spots", "text", "lines"]}, "description": "Only these parts (default all)."},
      "match_reach_mm": {"type": "number", "description": "How far (mm, in the model) a matching element may be from where the finished one's element lands. Default 1500."},
      "max_new": {"type": "integer", "description": "At most this many new annotations in the run (default 300; 150 a view). A view that would get more than its finished example holds gets none and is listed."}
    }
    """;
    public string[] Required => [];
    public bool ModifiesModel => true;

    public ToolResult Execute(UIApplication app, ToolArgs args)
    {
        var doc = app.ActiveUIDocument?.Document;
        if (doc is null) return ToolResult.Error("No model is open.");
        var run = CopySheetFromBerthTool.Run.PlanLike(doc, args, out var why);
        if (run is null) return ToolResult.Error(why!);
        if (Bridge.Jobs.CanContinue(Name) is { } job)
        {
            var chat = Bridge.Approvals.Call?.Chat;
            job.ReadsInSteps = true;
            job.Continuation = CopySheetFromBerthTool.InSteps(job, chat, run, Name);
            Bridge.Jobs.Report(run.Progress);
            return ToolResult.Ok(new
            {
                status = "copying", job = job.Id, sheets = run.Sheets.Count,
                next = $"Each view is its own short Revit step, so Revit stays usable. Call wait_for_job (job_id {job.Id}) for the list of what still differs.",
            });
        }
        while (!run.Step(doc, int.MaxValue)) { }
        return run.Answer();
    }
}
