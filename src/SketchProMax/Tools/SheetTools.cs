using System.IO;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using SketchProMax.Revit;

namespace SketchProMax.Tools;

public sealed class CreateSheetsTool : IRevitTool
{
    public string Name => "create_sheets";
    public string Description =>
        "Create one or many sheets in one go (a full 'cartoon set'), each with a title block and optional views " +
        "laid out inside the title block's drawing area without overlapping. Set placeholder=true for index-only sheets of other disciplines (no title block, not printed). " +
        "A view can sit on only one sheet (schedules excepted); views already placed are reported as skipped.";
    public string PropertiesJson => """
    {
      "sheets": {
        "type": "array",
        "items": {
          "type": "object",
          "properties": {
            "number": {"type": "string"},
            "name": {"type": "string"},
            "title_block": {"type": "string", "description": "Title block as 'Family: Type', family name or type name (default: first loaded). A name that fits several title blocks is refused with the list."},
            "view_ids": {"type": "array", "items": {"type": "integer"}},
            "drawing_area": {"type": "array", "items": {"type": "number"}, "description": "Optional [x_min, y_min, x_max, y_max] on the sheet in project units (paper size) that views may use. Default: the title block frame minus its title panel, read from the title block (or the area given before for that title block type, which is remembered in the model)."},
            "placeholder": {"type": "boolean"}
          },
          "required": ["number", "name"]
        }
      }
    }
    """;
    public string[] Required => ["sheets"];
    public bool ModifiesModel => true;

    public ToolResult Execute(UIApplication app, ToolArgs args)
    {
        var doc = app.ActiveUIDocument.Document;
        var titleBlocks = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_TitleBlocks)
            .WhereElementIsElementType().Cast<FamilySymbol>().ToList();
        var existingNumbers = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
            .Select(s => s.SheetNumber).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // A title block whose frame only its family shows is read before the transaction (a family can't be opened during one).
        foreach (var spec in args.Array("sheets"))
        {
            if (!spec.TryGetProperty("view_ids", out var vi) || vi.GetArrayLength() == 0 || spec.TryGetProperty("drawing_area", out _)) continue;
            if (spec.TryGetProperty("placeholder", out var p0) && p0.ValueKind == JsonValueKind.True) continue;
            var n0 = spec.TryGetProperty("title_block", out var tb0) ? tb0.GetString() : null;
            FamilySymbol? sym = null;
            if (n0 is null) sym = titleBlocks.OrderBy(s => s.FamilyName).ThenBy(s => s.Name).FirstOrDefault();
            else TypeMatch.TryFind(titleBlocks, n0, "title block", out sym, out _);
            TitleBlockArea.Prepare(doc, sym);
        }

        var results = new List<object>();
        var layouts = new List<SheetLayout.Result>();
        using var t = RevitHelpers.StartTransaction(doc, "Create sheets");
        foreach (var spec in args.Array("sheets"))
        {
            var number = spec.GetProperty("number").GetString()!;
            var name = spec.GetProperty("name").GetString()!;
            if (existingNumbers.Contains(number)) { results.Add(new { number, error = "sheet number already exists" }); continue; }

            ViewSheet sheet;
            FamilySymbol? tb = null;
            if (spec.TryGetProperty("placeholder", out var ph) && ph.GetBoolean())
            {
                sheet = ViewSheet.CreatePlaceholder(doc);
            }
            else
            {
                var tbName = spec.TryGetProperty("title_block", out var tbp) ? tbp.GetString() : null;
                if (tbName is null)
                {
                    tb = titleBlocks.OrderBy(s => s.FamilyName).ThenBy(s => s.Name).FirstOrDefault();
                    if (tb is null) { results.Add(new { number, error = "no title block loaded; load one with load_family or use placeholder=true" }); continue; }
                }
                else if (!TypeMatch.TryFind(titleBlocks, tbName, "title block", out tb, out var tbError))
                {
                    results.Add(new { number, error = tbError });
                    continue;
                }
                sheet = ViewSheet.Create(doc, tb!.Id);
            }
            try
            {
                sheet.SheetNumber = number;
                sheet.Name = name;
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or ArgumentException)
            {
                doc.Delete(sheet.Id);
                results.Add(new { number, error = $"could not set number/name ({ex.Message}); check for characters Revit refuses such as \\ : {{ }} [ ] | ; < > ? ` ~" });
                continue;
            }
            existingNumbers.Add(number);

            var ids = spec.TryGetProperty("view_ids", out var v) ? v.EnumerateArray().Select(e => e.GetInt64()).ToList() : [];
            var area = spec.TryGetProperty("drawing_area", out var da) ? da.EnumerateArray().Select(e => e.GetDouble()).ToList() : null;
            if (ids.Count > 0 && !sheet.IsPlaceholder)
            {
                var layout = SheetLayout.PlaceViews(doc, sheet, ids, area);
                layouts.Add(layout);
                results.Add(new { number, sheetId = sheet.Id.Value, titleBlock = tb is null ? null : TypeMatch.Label(tb), layout.placed, layout.skipped, layout.warnings, layout.drawingArea });
            }
            else results.Add(new { number, sheetId = sheet.Id.Value, titleBlock = tb is null ? null : TypeMatch.Label(tb), placed = new List<long>(), skipped = new List<object>() });
        }
        t.Commit();
        SheetLayout.SaveRemembered(doc, layouts);
        return ToolResult.Ok(results);
    }
}

public sealed class PlaceViewsOnSheetTool : IRevitTool
{
    public string Name => "place_views_on_sheet";
    public string Description =>
        "Place existing views or schedules on an existing sheet, packed inside the title block's drawing area (its frame " +
        "minus the title panel) without overlapping each other or what is already on the sheet. The drawing area is read from " +
        "the title block's lines, or its family; when that fails, pass drawing_area once and it is remembered for that title block type.";
    public string PropertiesJson => """
    {
      "sheet_id": {"type": "integer"},
      "view_ids": {"type": "array", "items": {"type": "integer"}},
      "drawing_area": {"type": "array", "items": {"type": "number"}, "description": "Optional [x_min, y_min, x_max, y_max] on the sheet in project units (paper size) that views may use; remembered in the model for the sheet's title block type. Default: the remembered area, else detected from the title block."}
    }
    """;
    public string[] Required => ["sheet_id", "view_ids"];
    public bool ModifiesModel => true;

