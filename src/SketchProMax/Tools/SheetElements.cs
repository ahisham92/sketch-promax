using Autodesk.Revit.DB;

namespace SketchProMax.Tools;

/// <summary>
/// What is on a sheet (title blocks, viewports, schedules, notes, clouds), found by the sheet that owns it. The one way
/// built-in tools read a sheet's own elements: a collector scoped to the sheet's view
/// makes Revit draw the sheet and every view on it first, and in a loop over a submission's sheets that held a big port
/// model for minutes in one call that couldn't be stopped (bug 196; issue_check and submission_format before it). A
/// test fails when a tool goes back to the drawing collector for a sheet.
/// </summary>
internal static class SheetElements
{
    public static FilteredElementCollector Of(Document doc, ElementId sheetId) =>
        new FilteredElementCollector(doc).WherePasses(new ElementOwnerViewFilter(sheetId));
}
