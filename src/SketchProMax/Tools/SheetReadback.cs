using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using SketchProMax.Revit;

namespace SketchProMax.Tools;

/// <summary>
/// A berth's sheets read back in one call, with no code (bug 179). On 30 Dec 2026 jobs wrote 85 read-only code calls
/// about sheets (100,000 characters): the sheets of a berth with their REV, LOD and issue date fields, the revisions on
/// them, the views placed and where their boxes sit, the schedules placed, and the berth's views left off every sheet.
/// Each was written again for the next berth or after a crash. This answers all of that for up to 60 sheets.
/// </summary>
public sealed class SheetReadbackTool : IRevitTool
{
    public const int MaxSheets = 60;

    public string Name => "sheet_readback";
    public string Description =>
        "Read back sheets with no code: for each sheet its number, name, fields (sheet and title block parameters, such as REV, " +
        "LOD, issue date, drawn/checked, key plan switches), the revisions on it, its viewports (view id, name, type, scale, " +
        "title on sheet, viewport type, box centre and size on the sheet in mm) and its schedules (id, name, position). Pick " +
        "sheets by numbers, by number_starts (e.g. '02-SC-') or name_contains. fields limits the parameters to those names; " +
        "views_not_on_sheets lists views whose name contains that text and that are on no sheet. Read-only.";
    public string PropertiesJson => """
    { "numbers": {"type": "array", "items": {"type": "string"}, "description": "Sheet numbers, exactly."},
      "number_starts": {"type": "string", "description": "Sheets whose number starts with this, e.g. '02-SC-'."},
      "name_contains": {"type": "string", "description": "Sheets whose name contains this (any case)."},
      "fields": {"type": "array", "items": {"type": "string"}, "description": "Only these parameters of the sheet and its title block (names, any case). Default: every one with a value."},
      "viewports": {"type": "boolean", "description": "Default true: list each sheet's viewports and schedules."},
      "views_not_on_sheets": {"type": "string", "description": "Also list views whose name contains this (e.g. 'BERTH 2') that are on no sheet."} }
    """;
    public string[] Required => [];
    public bool ModifiesModel => false;

    public ToolResult Execute(UIApplication app, ToolArgs args)
    {
        var doc = app.ActiveUIDocument.Document;
        var numbers = new HashSet<string>(args.StringList("numbers").Select(n => n.Trim()).Where(n => n.Length > 0), StringComparer.OrdinalIgnoreCase);
        var starts = args.OptString("number_starts")?.Trim();
        var named = args.OptString("name_contains")?.Trim();
        if (numbers.Count == 0 && string.IsNullOrEmpty(starts) && string.IsNullOrEmpty(named))
            return ToolResult.Error("Say which sheets: numbers, number_starts (e.g. '02-SC-') or name_contains.");
        var fields = args.StringList("fields").Select(f => f.Trim()).Where(f => f.Length > 0).ToList();
        var withViewports = args.OptBool("viewports", true);

        var all = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().ToList();
        var picked = all.Where(s => SheetPick.Matches(s.SheetNumber, s.Name, numbers, starts, named)).OrderBy(s => s.SheetNumber, StringComparer.OrdinalIgnoreCase).ToList();
        var missing = numbers.Where(n => !all.Any(s => string.Equals(s.SheetNumber, n, StringComparison.OrdinalIgnoreCase))).ToList();
        var more = Math.Max(0, picked.Count - MaxSheets);
        var sheets = picked.Take(MaxSheets).Select(s => Read(doc, s, fields, withViewports)).ToList();

        object? notPlaced = null;
        if (args.OptString("views_not_on_sheets") is { Length: > 0 } text)
        {
            var placed = new HashSet<long>(all.SelectMany(s => s.GetAllPlacedViews()).Select(id => id.Value));
            notPlaced = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                .Where(v => !v.IsTemplate && v is not ViewSheet && v.ViewType is not (ViewType.ProjectBrowser or ViewType.SystemBrowser or ViewType.Internal or ViewType.Undefined)
                            && v.Name.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0 && !placed.Contains(v.Id.Value))
                .OrderBy(v => v.Name).Take(200)
                .Select(v => new { id = v.Id.Value, name = v.Name, type = v.ViewType.ToString() }).ToList();
        }
        return ToolResult.Ok(new
        {
            sheets,
            not_found = missing.Count > 0 ? missing : null,
            more_sheets = more > 0 ? $"{more} more sheets match: narrow with numbers or number_starts" : null,
            views_not_on_sheets = notPlaced,
        });
    }

    private static object Read(Document doc, ViewSheet sheet, List<string> fields, bool withViewports)
    {
        var titleBlock = new FilteredElementCollector(doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType().FirstOrDefault();
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Take(Element? e)
        {
            if (e is null) return;
            foreach (Parameter p in e.Parameters)
            {
                if (p.Definition is null) continue;
                var name = p.Definition.Name;
                if (values.ContainsKey(name) || !SheetPick.Wanted(name, fields)) continue;
                var value = RevitHelpers.ParamValue(p);
                if (string.IsNullOrEmpty(value) && fields.Count == 0) continue;
                values[name] = value ?? "";
                if (values.Count >= 80) return;
            }
        }
        Take(sheet);
        Take(titleBlock);

        var revisions = sheet.GetAllRevisionIds().Select(id => doc.GetElement(id)).OfType<Revision>()
            .OrderBy(r => r.SequenceNumber)
            .Select(r => new { id = r.Id.Value, sequence = r.SequenceNumber, number = r.RevisionNumber, description = r.Description, date = r.RevisionDate, issued = r.Issued })
            .ToList();

        object? viewports = null, schedules = null;
        if (withViewports)
        {
            viewports = sheet.GetAllViewports().Select(id => doc.GetElement(id)).OfType<Viewport>().Select(vp =>
            {
                var view = doc.GetElement(vp.ViewId) as View;
                var box = vp.GetBoxOutline();
                var centre = vp.GetBoxCenter();
                return new
                {
                    viewport_id = vp.Id.Value, view_id = vp.ViewId.Value, view = view?.Name, type = view?.ViewType.ToString(), scale = view?.Scale,
                    title_on_sheet = view?.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION)?.AsString() is { Length: > 0 } t ? t : null,
                    viewport_type = doc.GetElement(vp.GetTypeId())?.Name,
                    centre_mm = new[] { Lookup.R(centre.X), Lookup.R(centre.Y) },
                    size_mm = new[] { Lookup.R(box.MaximumPoint.X - box.MinimumPoint.X), Lookup.R(box.MaximumPoint.Y - box.MinimumPoint.Y) },
                };
            }).OrderBy(v => v.view).ToList();
            schedules = new FilteredElementCollector(doc, sheet.Id).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>()
                .Where(si => !si.IsTitleblockRevisionSchedule)
                .Select(si => new { id = si.Id.Value, schedule_id = si.ScheduleId.Value, name = si.Name, at_mm = new[] { Lookup.R(si.Point.X), Lookup.R(si.Point.Y) } })
                .ToList();
        }
        return new
        {
            id = sheet.Id.Value, number = sheet.SheetNumber, name = sheet.Name,
            title_block = titleBlock is null ? null : doc.GetElement(titleBlock.GetTypeId())?.Name,
            fields = values,
            revisions,
            viewports,
            schedules,
        };
    }
}