    public ToolResult Execute(UIApplication app, ToolArgs args)
    {
        var doc = app.ActiveUIDocument.Document;
        if (doc.GetElement(new ElementId(args.OptLong("sheet_id") ?? -1)) is not ViewSheet sheet)
            return ToolResult.Error("sheet_id is not a sheet.");
        if (sheet.IsPlaceholder) return ToolResult.Error("This is a placeholder sheet; placeholders cannot hold views.");
        if (!args.Has("drawing_area"))
            TitleBlockArea.Prepare(doc, new FilteredElementCollector(doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks)
                .WhereElementIsNotElementType().OfType<FamilyInstance>().FirstOrDefault()?.Symbol);
        using var t = RevitHelpers.StartTransaction(doc, $"Place views on {sheet.SheetNumber}");
        var area = args.Has("drawing_area") ? args.Array("drawing_area").Select(e => e.GetDouble()).ToList() : null;
        var layout = SheetLayout.PlaceViews(doc, sheet, args.LongList("view_ids"), area);
        t.Commit();
        SheetLayout.SaveRemembered(doc, [layout]);
        return ToolResult.Ok(new { layout.placed, layout.skipped, layout.warnings, layout.drawingArea });
    }
}

public sealed class RenameElementsTool : IRevitTool
{
    public string Name => "rename_elements";
    public string Description =>
        "Rename or renumber many elements at once: views, sheets (name and/or number), levels, grids, rooms " +
        "(name and/or number), family types. Use this to apply firm naming conventions across the model. Each element is its own " +
        "step: in a workshared model, elements another user owns are skipped and named with their owner, and one refusal undoes nothing else.";
    public string PropertiesJson => """
    {
      "items": {
        "type": "array",
        "items": {
          "type": "object",
          "properties": {
            "element_id": {"type": "integer"},
            "name": {"type": "string"},
            "number": {"type": "string", "description": "Sheet number or room number."}
          },
          "required": ["element_id"]
        }
      }
    }
    """;
    public string[] Required => ["items"];
    public bool ModifiesModel => true;

    public ToolResult Execute(UIApplication app, ToolArgs args)
    {
        var doc = app.ActiveUIDocument.Document;
        var items = new List<(long id, Element? e, string? name, string? number)>();
        foreach (var i in args.Array("items"))
        {
            var id = i.GetProperty("element_id").GetInt64();
            items.Add((id, doc.GetElement(new ElementId(id)),
                i.TryGetProperty("name", out var nm) ? nm.GetString() : null,
                i.TryGetProperty("number", out var n) ? n.GetString() : null));
        }
        var status = new Dictionary<int, string>();
        // Workshared: elements someone else owns are skipped up front, each with its owner; every other item is its own step.
        var locked = Batch.Locked(doc, items.Where(i => i.e is not null).Select(i => i.e!.Id));
        var run = new List<int>();
        for (var k = 0; k < items.Count; k++)
        {
            if (items[k].e is null) status[k] = "not found";
            else if (locked.TryGetValue(items[k].id, out var why)) status[k] = "locked: " + why;
            else run.Add(k);
        }

        Batch.InGroup(doc, "Rename elements", () =>
        {
            // Sheet and room numbers must be unique at every step, so changing numbers are parked on temporary values first
            // (this is what lets two sheets swap numbers). An item that then fails gets its old number back.
            var park = run.Where(k => items[k].number is not null && items[k].e is ViewSheet or SpatialElement).ToList();
            var original = new Dictionary<int, string>();
            var parked = ItemBatch.Run(doc, "Rename elements (park numbers)", park, k => items[k].id.ToString(), k => [items[k].e!.Id], k =>
            {
                var old = GetNumber(items[k].e!);
                // Letters and digits only: sheet numbers refuse characters such as ~ { } [ ] | ; < > ? \ :
                SetNumber(items[k].e, "TMP" + Guid.NewGuid().ToString("N").Substring(0, 10));
                return old;
            });
            for (var j = 0; j < park.Count; j++)
                if (parked.Items[j].Ok) original[park[j]] = (string)parked.Items[j].Value!;

            var main = ItemBatch.Run(doc, "Rename elements", run, k => items[k].id.ToString(), k => [items[k].e!.Id], k =>
            {
                var (_, e, name, number) = items[k];
                if (number is not null) SetNumber(e, number);
                if (name is not null) e!.Name = name;
                return null;
            }, borrow: false);
            var restore = new List<int>();
            for (var j = 0; j < run.Count; j++)
            {
                var k = run[j];
                status[k] = main.Items[j].Ok ? "ok" : main.Items[j].Error ?? "failed";
                if (!main.Items[j].Ok && original.ContainsKey(k)) restore.Add(k);
            }
            if (restore.Count > 0)
            {
                var back = ItemBatch.Run(doc, "Rename elements (restore numbers)", restore, k => items[k].id.ToString(), k => [items[k].e!.Id],
                    k => { SetNumber(items[k].e, original[k]); return null; }, borrow: false, cancellable: false);
                for (var j = 0; j < restore.Count; j++)
                    if (!back.Items[j].Ok)
                        status[restore[j]] += $" (and its old number '{original[restore[j]]}' could not be put back: {back.Items[j].Error}; it now has a temporary TMP number)";
            }
            return status;
        }, _ => run.Count > 0);

        return ToolResult.Ok(items.Select((i, k) => new { element_id = i.id, status = status.TryGetValue(k, out var st) ? st : "not applied" }));
    }

    private static string GetNumber(Element e) => e switch
    {
        ViewSheet s => s.SheetNumber,
        SpatialElement r => r.Number,
        _ => "",
    };

    private static void SetNumber(Element? e, string number)
    {
        switch (e)
        {
            case ViewSheet s: s.SheetNumber = number; break;
            case SpatialElement r: r.Number = number; break;
            default: throw new ArgumentException("Only sheets and rooms/spaces have numbers.");
        }
    }
}

public sealed class ExportPdfTool : IRevitTool
{
    public string Name => "export_pdf";
    public string Description =>
        "Print sheets or views to PDF (a print/issue set). Defaults to one combined file in Documents\\SketchProMax. Sheets " +
        "go through the issue check first (issue_check), as issue_drawings does: while it has open items for them nothing is " +
        "exported and the result lists them. Views that are not sheets are exported straight away. For a print the user only " +
        "wants to look at (a plain \"print to PDF\", a check print, a review set, not an issue or submission) pass check_print " +
        "true: the issue check is skipped. sheet_set takes the sheets from a saved View/Sheet Set and pdf_setup uses a saved " +
        "PDF export setup (paper size, colour, zoom, hidden items) instead of writing export code. Several sheets into one " +
        "PDF are exported one by one and joined, much faster than Revit's own combined export, which slows with every page.";
    public string PropertiesJson => """
    {
      "view_ids": {"type": "array", "items": {"type": "integer"}, "description": "Sheets or views, in order. Or give sheet_set."},
      "sheet_set": {"type": "string", "description": "Name of a saved View/Sheet Set (Revit's Print dialog): its sheets, by sheet number, then its views. Used when view_ids is not given."},
      "pdf_setup": {"type": "string", "description": "Name of a saved PDF export setup (Revit's Export PDF dialog): its paper size, orientation, colour, zoom and hidden items. Default: the setup this model's PDF exports used last time, else Revit's defaults."},
      "check_print": {"type": "boolean", "description": "true: a print to look at (the user asks to print or export the drawings with no word of issue or submission, or says it is for checking or review). The issue check is skipped and nothing is recorded as issued."},
      "file_name": {"type": "string", "description": "Name for the combined PDF (no extension)."},
      "combine": {"type": "boolean", "description": "One PDF (default true) or one file per sheet."},
      "folder": {"type": "string"},
      "name_pattern": {"type": "string", "description": "One file per sheet named from the pattern, e.g. '{number} - {name}' or 'PRJ-{number}-{revision}'. Placeholders: {number} {name} {revision} {view} {date} {project}. The result checks each file name. With combine false and no pattern, the pattern used last time for this model."}
    }
    """;
    public string[] Required => [];
    public bool ModifiesModel => false;

    public ToolResult Execute(UIApplication app, ToolArgs args)
    {
        // A check print is for looking at, not an issue: the issue check (and its model-wide items) doesn't gate it.
        if (args.OptBool("check_print")) return ExportFromChat(app, args);
        // From Claude (a bridge call), sheets go through the issue check first, as Issue drawings does and as the ribbon's
        // Export PDF does (UI/IssueGateWindow.Before; Approvals.Call is null there, so it isn't checked twice). Views that
        // are not sheets are not an issue set. Other tools' own exports (redline_apply's revised sheets) call Export.
        if (Bridge.Approvals.Call is { } call && Sheets(app.ActiveUIDocument.Document, args) is { Count: > 0 } sheets)
        {
            var checkFolder = Path.Combine(Folder(args), "Issue check");
            if (Bridge.Jobs.CanContinue(Name) is { } job)
            {
                // Each check, and then the export, is its own Revit API call, so Revit stays responsive between them.
                job.Continuation = CheckThenExport(job, call.Chat, sheets.Select(s => s.Id).ToList(), args, checkFolder);
                Bridge.Jobs.Report($"Submit check before the export ({sheets.Count} sheet(s))");
                return ToolResult.Ok(new
                {
                    status = "issue check first", job = job.Id, sheets = sheets.Count,
                    next = $"The issue check runs on these sheets before they are exported. Call wait_for_job (job_id {job.Id}) for the result.",
                });
            }
            // Called from a recipe step: the checks run here, as issue_drawings runs them.
            var run = IssueGate.Check(app, sheets, null, null, checkFolder);
            if (run.Blocked) return Refused(run, sheets.Count);
        }
        return ExportFromChat(app, args);
    }

    /// <summary>
    /// The export once nothing gates it. Several sheets into one PDF, from a call that can hand on (the chat), go sheet
    /// by sheet, each its own Revit API call, and are joined at the end (<see cref="SheetBySheet"/>); anything else at once.
    /// </summary>
    private ToolResult ExportFromChat(UIApplication app, ToolArgs args)
    {
        if (!SheetBySheet.Wanted(args, Ids(app.ActiveUIDocument.Document, args).Count) || Bridge.Jobs.CanContinue(Name) is not { } job)
            return Export(app, args);
        var chat = Bridge.Approvals.Call?.Chat;
        job.Continuation = Stepped(job, chat, args);
        return ToolResult.Ok(new
        {
            status = "exporting sheet by sheet", job = job.Id,
            next = $"The sheets are being exported one by one and joined into one PDF. Call wait_for_job (job_id {job.Id}) for the result.",
        });
    }

    /// <summary>The chat's sheet-by-sheet export as the job's continuation; ends the job.</summary>
    private async Task<ToolResult> Stepped(Bridge.Job job, Bridge.JobControl? chat, ToolArgs args)
    {
        try { return await ExportInSteps(() => job.CancelRequested || chat?.Halting == true, args).ConfigureAwait(false); }
        finally
        {
            job.Finished = DateTime.UtcNow;
            if (Bridge.Jobs.Running == job) Bridge.Jobs.Running = null;
        }
    }

    /// <summary>
    /// Exports the sheets one per Revit API call into a scratch folder, then joins them into the one PDF off Revit's
    /// thread. Revit's own combined export takes longer for every page already written (2 s for the first page, over a
    /// minute by the 30th, in one call), so 70 sheets took more than an hour; one by one each takes its own few seconds
    /// and Revit answers between them. A stop ends it between sheets with nothing written.
    /// </summary>
    private async Task<ToolResult> ExportInSteps(Func<bool> stopping, ToolArgs args)
    {
        var steps = await App.Dispatcher.InvokeAsync(app =>
        {
            var doc = app.ActiveUIDocument?.Document ?? throw new InvalidOperationException("No model is open in Revit any more.");
            return SheetBySheet.Start(doc, Plan(doc, args));
        }).ConfigureAwait(false);
        try
        {
            if (steps.Refusal is { } refused) return ToolResult.Error(refused);
            for (var i = 0; i < steps.Count; i++)
            {
                CancelPoint.Stop("PDF export", i, steps.Count);
                if (stopping()) return ToolResult.Error($"{CancelPoint.Stopped}. {i} of {steps.Count} sheet(s) were exported; no PDF was written.");
                Bridge.Jobs.Report($"Exporting sheet {i + 1} of {steps.Count} to PDF");
                var step = i;
                var failed = await App.Dispatcher.InvokeAsync(app => FailureGuard.Run(() =>
                {
                    try { return steps.One(app.ActiveUIDocument?.Document, step); }
                    catch (Exception ex) { return ToolResult.Error(Bridge.BridgeServer.Describe(this, ex)); }
                })).ConfigureAwait(false);
                if (failed.IsError) return failed;
            }
            Bridge.Jobs.Report($"Joining {steps.Count} sheets into one PDF");
            return await Task.Run(() => steps.Join(CheckPrintNote(args))).ConfigureAwait(false);
        }
        finally { steps.Dispose(); }
    }

    /// <summary>The sheets among view_ids (placeholders left out): what the issue check gates.</summary>
    private static List<ViewSheet> Sheets(Document doc, ToolArgs args) =>
        Ids(doc, args).Select(doc.GetElement).OfType<ViewSheet>().Where(s => !s.IsPlaceholder).ToList();

    /// <summary>What the result says about the issue check of a check print (null otherwise).</summary>
    private static string? CheckPrintNote(ToolArgs args) =>
        args.OptBool("check_print") ? "skipped: a check print for review, not an issue (nothing was recorded as issued)" : null;

    /// <summary>The views to export: view_ids in order, or the saved sheet set's sheets by number, then its other views.</summary>
    internal static List<ElementId> Ids(Document doc, ToolArgs args)
    {
        var given = args.LongList("view_ids");
        if (given.Count > 0) return given.Select(i => new ElementId(i)).ToList();
        if (args.OptString("sheet_set") is not { } name) throw new ArgumentException("Give view_ids (the sheets or views) or sheet_set (a saved View/Sheet Set's name).");
        var sets = new FilteredElementCollector(doc).OfClass(typeof(ViewSheetSet)).Cast<ViewSheetSet>().ToList();
        var set = Named(sets, name, s => s.Name, "View/Sheet Set");
        var views = set.Views.Cast<View>().ToList();
        if (views.Count == 0) throw new ArgumentException($"The View/Sheet Set '{set.Name}' is empty.");
        return views.OfType<ViewSheet>().OrderBy(v => v.SheetNumber, StringComparer.OrdinalIgnoreCase).Cast<View>()
            .Concat(views.Where(v => v is not ViewSheet).OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)).Select(v => v.Id).ToList();
    }

    /// <summary>The saved item called <paramref name="name"/>: exact (any case), else the one name containing it; else the error lists them.</summary>
    private static T Named<T>(List<T> items, string name, Func<T, string> nameOf, string what)
    {
        name = name.Trim();
        var exact = items.Where(i => string.Equals(nameOf(i), name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1) return exact[0];
        var part = items.Where(i => nameOf(i).IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        if (exact.Count == 0 && part.Count == 1) return part[0];
        var names = string.Join("; ", items.Select(nameOf).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).Take(40));
        throw new ArgumentException(part.Count > 1
            ? $"More than one {what} matches '{name}': {string.Join("; ", part.Select(nameOf))}. Give the full name."
            : $"No {what} is called '{name}'. Saved ones: {(names.Length > 0 ? names : "none")}.");
    }

    private static string Folder(ToolArgs args) => OutputPaths.Checked(args.OptString("folder"))
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SketchProMax");

    private static ToolResult Refused(IssueGate.Run run, int sheets) =>
        ToolResult.Ok(new { stopped = IssueGateMath.ExportRefusal(run.Groups), sheets, issueCheck = IssueGate.Chat(run) });

    /// <summary>
    /// The chat's export of sheets, after the call returned: the four checks and then the export, each its own Revit API
    /// call. A stop (cancel_job, the Job button, the chat's Stop) ends it between checks with nothing exported. Ends the job.
    /// </summary>
    private async Task<ToolResult> CheckThenExport(Bridge.Job job, Bridge.JobControl? chat, List<ElementId> ids, ToolArgs args, string checkFolder)
    {
        bool Stopping() => job.CancelRequested || chat?.Halting == true;
        try
        {
            var checking = await App.Dispatcher.InvokeAsync(app =>
            {
                var doc = app.ActiveUIDocument?.Document ?? throw new InvalidOperationException("No model is open in Revit any more.");
                var sheets = ids.Select(id => doc.GetElement(id)).OfType<ViewSheet>().ToList();
                if (sheets.Count != ids.Count) throw new InvalidOperationException("A sheet to export was deleted, or another model is active now.");
                return IssueGate.Begin(app, sheets, null, null, checkFolder);
            }).ConfigureAwait(false);
            for (var i = 0; i < checking.Count; i++)
            {
                CancelPoint.Stop("Submit check", i, checking.Count);
                if (Stopping()) return ToolResult.Error($"{CancelPoint.Stopped}. The issue check did not finish; nothing was exported.");
                var step = i;
                await App.Dispatcher.InvokeAsync(app => { checking.Step(app, step); return true; }).ConfigureAwait(false);
            }
            var run = await App.Dispatcher.InvokeAsync(app => checking.Finish(app)).ConfigureAwait(false);
            if (run.Blocked) return Refused(run, ids.Count);
            if (Stopping()) return ToolResult.Error($"{CancelPoint.Stopped}. The issue check was clear, but nothing was exported.");
            if (SheetBySheet.Wanted(args, ids.Count)) return await ExportInSteps(Stopping, args).ConfigureAwait(false);
            Bridge.Jobs.Report($"Exporting {ids.Count} sheet(s) to PDF");
            return await App.Dispatcher.InvokeAsync(app => FailureGuard.Run(() =>
            {
                try { return Export(app, args); }
                catch (Exception ex) { return ToolResult.Error(Bridge.BridgeServer.Describe(this, ex)); }
            })).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return ToolResult.Error($"The issue check before the export stopped ({ex.GetType().Name}: {ex.Message}). Nothing was exported.");
        }
        finally
        {
            job.Finished = DateTime.UtcNow;
            if (Bridge.Jobs.Running == job) Bridge.Jobs.Running = null;
        }
    }

    /// <summary>What an export writes, read from the call before anything is exported.</summary>
    internal sealed record PdfPlan(string Folder, List<ElementId> Ids, PDFExportOptions Options, string? Pattern, string? DefaultsNote)
    {
        /// <summary>The one combined file, or null for one file per sheet.</summary>
        public string? Combined => Pattern is null && Options.Combine ? Path.Combine(Folder, Options.FileName + ".pdf") : null;
    }

    /// <summary>The folder, views, saved setup and naming of this call (this model's from last time where left out).</summary>
    internal static PdfPlan Plan(Document doc, ToolArgs args)
    {
        var folder = Folder(args);
        var ids = Ids(doc, args);
        // The setup and naming this model's exports used last time, when this call leaves them out (ExportDefaults).
        var model = Chat.ChatPane.ModelKey(doc);
        var remembered = ExportDefaults.For(model);
        var usedDefaults = new List<string>();
        var setups = new FilteredElementCollector(doc).OfClass(typeof(ExportPDFSettings)).Cast<ExportPDFSettings>().ToList();
        var setupName = ExportDefaults.Pick("pdf_setup", args.OptString("pdf_setup"), remembered, usedDefaults,
            n => setups.Any(s => string.Equals(s.Name, n, StringComparison.OrdinalIgnoreCase)));
        // A pattern makes one file per sheet: reused only when this call asks for separate files.
        var patternGiven = args.OptString("name_pattern");
        var pattern = patternGiven ?? (args.Has("combine") && !args.OptBool("combine", true)
            ? ExportDefaults.Pick("name_pattern", null, remembered, usedDefaults) : null);
        // A saved PDF export setup brings its paper, colour, zoom and hidden items; the file name and combining stay this call's.
        var options = setupName is { } setup
            ? Named(setups, setup, s => s.Name,
                "saved PDF export setup (Export > PDF; printer settings from the Print dialog are not PDF setups)").GetOptions()
            : new PDFExportOptions();
        options.Combine = args.OptBool("combine", true);
        options.FileName = OutputPaths.Checked(args.OptString("file_name")) ?? $"{doc.Title} - {DateTime.Now:yyyy-MM-dd HHmm}";
        Directory.CreateDirectory(folder);
        ExportDefaults.Remember(model, new Dictionary<string, string?> { ["pdf_setup"] = args.OptString("pdf_setup"), ["name_pattern"] = patternGiven });
        var defaultsNote = usedDefaults.Count == 0 ? null
            : $"Used this model's export settings from last time: {string.Join(", ", usedDefaults)}. Say so in a line; pass other values to change them.";
        return new PdfPlan(folder, ids, options, pattern, defaultsNote);
    }

    /// <summary>The export itself, with no issue check: the ribbon (after its own check), the tests and other tools' exports.</summary>
    internal static ToolResult Export(UIApplication app, ToolArgs args)
    {
        var doc = app.ActiveUIDocument.Document;
        var plan = Plan(doc, args);
        var (folder, ids, options, pattern, defaultsNote) = (plan.Folder, plan.Ids, plan.Options, plan.Pattern, plan.DefaultsNote);
        if (pattern is not null)
        {
            ExportNames.RequireUnique(doc, ids, pattern);
            var naming = new List<object>();
            options.Combine = true;
            foreach (var id in ids)
            {
                var view = doc.GetElement(id) as View ?? throw new ArgumentException($"{id.Value} is not a view or sheet.");
                var expected = ExportNames.For(doc, view, pattern);
                options.FileName = expected;
                if (FileInUse.Why(Path.Combine(folder, expected + ".pdf")) is { } inUse)
                {
                    naming.Add(new { view = view.Name, expected = expected + ".pdf", found = (string?)null, ok = false, error = inUse });
                    continue;
                }
                var before = new HashSet<string>(Directory.GetFiles(folder), StringComparer.OrdinalIgnoreCase);
                var started = DateTime.UtcNow;
                if (!doc.Export(folder, [id], options)) { naming.Add(new { view = view.Name, expected = expected + ".pdf", found = (string?)null, ok = false }); continue; }
                naming.Add(ExportNames.Settle(folder, expected, ".pdf", before, started, view.Name));
            }
            return ToolResult.Ok(new { folder, exported = ids.Count, naming, issueCheck = CheckPrintNote(args), defaults = defaultsNote });
        }
        // Revit only says "failed" when it can't write the file; the usual cause is the same PDF open in a viewer.
        var combined = plan.Combined;
        if (combined is not null && FileInUse.Why(combined) is { } locked) return ToolResult.Error(locked);
        // Several sheets into one file: one by one and joined, as the chat does (here all in this one call).
        if (SheetBySheet.Wanted(args, ids.Count))
        {
            using var steps = SheetBySheet.Start(doc, plan);
            if (steps.Refusal is { } refused) return ToolResult.Error(refused);
            for (var i = 0; i < steps.Count; i++)
                if (steps.One(doc, i) is { IsError: true } failed) return failed;
            return steps.Join(CheckPrintNote(args));
        }
        var exportStarted = DateTime.UtcNow;
        var ok = doc.Export(folder, ids, options);
        if (ok) return ToolResult.Ok(new { folder, exported = ids.Count, file = combined, issueCheck = CheckPrintNote(args), defaults = defaultsNote });
        var held = combined is not null
            ? FileInUse.Why(combined)
            : FileInUse.Describe(Directory.GetFiles(folder, "*.pdf").Where(f => File.GetLastWriteTimeUtc(f) < exportStarted && FileInUse.Why(f) is not null).ToList());
        return ToolResult.Error(held ?? "Revit reported the PDF export failed. Check that the folder can be written to and that no PDF of " +
                                         "the same name is open in a PDF viewer, or pass another file_name or folder, then try again.");
    }
}

/// <summary>
/// Several sheets into one PDF without Revit's combined export, which gets slower with every page it has written (in a
/// 70-sheet set: 2 s for sheet 1, 20 s for sheet 10, 66 s for sheet 30, over an hour in all). Each sheet is
/// exported on its own into a scratch folder (<see cref="One"/>, one Revit API call each when the caller can), and the
/// pages are then copied into the one file in order with PDFium (<see cref="Join"/>), off Revit's thread.
/// </summary>
internal sealed class SheetBySheet : IDisposable
{
    private readonly ExportPdfTool.PdfPlan _plan;
    private readonly string _scratch;
    private readonly string _model;
    private readonly string[] _files;

    /// <summary>Why nothing can be exported (the target is open in a viewer), or null.</summary>
    public string? Refusal { get; private init; }

    public int Count => _plan.Ids.Count;

    private SheetBySheet(Document doc, ExportPdfTool.PdfPlan plan)
    {
        _plan = plan;
        _model = Key(doc);
        _scratch = Path.Combine(Path.GetTempPath(), "SketchProMax", "pdf-" + Guid.NewGuid().ToString("N").Substring(0, 12));
        _files = new string[plan.Ids.Count];
    }

    /// <summary>
    /// True when this call's export goes sheet by sheet: two or more views into one combined file (no name_pattern).
    /// </summary>
    public static bool Wanted(ToolArgs args, int views) =>
        views > 1 && args.OptBool("combine", true) && args.OptString("name_pattern") is null;

    /// <summary>On Revit's thread: checks the target can be written and makes the scratch folder.</summary>
    public static SheetBySheet Start(Document doc, ExportPdfTool.PdfPlan plan)
    {
        var target = plan.Combined ?? throw new InvalidOperationException("Sheet by sheet export needs one combined file.");
        var missing = plan.Ids.Where(id => doc.GetElement(id) is not View).Select(id => id.Value).ToList();
        if (missing.Count > 0) throw new ArgumentException($"{string.Join(", ", missing.Take(10))} {(missing.Count == 1 ? "is" : "are")} not a view or sheet.");
        var steps = new SheetBySheet(doc, plan) { Refusal = FileInUse.Why(target) };
        Directory.CreateDirectory(plan.Folder);
        Directory.CreateDirectory(steps._scratch);
        return steps;
    }

    private static string Key(Document doc) => string.IsNullOrEmpty(doc.PathName) ? doc.Title : doc.PathName;

    /// <summary>On Revit's thread: exports view <paramref name="index"/> on its own into the scratch folder.</summary>
    public ToolResult One(Document? doc, int index)
    {
        if (doc is null || Key(doc) != _model)
            return ToolResult.Error($"Another model is active in Revit now, so the export stopped after {index} of {Count} sheet(s); no PDF was written. Switch back to the model and ask again.");
        var id = _plan.Ids[index];
        var view = doc.GetElement(id) as View ?? throw new InvalidOperationException($"View or sheet {id.Value} was deleted during the export.");
        var name = (index + 1).ToString("D4");
        var options = _plan.Options;
        options.Combine = true;
        options.FileName = name;
        var started = DateTime.UtcNow;
        if (!doc.Export(_scratch, [id], options))
            return ToolResult.Error($"Revit couldn't export '{(view is ViewSheet s ? s.SheetNumber + " - " + s.Name : view.Name)}' to PDF, so no PDF was written. Try again, or leave that sheet out.");
        var file = Path.Combine(_scratch, name + ".pdf");
        if (!File.Exists(file))
            file = new DirectoryInfo(_scratch).GetFiles("*.pdf").Where(f => f.LastWriteTimeUtc >= started.AddSeconds(-2) && !_files.Contains(f.FullName, StringComparer.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc).Select(f => f.FullName).FirstOrDefault()
                ?? throw new IOException($"Revit said it exported '{view.Name}' but no PDF appeared in {_scratch}.");
        _files[index] = file;
        return ToolResult.Ok(new { exported = index + 1 });
    }

    /// <summary>
    /// Off Revit's thread: copies every sheet's pages, in order, into the one PDF. When that can't be done the sheets'
    /// PDFs are kept in a folder beside it, so nothing exported is lost.
    /// </summary>
    public ToolResult Join(string? checkPrintNote)
    {
        var target = _plan.Combined!;
        if (FileInUse.Why(target) is { } locked) return Keep(locked);
        try
        {
            var pages = PdfEngine.Run(() =>
            {
                var docs = new List<PdfEngine.Doc>();
                try
                {
                    var outs = new List<PdfEngine.Out>();
                    foreach (var f in _files)
                    {
                        var d = PdfEngine.Doc.Open(f);
                        docs.Add(d);
                        for (var p = 0; p < d.Pages; p++) outs.Add(new PdfEngine.Out(d, p, 0));
                    }
                    PdfEngine.Write(outs, target);
                    return outs.Count;
                }
                finally { foreach (var d in docs) d.Dispose(); }
            });
            return ToolResult.Ok(new
            {
                folder = _plan.Folder, exported = Count, pages, file = target, how = "sheet by sheet, joined into one PDF",
                issueCheck = checkPrintNote, defaults = _plan.DefaultsNote,
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Keep($"The sheets were exported but couldn't be joined into one PDF ({ex.Message}).");
        }
    }

    /// <summary>Moves the sheets' PDFs next to the target, named by order, and says where they are.</summary>
    private ToolResult Keep(string why)
    {
        var folder = Path.Combine(_plan.Folder, _plan.Options.FileName + " (sheets)");
        try
        {
            Directory.CreateDirectory(folder);
            for (var i = 0; i < _files.Length; i++)
                if (_files[i] is { } f && File.Exists(f)) File.Copy(f, Path.Combine(folder, $"{i + 1:D3}.pdf"), true);
            return ToolResult.Error($"{why} Each sheet's PDF is in '{folder}', in order. Pass another file_name, or close the PDF in the viewer, and ask again.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ToolResult.Error($"{why} The sheets' PDFs couldn't be kept either ({ex.Message}).");
        }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_scratch)) Directory.Delete(_scratch, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Why an export can't write a file: it is open in another program (a PDF viewer) or read-only. Null when it can.</summary>
internal static class FileInUse
{
    public static string? Why(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return $"'{Path.GetFileName(path)}' is read-only (or this user may not change it), so it can't be overwritten. " +
                   "Pass another file_name or folder, or ask the user to clear the read-only flag.";
        }
        catch (IOException)
        {
            return $"'{Path.GetFileName(path)}' is open in another program, most likely a PDF viewer, so Revit can't overwrite it. " +
                   "Ask the user to close it there (or pass another file_name), then try again.";
        }
    }

    /// <summary>One message for several files held open, or null when there are none.</summary>
    public static string? Describe(List<string> held)
    {
        if (held.Count == 0) return null;
        if (held.Count == 1) return Why(held[0]);
        return $"{held.Count} PDFs in the folder are open in another program, most likely a PDF viewer, so Revit can't overwrite them (" +
               string.Join(", ", held.Take(5).Select(Path.GetFileName)) + (held.Count > 5 ? ", ..." : "") +
               "). Ask the user to close them there (or pass another folder), then try again.";
    }
}

/// <summary>
/// Places views and schedules on a sheet inside the title block's drawing area: the frame minus the title panel
/// (see <see cref="TitleBlockArea"/>), or a rectangle the caller gives. Each new viewport (box and label)
/// is packed top-left first next to what is already on the sheet, with a gap, so nothing overlaps.
/// </summary>
internal static class SheetLayout
{
    private const double Gap = 8 / 304.8; // 8 mm on paper, in feet

    /// <summary>
    /// What was placed. A drawing area to remember is in Remember: the caller saves it with <see cref="SaveRemembered"/>
    /// after committing, so a busy settings element in a workshared model never undoes the sheet work.
    /// </summary>
    public sealed record Result(List<long> placed, List<object> skipped, List<string> warnings, Dictionary<string, object?> drawingArea)
    {
        public KeyValuePair<string, string?>? Remember { get; init; }
    }

    /// <summary>Saves the drawing areas the layouts asked to remember (call with no transaction open); notes when it could not.</summary>
    public static void SaveRemembered(Document doc, IReadOnlyList<Result> layouts)
    {
        var asked = layouts.Where(l => l.Remember is not null).ToList();
        if (asked.Count == 0) return;
        var values = asked.Select(l => l.Remember!.Value).GroupBy(kv => kv.Key).Select(g => g.Last()).ToList();
        if (ProjectStore.TryRemember(doc, values) is not { } why) return;
        foreach (var l in asked)
            l.drawingArea["note"] = $"The drawing area was used but not remembered for this title block type ({why}); pass drawing_area again next time.";
    }

    private readonly record struct Box(double X0, double Y0, double X1, double Y1)
    {
        public double W => X1 - X0;
        public double H => Y1 - Y0;
        public Box Union(Box o) => new(Math.Min(X0, o.X0), Math.Min(Y0, o.Y0), Math.Max(X1, o.X1), Math.Max(Y1, o.Y1));
        public Box Inset(double d) => W > 4 * d && H > 4 * d ? new(X0 + d, Y0 + d, X1 - d, Y1 - d) : this;
        public bool Overlaps(Box o, double gap) =>
            X0 < o.X1 + gap - 1e-6 && X1 > o.X0 - gap + 1e-6 && Y0 < o.Y1 + gap - 1e-6 && Y1 > o.Y0 - gap + 1e-6;
    }

    /// <summary>
    /// Places the views. A given drawing_area is remembered for the sheet's title block type (when
    /// <paramref name="remember"/>); otherwise the area comes from what was remembered, then from the title block's
    /// lines on the sheet, then from its family (read by <see cref="TitleBlockArea.Prepare"/> before the transaction).
    /// </summary>
    public static Result PlaceViews(Document doc, ViewSheet sheet, List<long> ids, List<double>? area, bool remember = true)
    {
        var placed = new List<long>();
        var skipped = new List<object>();
        var warnings = new List<string>();
        doc.Regenerate(); // the sheet and title block extents are only valid after regeneration

        var full = SheetExtents(doc, sheet, out var titleBlock, warnings);
        var tb = titleBlock as FamilyInstance;
        Box usable;
        string source;
        string? note = null;
        KeyValuePair<string, string?>? toRemember = null;
        if (area is { Count: 4 })
        {
            double a0 = RevitHelpers.ToInternal(doc, area[0]), a1 = RevitHelpers.ToInternal(doc, area[1]);
            double a2 = RevitHelpers.ToInternal(doc, area[2]), a3 = RevitHelpers.ToInternal(doc, area[3]);
            usable = new Box(Math.Min(a0, a2), Math.Min(a1, a3), Math.Max(a0, a2), Math.Max(a1, a3));
            source = "given";
            if (remember && tb is not null)
            {
                toRemember = TitleBlockArea.Remembering(tb, new LayoutMath.Rect(usable.X0, usable.Y0, usable.X1, usable.Y1));
                note = $"Remembered this drawing area for title block '{TypeMatch.Label(tb.Symbol)}' in this model; later create_sheets and place_views_on_sheet calls use it without drawing_area.";
            }
        }
        else
        {
            if (area is not null) warnings.Add("drawing_area needs four numbers [x_min, y_min, x_max, y_max]; used the title block's drawing area.");
            if (tb is null) { usable = full.Inset(Gap); source = "sheet extents"; }
            else if (TitleBlockArea.Find(doc, sheet, tb, out source) is { } found)
                usable = new Box(found.X0, found.Y0, found.X1, found.Y1).Inset(Gap);
            else
            {
                usable = full.Inset(Gap);
                source = "whole sheet";
                warnings.Add($"Could not find the drawing area of title block '{TypeMatch.Label(tb.Symbol)}' (no frame in its lines on the sheet or in its family); " +
                             "views are laid out over the whole sheet. Pass drawing_area [x_min, y_min, x_max, y_max] once: it is remembered for this title block type.");
            }
            if (usable.W < 0.3 * full.W || usable.H < 0.3 * full.H)
            {
                warnings.Add($"The drawing area found ({source}) looked implausibly small; used the whole sheet. Pass drawing_area to set it (it is remembered).");
                usable = full.Inset(Gap);
                source = "whole sheet";
            }
        }

        // What is already on the sheet stays where it is; new views go around it.
        var occupied = new List<Box>();
        foreach (var vpId in sheet.GetAllViewports())
            if (doc.GetElement(vpId) is Viewport vp) occupied.Add(ViewportBox(vp));
        foreach (var si in new FilteredElementCollector(doc, sheet.Id).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>())
            if (!si.IsTitleblockRevisionSchedule && si.get_BoundingBox(sheet) is { } sb) occupied.Add(new Box(sb.Min.X, sb.Min.Y, sb.Max.X, sb.Max.Y));

        // Create everything at the area centre first, regenerate once, then read the real sizes and move.
        var start = new XYZ((usable.X0 + usable.X1) / 2, (usable.Y0 + usable.Y1) / 2, 0);
        var made = new List<(long id, Element element)>();
        foreach (var id in ids)
        {
            var viewId = new ElementId(id);
            var view = doc.GetElement(viewId) as View;
            if (view is null) { skipped.Add(new { id, reason = "not a view" }); continue; }
            try
            {
                if (view is ViewSchedule) made.Add((id, ScheduleSheetInstance.Create(doc, sheet.Id, viewId, start)));
                else if (Viewport.CanAddViewToSheet(doc, sheet.Id, viewId)) made.Add((id, Viewport.Create(doc, sheet.Id, viewId, start)));
                else skipped.Add(new { id, reason = "already on a sheet or not placeable" });
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex) { skipped.Add(new { id, reason = ex.Message }); }
        }
        if (made.Count == 0) return new Result(placed, skipped, warnings, AreaInfo(doc, usable, source, note)) { Remember = toRemember };
        doc.Regenerate();

        double offX = full.X1 + 4 * Gap, offTop = full.Y1;
        foreach (var (id, element) in made)
        {
            Box? current = element switch
            {
                Viewport vp => ViewportBox(vp),
                _ => element.get_BoundingBox(sheet) is { } bb ? new Box(bb.Min.X, bb.Min.Y, bb.Max.X, bb.Max.Y) : null,
            };
            if (current is not { } cur) { placed.Add(id); continue; }
            Box target;
            if (Fit(usable, occupied, cur.W, cur.H) is { } spot)
            {
                target = spot;
                occupied.Add(target);
            }
            else
            {
                // Too big for the free area at its scale: park it beside the sheet rather than over the title block or other views.
                target = new Box(offX, offTop - cur.H, offX + cur.W, offTop);
                offTop -= cur.H + Gap;
                var name = (doc.GetElement(new ElementId(id)) as View)?.Name;
                warnings.Add($"View {id} '{name}' ({Len(doc, cur.W)} x {Len(doc, cur.H)}) does not fit in the free drawing area " +
                             $"({Len(doc, usable.W)} x {Len(doc, usable.H)}); it was placed to the right of the sheet. Change its scale or crop, or use a larger title block.");
            }
            var delta = new XYZ(target.X0 - cur.X0, target.Y0 - cur.Y0, 0);
            if (!delta.IsZeroLength())
            {
                if (element is Viewport vp) vp.SetBoxCenter(vp.GetBoxCenter() + delta);
                else if (element is ScheduleSheetInstance si) si.Point = si.Point + delta;
            }
            placed.Add(id);
        }
        return new Result(placed, skipped, warnings, AreaInfo(doc, usable, source, note)) { Remember = toRemember };
    }

    private static string Len(Document doc, double feet) => RevitHelpers.FromInternal(doc, feet).ToString("0.#");

    private static Dictionary<string, object?> AreaInfo(Document doc, Box b, string source, string? note) => new()
    {
        ["min"] = new[] { RevitHelpers.FromInternal(doc, b.X0), RevitHelpers.FromInternal(doc, b.Y0) },
        ["max"] = new[] { RevitHelpers.FromInternal(doc, b.X1), RevitHelpers.FromInternal(doc, b.Y1) },
        ["source"] = source,
        ["note"] = note,
    };

    /// <summary>The highest, then leftmost, free spot of w x h inside the area, touching the area corner or another box.</summary>
    private static Box? Fit(Box area, List<Box> occupied, double w, double h)
    {
        var candidates = new List<(double x, double y)> { (area.X0, area.Y1) };
        foreach (var r in occupied)
        {
            candidates.Add((r.X1 + Gap, r.Y1));
            candidates.Add((r.X1 + Gap, area.Y1));
            candidates.Add((r.X0, r.Y0 - Gap));
            candidates.Add((area.X0, r.Y0 - Gap));
        }
        foreach (var (x, y) in candidates.OrderByDescending(c => Math.Round(c.y, 5)).ThenBy(c => c.x))
        {
            var b = new Box(x, y - h, x + w, y);
            if (b.X0 < area.X0 - 1e-6 || b.X1 > area.X1 + 1e-6 || b.Y0 < area.Y0 - 1e-6 || b.Y1 > area.Y1 + 1e-6) continue;
            if (occupied.Any(o => o.Overlaps(b, Gap))) continue;
            return b;
        }
        return null;
    }

    /// <summary>The viewport's box together with its title label.</summary>
    private static Box ViewportBox(Viewport vp)
    {
        var o = vp.GetBoxOutline();
        var box = new Box(o.MinimumPoint.X, o.MinimumPoint.Y, o.MaximumPoint.X, o.MaximumPoint.Y);
        try
        {
            var l = vp.GetLabelOutline();
            if (l is not null && !l.IsEmpty) box = box.Union(new Box(l.MinimumPoint.X, l.MinimumPoint.Y, l.MaximumPoint.X, l.MaximumPoint.Y));
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { } // no label shown
        return box;
    }

    private static Box SheetExtents(Document doc, ViewSheet sheet, out Element? titleBlock, List<string> warnings)
    {
        titleBlock = new FilteredElementCollector(doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks)
            .WhereElementIsNotElementType().FirstOrDefault();
        if (titleBlock?.get_BoundingBox(sheet) is { } bb && bb.Max.X - bb.Min.X > 0.3 && bb.Max.Y - bb.Min.Y > 0.3)
            return new Box(bb.Min.X, bb.Min.Y, bb.Max.X, bb.Max.Y);
        var o = sheet.Outline;
        if (o is not null && o.Max.U - o.Min.U > 0.3 && o.Max.V - o.Min.V > 0.3)
            return new Box(o.Min.U, o.Min.V, o.Max.U, o.Max.V);
        warnings.Add("Could not read the sheet size; assumed A1 landscape (841 x 594 mm) from the sheet origin.");
        return new Box(0, 0, 841 / 304.8, 594 / 304.8);
    }
}
