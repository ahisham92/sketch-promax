using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using SketchProMax.Revit;
using Color = Autodesk.Revit.DB.Color;
using Point = System.Windows.Point;
using FormattedText = System.Windows.Media.FormattedText;
using Transform = Autodesk.Revit.DB.Transform;

namespace SketchProMax.Tools;

/// <summary>
/// match_drawing_format: makes any project's drawings look like a reference set the user calls neat (an earlier
/// project's model and/or its issued PDFs). learn reads the reference: per kind of view its template, filters and their
/// colours, category colours, hidden categories, detail level, scale, view title and title block, the object styles and
/// materials' patterns, plus the annotation types (drawing_standard), and keeps pictures of its views and issued pages.
/// apply copies that look onto this model's views (templates, filters, fill and line patterns, view title types copied
/// across from the reference model, the Revit API's Transfer Project Standards). check compares each view with its
/// reference view and gives both pictures side by side, so nothing is called done until it looks the same (bug 142).
/// </summary>
public sealed partial class DrawingFormatTool : IRevitTool
{
    public const string ToolName = "match_drawing_format";

    /// <summary>The most views one call reads or changes: Revit must not be held long.</summary>
    public const int MaxViews = 40;

    /// <summary>The most issued PDF pages kept as pictures from one learn.</summary>
    public const int MaxPages = 80;

    public string Name => ToolName;
    public string Description =>
        "Sketch ProMax's built-in drawing standard (read from an issued port submission the user calls neat) is used by every project " +
        "with no reference set of its own: action=show lists it, action=apply gives the views its colours per part (concrete, piles, " +
        "sheet piles, fenders, rock...), text and dimension styles, detail level and halftone grids, and action=check lists what differs. " +
        "Make this project's drawings look like a reference set the user calls neat (another project's model and/or its issued PDFs), " +
        "the same colours, filters, view templates, line weights, view titles and annotation, for any project. " +
        "action=learn: reference_path (.rvt, opened in the background detached and closed again, or an open model's title) with the reference views " +
        "(sheet_numbers, sheet_set, name_contains or view_ids in that model; default all its sheets), and/or pdf_folder (issued sheets as PDFs, kept as " +
        "pictures by drawing number). It also learns the annotation types (drawing_standard), and this model uses it from then on; " +
        "for_all_projects=true makes it the format of every model without its own. action=show: the format this model uses. " +
        "action=apply: this model's views (view_ids, sheet_numbers, sheet_set, name_contains; default the open view or sheet) get the look of " +
        "their reference view: its view template (copied across; a same-named older one is kept renamed), else its filters with their colours, " +
        "category colours, hidden categories, detail level and crop frame; the sheet's view titles; object_styles (default true) and same-named " +
        "materials' patterns (materials, default true); dimensions, text and tags changed to the standard's types (annotation, default true); " +
        "title_block and set_scale only when asked. filter_map {reference filter: this model's filter} gives this project's own filter the reference " +
        "filter's colours when the reference's rule catches nothing here. Needs the reference model (reference_path from learn). " +
        "action=check: lists per view what still differs (with the fix) and returns the view (or its sheet, on_sheet default true) beside the " +
        "reference's picture: look at every pair (picture=index), fix, and check again; a view is done only when both match and look the same.";
    public string PropertiesJson => """
    {
      "action": {"type": "string", "enum": ["learn", "show", "apply", "check"]},
      "reference_path": {"type": "string", "description": "learn/apply: the reference project's .rvt (or the title of a model open in Revit)."},
      "pdf_folder": {"type": "string", "description": "learn: a folder of issued sheets as PDFs (one sheet per file, or several pages)."},
      "view_ids": {"type": "array", "items": {"type": "integer"}, "description": "Views or sheets (a sheet stands for the views on it). learn: in the reference model; apply/check: in this model."},
      "sheet_numbers": {"type": "array", "items": {"type": "string"}},
      "sheet_set": {"type": "string"},
      "name_contains": {"type": "string"},
      "name": {"type": "string", "description": "The format's name (default: the reference model's name). It is the drawing standard's name too."},
      "for_all_projects": {"type": "boolean", "description": "learn: every model without a format of its own uses this one."},
      "add": {"type": "boolean", "description": "learn: add to what was learned before (default: start again)."},
      "filter_map": {"type": "object", "description": "apply: {\"reference filter\": \"this model's filter\"}: this model's filter gets the reference filter's visibility and colours."},
      "object_styles": {"type": "boolean", "description": "apply: line weights, colours and patterns per category as in the reference (default true)."},
      "materials": {"type": "boolean", "description": "apply: materials with the reference's names get its cut and surface patterns (default true)."},
      "annotation": {"type": "boolean", "description": "apply: dimensions, text and tags in the views take the standard's types (default true)."},
      "title_block": {"type": "boolean", "description": "apply: the sheets take the reference's title block (default false: keep this project's own)."},
      "set_scale": {"type": "boolean", "description": "apply: the views take the reference view's scale (default false)."},
      "on_sheet": {"type": "boolean", "description": "check: compare the sheet the view is on (default true)."},
      "picture": {"type": "integer", "description": "check: which view's pair to show, from 0 in the list (default: the first that differs)."},
      "house": {"type": "boolean", "description": "show/apply/check: use the built-in office standard even when a reference set was learned."}
    }
    """;
    public string[] Required => ["action"];
    public bool ModifiesModel => true;

    public ToolResult Execute(UIApplication app, ToolArgs args)
    {
        var doc = app.ActiveUIDocument.Document;
        var model = Checks.ModelKey(doc);
        var action = args.String("action").Trim().ToLowerInvariant();
        var name = args.OptString("name")?.Trim();
        var all = DrawingStandard.Load();
        // The built-in office standard: asked for, or no reference set learned for this model and none named (bug 142).
        var house = args.OptBool("house") || (string.IsNullOrEmpty(name) && DrawingStandard.For(all, model) is not { Format: not null });
        if (house && action is "show" or "apply" or "check")
            return action switch
            {
                "show" => ToolResult.Ok(new { built_in = HouseStyle.Summary(HouseStyle.BuiltIn()), note = "This is the standard every project follows unless a reference set is learned for it (action=learn)." }),
                "apply" => HouseApply(doc, args),
                _ => HouseCheck(doc, args),
            };
        return action switch
        {
            "learn" => Learn(app, doc, model, args, name),
            "show" => DrawingStandard.For(all, model, name) is { Format: { } f } s
                ? ToolResult.Ok(new { format = s.Name, look = DrawingFormat.Summary(f), annotation = DrawingStandard.Summary(s) })
                : ToolResult.Error(None(all, name)),
            "apply" => Apply(app, doc, model, args, name),
            "check" => Check(doc, model, args, name),
            _ => ToolResult.Error("action is learn, show, apply or check."),
        };
    }

    private static string None(Dictionary<string, DrawingStandard.Standard> all, string? name)
    {
        var formats = all.Values.Where(s => s.Format is not null).Select(s => s.Name).ToList();
        if (!string.IsNullOrEmpty(name)) return $"There is no drawing format named '{name}'. Learned: {(formats.Count == 0 ? "none" : string.Join(", ", formats))}.";
        return formats.Count == 0
            ? "No drawing format is learned, so the office standard built into Sketch ProMax applies: match_drawing_format action=apply, then action=check, without asking the user which set to learn (bug 143)."
            : "This model has no drawing format. Learned: " + string.Join(", ", formats) + ". Learn again with this model attached, or name one (name).";
    }

    // ---- learn ---------------------------------------------------------------------------------------------------------

    private static ToolResult Learn(UIApplication app, Document doc, string model, ToolArgs args, string? name)
    {
        var refPath = args.OptString("reference_path")?.Trim().Trim('"');
        var pdfFolder = args.OptString("pdf_folder")?.Trim().Trim('"');
        if (string.IsNullOrEmpty(refPath) && string.IsNullOrEmpty(pdfFolder))
            return ToolResult.Error("Give reference_path (the reference project's .rvt) and/or pdf_folder (its issued sheets as PDFs).");
        if (!string.IsNullOrEmpty(pdfFolder) && !Directory.Exists(pdfFolder)) return ToolResult.Error($"No folder at {pdfFolder}.");

        var looks = new List<DrawingFormat.ViewLook>();
        var facts = new List<DrawingStandard.ViewFacts>();
        var styles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var materials = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string refTitle = "", refKey = "", fullPath = "", asked = "", left = "";
        var store = Folder(name ?? "");

        if (!string.IsNullOrEmpty(refPath))
        {
            // Learning in the reference model itself is fine: its own views are read and nothing is opened.
            var self = string.Equals(doc.Title, refPath, StringComparison.OrdinalIgnoreCase) || string.Equals(doc.PathName, refPath, StringComparison.OrdinalIgnoreCase);
            var opened = false;
            string? why = null;
            var reference = self ? doc : OpenReference(app, doc, refPath!, allWorksets: true, out opened, out why);
            if (reference is null) return ToolResult.Error($"Could not open the reference model {refPath}: {why}.");
            try
            {
                refTitle = reference.Title;
                refKey = Checks.ModelKey(reference);
                fullPath = string.IsNullOrEmpty(reference.PathName) ? refPath! : reference.PathName;
                store = Folder(name ?? refTitle);
                var (views, said) = ReferenceViews(reference, args);
                asked = said;
                if (views.Count == 0) return ToolResult.Error($"No views on sheets in {said} of {refTitle}.");
                if (views.Count > MaxViews) left = $"{views.Count - MaxViews} more view(s): learn again with add=true and the rest";
                views = PickPerKind(views.Take(MaxViews * 3).ToList()).Take(MaxViews).ToList();
                var sheetsDone = new Dictionary<long, string>();
                foreach (var v in views)
                {
                    CancelPoint.ThrowIfRequested();
                    try
                    {
                        var look = ReadLook(reference, v);
                        look.Image = ExportTo(reference, v.Id, store, $"view-{v.Id.Value}") ?? "";
                        if (SheetOf(reference, v) is { } sheet)
                        {
                            if (!sheetsDone.TryGetValue(sheet.Id.Value, out var img))
                                sheetsDone[sheet.Id.Value] = img = ExportTo(reference, sheet.Id, store, $"sheet-{sheet.Id.Value}") ?? "";
                            look.SheetImage = img;
                        }
                        looks.Add(look);
                        facts.Add(DrawingStandardTool.Read(reference, v, null));
                        foreach (var m in MaterialsIn(reference, v)) materials[m.Key] = m.Value;
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { /* a view Revit can't read is left out */ }
                }
                foreach (var s in ObjectStyles(reference)) styles[s.Key] = s.Value;
            }
            finally { if (opened) reference.Close(false); }
        }

        var pages = new List<DrawingFormat.PageRef>();
        if (!string.IsNullOrEmpty(pdfFolder))
        {
            foreach (var file in Directory.GetFiles(pdfFolder, "*.pdf").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(MaxPages))
            {
                CancelPoint.ThrowIfRequested();
                var number = DrawingFormat.DrawingNumber(file);
                var image = PdfPicture(file, store, "page-" + Path.GetFileNameWithoutExtension(file));
                if (image is not null) pages.Add(new DrawingFormat.PageRef { File = file, Number = number, Image = image });
            }
            if (pages.Count == 0 && looks.Count == 0) return ToolResult.Error($"No PDF in {pdfFolder} could be read.");
        }
        if (looks.Count == 0 && pages.Count == 0) return ToolResult.Error($"Nothing could be read in {asked}.");

        var key = !string.IsNullOrEmpty(name) ? name! : refTitle.Length > 0 ? refTitle : new DirectoryInfo(pdfFolder!).Name;
        DrawingStandard.Standard? saved = null;
        DrawingStandard.Change(a =>
        {
            var add = args.OptBool("add");
            if (!a.TryGetValue(key, out var s)) a[key] = s = new DrawingStandard.Standard { Name = key };
            if (!add || s.Format is null) s.Format = new DrawingFormat.Reference { Copied = s.Format?.Copied ?? [] };
            var f = s.Format;
            if (fullPath.Length > 0) { f.Path = fullPath; f.Model = refTitle; }
            f.Learned = Checks.Now;
            f.From = string.Join("; ", new[] { add ? f.From : "", asked.Length > 0 ? $"{asked} of {refTitle}" : "", pdfFolder ?? "" }.Where(x => x.Length > 0));
            DrawingFormat.Learn(f, looks);
            foreach (var st in styles) f.ObjectStyles[st.Key] = st.Value;
            foreach (var m in materials) f.Materials[m.Key] = m.Value;
            if (pages.Count > 0)
            {
                f.Pages.RemoveAll(p => pages.Any(n => string.Equals(n.File, p.File, StringComparison.OrdinalIgnoreCase)));
                f.Pages.AddRange(pages);
            }
            if (facts.Count > 0)
            {
                if (!add) s.Kinds.Clear();
                DrawingStandard.Learn(s, facts, refKey);
                s.From = f.From;
                s.Learned = f.Learned;
            }
            foreach (var other in a.Values) if (other != s) other.Models.RemoveAll(m => string.Equals(m, model, StringComparison.OrdinalIgnoreCase));
            if (!s.Models.Contains(model, StringComparer.OrdinalIgnoreCase)) s.Models.Add(model);
            if (args.OptBool("for_all_projects"))
                foreach (var other in a.Values) other.Default = other == s;
            saved = s;
        });
        return ToolResult.Ok(new
        {
            format = key,
            learned_from = new[] { looks.Count > 0 ? $"{looks.Count} view(s) in {asked} of {refTitle}" : null, pages.Count > 0 ? $"{pages.Count} issued page(s) in {pdfFolder}" : null }.Where(x => x is not null),
            not_read_yet = left.Length > 0 ? left : null,
            for_all_projects = saved!.Default,
            look = DrawingFormat.Summary(saved.Format!),
            next = "Say in a few lines what the reference does per kind of view (colours, filters, templates, view titles). Then apply it to the views the user named (action=apply) and check each (action=check), looking at every picture pair.",
        });
    }

    /// <summary>The reference model's views asked for, else every view on its sheets; sheets stand for their views.</summary>
    private static (List<View> Views, string Asked) ReferenceViews(Document reference, ToolArgs args)
    {
        if (new[] { "view_ids", "sheet_numbers", "sheet_set", "name_contains" }.Any(args.Has)) return DrawingStandardTool.Views(reference, args);
        var views = new List<View>();
        var seen = new HashSet<long>();
        foreach (var sheet in new FilteredElementCollector(reference).OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
                     .Where(s => !s.IsPlaceholder).OrderBy(s => s.SheetNumber, StringComparer.OrdinalIgnoreCase))
            foreach (var id in sheet.GetAllPlacedViews())
                if (reference.GetElement(id) is View v && !v.IsTemplate && DrawingStandardTool.Kind(v).Length > 0 && seen.Add(id.Value)) views.Add(v);
        return (views, "all sheets");
    }

    /// <summary>Views spread over the kinds (a set of 60 sections and 4 plans still teaches the plans), in their order.</summary>
    private static IEnumerable<View> PickPerKind(List<View> views)
    {
        var perKind = views.GroupBy(DrawingStandardTool.Kind).ToDictionary(g => g.Key, g => g.Take(DrawingFormat.MaxLooksPerKind).Select(v => v.Id.Value).ToHashSet());
        return views.Where(v => perKind[DrawingStandardTool.Kind(v)].Contains(v.Id.Value));
    }

    // ---- apply ---------------------------------------------------------------------------------------------------------

    private static ToolResult Apply(UIApplication app, Document doc, string model, ToolArgs args, string? name)
    {
        var all = DrawingStandard.Load();
        if (DrawingStandard.For(all, model, name) is not { Format: { } format } standard) return ToolResult.Error(None(all, name));
        if (format.Path.Length == 0) return ToolResult.Error($"The format '{standard.Name}' was learned from PDFs only, so there is no model to copy colours and templates from. Learn it again with reference_path (the reference project's .rvt).");
        var (views, asked) = DrawingStandardTool.Views(doc, args);
        if (views.Count == 0) return ToolResult.Error($"No views in {asked}.");
        var later = views.Count > MaxViews ? $"{views.Count - MaxViews} more view(s): apply again with the rest" : null;
        views = views.Take(MaxViews).ToList();

        var reference = OpenReference(app, doc, args.OptString("reference_path") is { Length: > 0 } p ? p : format.Path, allWorksets: false, out var opened, out var why);
        if (reference is null) return ToolResult.Error($"Could not open the reference model {format.Path}: {why}. Open it in Revit, or give reference_path where it is now.");
        var map = args.Has("filter_map")
            ? args.Raw["filter_map"].EnumerateObject().ToDictionary(o => o.Name, o => o.Value.GetString() ?? "", StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var done = new List<object>();
        var problems = new List<object>();
        var copiedTemplates = new List<string>();
        object? styles = null, materials = null;
        try
        {
            var patterns = new PatternMap(reference, doc);
            using var t = RevitHelpers.StartTransaction(doc, "Match drawing format");
            if (args.OptBool("object_styles", true)) styles = ApplyObjectStyles(reference, doc, patterns);
            if (args.OptBool("materials", true)) materials = ApplyMaterials(reference, doc, format, patterns);
            foreach (var view in views)
            {
                CancelPoint.ThrowIfRequested();
                var target = ReadLook(doc, view);
                var pair = DrawingFormat.Pair(target, format);
                if (pair is null) { problems.Add(new { view = view.Name, view_id = view.Id.Value, reason = $"the reference has no {target.Kind} views; learn one (add=true) or leave it" }); continue; }
                if (reference.GetElement(new ElementId(pair.Id)) is not View refView || refView.IsTemplate)
                { problems.Add(new { view = view.Name, view_id = view.Id.Value, reason = $"the reference view '{pair.Name}' is no longer in {reference.Title}; learn again" }); continue; }
                using var sub = new SubTransaction(doc);
                sub.Start();
                try
                {
                    var changes = ApplyLook(doc, view, reference, refView, patterns, map, args, model, format, copiedTemplates);
                    sub.Commit();
                    done.Add(new { view = view.Name, view_id = view.Id.Value, like = pair.Name, changes });
                }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException or ArgumentException)
                {
                    sub.RollBack();
                    problems.Add(new { view = view.Name, view_id = view.Id.Value, reason = ex.Message.Trim() });
                }
            }
            if (done.Count == 0 && styles is null && materials is null) { t.RollBack(); return ToolResult.Error("Nothing was changed: " + System.Text.Json.JsonSerializer.Serialize(problems)); }
            t.Commit();
        }
        finally { if (opened) reference.Close(false); }

        if (copiedTemplates.Count > 0)
            DrawingStandard.Change(a =>
            {
                if (a.TryGetValue(standard.Name, out var s) && s.Format is { } f)
                    foreach (var c in copiedTemplates) if (!f.Copied.Contains(model + "|" + c, StringComparer.OrdinalIgnoreCase)) f.Copied.Add(model + "|" + c);
            });
        return ToolResult.Ok(new
        {
            format = standard.Name,
            views_changed = done.Count,
            views = done,
            not_changed = problems,
            object_styles = styles,
            materials,
            not_done_yet = later,
            next = "Now match_drawing_format action=check on the same views and look at every picture pair; fix what differs (a filter that catches nothing here needs this project's own filter, mapped with filter_map) before saying the drawings are done.",
        });
    }

    private static List<string> ApplyLook(Document doc, View view, Document reference, View refView, PatternMap patterns, Dictionary<string, string> map,
        ToolArgs args, string model, DrawingFormat.Reference format, List<string> copiedTemplates)
    {
        var changes = new List<string>();
        if (refView.ViewTemplateId != ElementId.InvalidElementId && reference.GetElement(refView.ViewTemplateId) is View refTemplate)
        {
            var template = EnsureTemplate(doc, reference, refTemplate, model, format, copiedTemplates, changes);
            if (view.ViewTemplateId != template.Id) { view.ViewTemplateId = template.Id; changes.Add($"view template '{template.Name}'"); }
        }
        else
        {
            if (view.ViewTemplateId != ElementId.InvalidElementId)
            {
                changes.Add($"view template '{doc.GetElement(view.ViewTemplateId)?.Name}' taken off (the reference view has none)");
                view.ViewTemplateId = ElementId.InvalidElementId;
            }
            if (view.DetailLevel != refView.DetailLevel)
            {
                try { view.DetailLevel = refView.DetailLevel; changes.Add($"detail level {refView.DetailLevel}"); }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            }
            // Filters and their colours, by name; the reference's filter is copied in when this model has none of that name.
            foreach (var refId in refView.GetFilters())
            {
                if (reference.GetElement(refId) is not FilterElement refFilter) continue;
                var filter = FilterNamed(doc, refFilter.Name) ?? CopyIn(reference, refId, doc) as FilterElement;
                if (filter is null) { changes.Add($"filter '{refFilter.Name}' could not be copied"); continue; }
                if (!view.IsFilterApplied(filter.Id)) view.AddFilter(filter.Id);
                view.SetFilterVisibility(filter.Id, refView.GetFilterVisibility(refId));
                view.SetFilterOverrides(filter.Id, patterns.Translate(refView.GetFilterOverrides(refId)));
                changes.Add($"filter '{filter.Name}'");
                if (map.TryGetValue(refFilter.Name, out var mine) && FilterNamed(doc, mine) is { } own)
                {
                    if (!view.IsFilterApplied(own.Id)) view.AddFilter(own.Id);
                    view.SetFilterVisibility(own.Id, refView.GetFilterVisibility(refId));
                    view.SetFilterOverrides(own.Id, patterns.Translate(refView.GetFilterOverrides(refId)));
                    changes.Add($"filter '{own.Name}' coloured like '{refFilter.Name}'");
                }
            }
            // Category colours and what is hidden, category by category of the same name.
            var cats = 0;
            foreach (Category refCat in reference.Settings.Categories)
            {
                if (refCat.CategoryType != CategoryType.Model) continue;
                var cat = CategoryNamed(doc, refCat.Name);
                if (cat is null) continue;
                try
                {
                    if (view.CanCategoryBeHidden(cat.Id) && refView.CanCategoryBeHidden(refCat.Id) && view.GetCategoryHidden(cat.Id) != refView.GetCategoryHidden(refCat.Id))
                    { view.SetCategoryHidden(cat.Id, refView.GetCategoryHidden(refCat.Id)); cats++; }
                    if (view.IsCategoryOverridable(cat.Id))
                    {
                        var want = patterns.Translate(refView.GetCategoryOverrides(refCat.Id));
                        if (Describe(doc, view.GetCategoryOverrides(cat.Id)) != Describe(doc, want)) { view.SetCategoryOverrides(cat.Id, want); cats++; }
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            }
            if (cats > 0) changes.Add($"{cats} category colour(s) or visibility");
            if (view.CropBoxVisible != refView.CropBoxVisible) { view.CropBoxVisible = refView.CropBoxVisible; changes.Add(refView.CropBoxVisible ? "crop frame shown" : "crop frame hidden"); }
        }
        if (args.OptBool("set_scale") && view.Scale != refView.Scale && view.ViewTemplateId == ElementId.InvalidElementId)
        {
            try { view.Scale = refView.Scale; changes.Add($"scale 1:{refView.Scale}"); } catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        }

        // The view title on the sheet and, when asked, the title block.
        var refPort = PortOf(reference, refView);
        var port = PortOf(doc, view);
        if (refPort is not null && port is not null && reference.GetElement(refPort.GetTypeId()) is ElementType refType)
        {
            var type = TypeNamed(doc, refType) ?? CopyIn(reference, refType.Id, doc) as ElementType;
            if (type is not null && port.GetTypeId() != type.Id) { port.ChangeTypeId(type.Id); changes.Add($"view title '{type.Name}'"); }
        }
        if (args.OptBool("title_block") && SheetOf(reference, refView) is { } refSheet && SheetOf(doc, view) is { } sheet
            && TitleBlockOn(reference, refSheet) is { } refBlock && TitleBlockOn(doc, sheet) is { } block && reference.GetElement(refBlock.GetTypeId()) is FamilySymbol refSymbol)
        {
            var symbol = TypeNamed(doc, refSymbol) as FamilySymbol ?? CopyIn(reference, refSymbol.Id, doc) as FamilySymbol;
            if (symbol is not null && block.GetTypeId() != symbol.Id) { block.ChangeTypeId(symbol.Id); changes.Add($"title block '{symbol.FamilyName}: {symbol.Name}'"); }
        }

        if (args.OptBool("annotation", true)) changes.AddRange(ApplyAnnotationTypes(doc, view, reference, refView));
        if (changes.Count == 0) changes.Add("already like the reference");
        return changes;
    }

    /// <summary>
    /// The reference's template in this model: the one copied before, else a copy (a same-named template of this model's own is
    /// kept, renamed "… (before format)", and its views move to the copy).
    /// </summary>
    private static View EnsureTemplate(Document doc, Document reference, View refTemplate, string model, DrawingFormat.Reference format, List<string> copied, List<string> changes)
    {
        var existing = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
            .FirstOrDefault(v => v.IsTemplate && string.Equals(v.Name, refTemplate.Name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && (format.Copied.Contains(model + "|" + refTemplate.Name, StringComparer.OrdinalIgnoreCase) || copied.Contains(refTemplate.Name, StringComparer.OrdinalIgnoreCase)))
            return existing;
        if (existing is not null)
        {
            var old = existing.Name + " (before format)";
            for (var i = 2; new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Any(v => v.IsTemplate && v.Name == old); i++) old = $"{existing.Name} (before format {i})";
            existing.Name = old;
            changes.Add($"this model's own template '{refTemplate.Name}' kept as '{old}'");
        }
        var copy = CopyIn(reference, refTemplate.Id, doc) as View ?? throw new InvalidOperationException($"Revit did not copy the view template '{refTemplate.Name}'.");
        if (copy.Name != refTemplate.Name) try { copy.Name = refTemplate.Name; } catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        if (existing is not null)
            foreach (var v in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate && v.ViewTemplateId == existing.Id).ToList())
                v.ViewTemplateId = copy.Id;
        copied.Add(refTemplate.Name);
        changes.Add($"view template '{refTemplate.Name}' copied from {reference.Title}");
        return copy;
    }

    /// <summary>Dimensions, text notes and tags in the view take the types the reference view uses most, copied across when missing.</summary>
    private static List<string> ApplyAnnotationTypes(Document doc, View view, Document reference, View refView)
    {
        var changes = new List<string>();
        ElementType? Most(Type cls, Func<Element, bool>? also = null)
        {
            var top = new FilteredElementCollector(reference, refView.Id).OfClass(cls).Where(e => also?.Invoke(e) ?? true)
                .GroupBy(e => e.GetTypeId()).OrderByDescending(g => g.Count()).FirstOrDefault();
            return top is null ? null : reference.GetElement(top.Key) as ElementType;
        }
        void Change(string what, Type cls, Func<Element, bool>? also = null)
        {
            if (Most(cls, also) is not { } refType) return;
            var type = TypeNamed(doc, refType) ?? CopyIn(reference, refType.Id, doc) as ElementType;
            if (type is null) return;
            var n = 0;
            foreach (var e in new FilteredElementCollector(doc, view.Id).OfClass(cls).Where(e => (also?.Invoke(e) ?? true) && e.GetTypeId() != type.Id).ToList())
            {
                // Only the same family of type: a linear dimension never becomes an angular one.
                if (doc.GetElement(e.GetTypeId()) is ElementType have && have.GetType() != type.GetType()) continue;
                if (e is Dimension d && doc.GetElement(d.GetTypeId()) is DimensionType dt && type is DimensionType want && dt.StyleType != want.StyleType) continue;
                try { e.ChangeTypeId(type.Id); n++; } catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            }
            if (n > 0) changes.Add($"{n} {what} to '{type.Name}'");
        }
        Change("text note(s)", typeof(TextNote));
        Change("dimension(s)", typeof(Dimension), e => e is not SpotDimension);
        // Tags: per category, the reference's tag family type of the same category.
        foreach (var group in new FilteredElementCollector(reference, refView.Id).OfClass(typeof(IndependentTag)).GroupBy(e => e.Category?.Name ?? ""))
        {
            if (group.Key.Length == 0) continue;
            var refType = reference.GetElement(group.GroupBy(e => e.GetTypeId()).OrderByDescending(g => g.Count()).First().Key) as ElementType;
            if (refType is null) continue;
            var type = TypeNamed(doc, refType) ?? CopyIn(reference, refType.Id, doc) as ElementType;
            if (type is null) continue;
            var n = 0;
            foreach (var tag in new FilteredElementCollector(doc, view.Id).OfClass(typeof(IndependentTag)).Where(e => e.Category?.Name == group.Key && e.GetTypeId() != type.Id).ToList())
                try { tag.ChangeTypeId(type.Id); n++; } catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            if (n > 0) changes.Add($"{n} {group.Key} to '{type.Name}'");
        }
        return changes;
    }

    private static object ApplyObjectStyles(Document reference, Document doc, PatternMap patterns)
    {
        var changed = new List<string>();
        foreach (Category refCat in reference.Settings.Categories)
        {
            if (refCat.CategoryType is not (CategoryType.Model or CategoryType.Annotation)) continue;
            var cat = CategoryNamed(doc, refCat.Name);
            if (cat is null) continue;
            var before = Style(doc, cat);
            try
            {
                foreach (var kind in new[] { GraphicsStyleType.Projection, GraphicsStyleType.Cut })
                    if (refCat.GetLineWeight(kind) is int w && cat.GetLineWeight(kind) is int have && have != w) cat.SetLineWeight(w, kind);
                if (refCat.LineColor.IsValid && !Same(cat.LineColor, refCat.LineColor)) cat.LineColor = refCat.LineColor;
                var pattern = patterns.Line(refCat.GetLinePatternId(GraphicsStyleType.Projection));
                if (pattern != ElementId.InvalidElementId && cat.GetLinePatternId(GraphicsStyleType.Projection) != pattern) cat.SetLinePatternId(pattern, GraphicsStyleType.Projection);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            if (Style(doc, cat) != before) changed.Add(cat.Name);
        }
        return new { categories_changed = changed.Count, categories = changed.Take(30) };
    }

    private static object ApplyMaterials(Document reference, Document doc, DrawingFormat.Reference format, PatternMap patterns)
    {
        var changed = new List<string>();
        var mine = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var refMat in new FilteredElementCollector(reference).OfClass(typeof(Material)).Cast<Material>())
        {
            if (!format.Materials.ContainsKey(refMat.Name) || !mine.TryGetValue(refMat.Name, out var mat)) continue;
            var before = MaterialLook(doc, mat);
            try
            {
                mat.CutForegroundPatternId = patterns.Fill(refMat.CutForegroundPatternId);
                mat.CutForegroundPatternColor = refMat.CutForegroundPatternColor;
                mat.CutBackgroundPatternId = patterns.Fill(refMat.CutBackgroundPatternId);
                mat.CutBackgroundPatternColor = refMat.CutBackgroundPatternColor;
                mat.SurfaceForegroundPatternId = patterns.Fill(refMat.SurfaceForegroundPatternId);
                mat.SurfaceForegroundPatternColor = refMat.SurfaceForegroundPatternColor;
                mat.SurfaceBackgroundPatternId = patterns.Fill(refMat.SurfaceBackgroundPatternId);
                mat.SurfaceBackgroundPatternColor = refMat.SurfaceBackgroundPatternColor;
                mat.Color = refMat.Color;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            if (MaterialLook(doc, mat) != before) changed.Add(mat.Name);
        }
        var unmatched = format.Materials.Keys.Where(k => !mine.ContainsKey(k)).Take(20).ToList();
        return new
        {
            changed,
            reference_materials_not_in_this_model = unmatched.Count > 0 ? unmatched : null,
            note = unmatched.Count > 0 ? "This model's own materials for those (other names) keep their look: give them the reference's patterns with set_material, or colour them with a filter." : null,
        };
    }

    // ---- check ---------------------------------------------------------------------------------------------------------

    private static ToolResult Check(Document doc, string model, ToolArgs args, string? name)
    {
        var all = DrawingStandard.Load();
        if (DrawingStandard.For(all, model, name) is not { Format: { } format } standard) return ToolResult.Error(None(all, name));
        var (views, asked) = DrawingStandardTool.Views(doc, args);
        if (views.Count == 0) return ToolResult.Error($"No views in {asked}.");
        var left = Math.Max(0, views.Count - MaxViews);
        views = views.Take(MaxViews).ToList();
        var onSheet = args.OptBool("on_sheet", true);

        var styleIssues = DrawingFormat.CompareStyles(ObjectStyles(doc), format);
        var results = new List<(View View, DrawingFormat.ViewLook? Pair, DrawingFormat.PageRef? Page, List<DrawingStandard.Issue> Issues)>();
        foreach (var v in views)
        {
            CancelPoint.ThrowIfRequested();
            DrawingFormat.ViewLook look;
            try { look = ReadLook(doc, v); }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex) { results.Add((v, null, null, [new(ex.Message.Trim(), "")])); continue; }
            var pair = DrawingFormat.Pair(look, format);
            var page = look.Sheet.Length > 0 ? DrawingFormat.PairPage(look.Sheet, format.Pages) : null;
            var issues = pair is null ? [] : DrawingFormat.Compare(look, pair, FilterHits(doc, v));
            if (pair is null && page is null) issues.Add(new($"The reference has no {look.Kind} view or issued page to compare with.", "Learn one (add=true), or compare by eye with the user's example."));
            if (standard.Kinds.Count > 0)
            {
                try { issues.AddRange(DrawingStandard.Check(DrawingStandardTool.Read(doc, v, standard), standard).Where(i => !i.What.StartsWith("The standard '", StringComparison.Ordinal))); }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            }
            results.Add((v, pair, page, issues));
        }

        var index = args.OptLong("picture") is { } p ? (int)Math.Max(0, Math.Min(results.Count - 1, p)) : Math.Max(0, results.FindIndex(r => r.Issues.Count > 0));
        byte[]? png = null;
        string picture;
        var shown = results[index];
        var sheet = onSheet ? SheetOf(doc, shown.View) : null;
        var refImage = sheet is not null
            ? shown.Page?.Image is { Length: > 0 } pageImage && File.Exists(pageImage) ? pageImage : shown.Pair?.SheetImage
            : shown.Pair?.Image;
        if (refImage is null or "" || !File.Exists(refImage)) refImage = shown.Pair?.Image is { Length: > 0 } vi && File.Exists(vi) ? vi : null;
        var mineBytes = Export(doc, sheet?.Id ?? shown.View.Id, 1400);
        if (mineBytes is not null && refImage is not null)
        {
            var refLabel = shown.Page is not null && refImage == shown.Page.Image ? $"Reference: {Path.GetFileNameWithoutExtension(shown.Page.File)}" : $"Reference ({format.Model}): {shown.Pair?.Name}";
            png = SideBySide(mineBytes, sheet is not null ? $"This project: {sheet.SheetNumber} {sheet.Name}" : $"This project: {shown.View.Name}", File.ReadAllBytes(refImage), refLabel);
            picture = $"Picture {index}: left this project's {(sheet is not null ? "sheet" : "view")}, right the reference. Compare colours, line weights, view titles, annotation density and layout; each difference you see is not done.";
        }
        else picture = mineBytes is null ? "Revit could not export this view's picture; use capture_view_image." : "No reference picture for this view; compare with capture_view_image of the reference.";

        var text = System.Text.Json.JsonSerializer.Serialize(new
        {
            format = standard.Name,
            checked_views = results.Count,
            matching = results.Count(r => r.Issues.Count == 0),
            not_checked_yet = left > 0 ? $"{left} more view(s): check again with the rest" : null,
            object_styles = styleIssues.Count == 0 ? null : styleIssues.Take(15).Select(i => i.What),
            views = results.Select((r, i) => new
            {
                index = i,
                view = r.View.Name,
                view_id = r.View.Id.Value,
                like = r.Pair?.Name,
                issued_page = r.Page is null ? null : Path.GetFileName(r.Page.File),
                matches = r.Issues.Count == 0,
                differs = r.Issues.Select(x => new { what = x.What, fix = x.Fix }),
            }),
            picture,
            next = results.Count > 1 ? "Look at every view's picture (picture=<index>) before saying the drawings are done; a view whose list is empty can still look different." : null,
        });
        return new ToolResult(text, PngImage: png);
    }

    /// <summary>How many elements each filter on the view catches there (the elements it would colour).</summary>
    private static Dictionary<string, int> FilterHits(Document doc, View view)
    {
        var hits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in view.GetFilters())
        {
            try
            {
                switch (doc.GetElement(id))
                {
                    case ParameterFilterElement p:
                        var cats = new ElementMulticategoryFilter(p.GetCategories());
                        var rule = p.GetElementFilter();
                        var collector = new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType().WherePasses(cats);
                        hits[p.Name] = (rule is null ? collector : collector.WherePasses(rule)).GetElementCount();
                        break;
                    case SelectionFilterElement s:
                        hits[s.Name] = s.GetElementIds().Count;
                        break;
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        }
        return hits;
    }

    // ---- reading a view's look -----------------------------------------------------------------------------------------

    internal static DrawingFormat.ViewLook ReadLook(Document doc, View view)
    {
        var look = new DrawingFormat.ViewLook
        {
            Id = view.Id.Value,
            Name = view.Name,
            Kind = DrawingStandardTool.Kind(view),
            Scale = view.Scale,
            Template = view.ViewTemplateId != ElementId.InvalidElementId ? doc.GetElement(view.ViewTemplateId)?.Name ?? "" : "",
            DetailLevel = view.DetailLevel.ToString(),
            PhaseFilter = view.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER)?.AsValueString() ?? "",
            CropShown = view.CropBoxActive && view.CropBoxVisible,
        };
        try { look.TemporaryHide = view.IsTemporaryHideIsolateActive(); } catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        foreach (var id in view.GetFilters())
            if (doc.GetElement(id) is FilterElement f)
                look.Filters.Add(new DrawingFormat.FilterLook { Name = f.Name, Visible = view.GetFilterVisibility(id), Over = Describe(doc, view.GetFilterOverrides(id)) });
        foreach (Category cat in doc.Settings.Categories)
        {
            if (cat.CategoryType != CategoryType.Model) continue;
            try
            {
                if (view.CanCategoryBeHidden(cat.Id) && view.GetCategoryHidden(cat.Id) && HasElements(doc, cat)) look.Hidden.Add(cat.Name);
                if (view.IsCategoryOverridable(cat.Id) && Describe(doc, view.GetCategoryOverrides(cat.Id)) is { Length: > 0 } over) look.Categories[cat.Name] = over;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        }
        if (SheetOf(doc, view) is { } sheet)
        {
            look.Sheet = sheet.SheetNumber;
            if (PortOf(doc, view) is { } port) look.ViewportType = doc.GetElement(port.GetTypeId())?.Name ?? "";
            if (TitleBlockOn(doc, sheet) is { } block) look.TitleBlock = DrawingStandardTool.TypeName(doc.GetElement(block.GetTypeId()));
        }
        return look;
    }

    private static readonly Dictionary<(string, long), bool> HasCache = new();

    /// <summary>Whether the model has elements of the category (a hidden category with none is not worth naming).</summary>
    private static bool HasElements(Document doc, Category cat)
    {
        var key = (doc.PathName + "|" + doc.Title, cat.Id.Value);
        lock (HasCache)
        {
            if (HasCache.TryGetValue(key, out var has)) return has;
            if (HasCache.Count > 5000) HasCache.Clear();
            has = new FilteredElementCollector(doc).OfCategoryId(cat.Id).WhereElementIsNotElementType().FirstElementId() != ElementId.InvalidElementId;
            HasCache[key] = has;
            return has;
        }
    }

    /// <summary>Overrides in words with pattern names, so the same look reads the same in two models.</summary>
    internal static string Describe(Document doc, OverrideGraphicSettings o)
    {
        string C(Color c) => c.IsValid ? $"{c.Red}.{c.Green}.{c.Blue}" : "";
        string P(ElementId id) => id == ElementId.InvalidElementId ? "" : doc.GetElement(id)?.Name ?? (id == LinePatternElement.GetSolidPatternId() ? "Solid" : "");
        string Fill(ElementId id, Color c, bool visible) => !visible ? "off" : string.Join(" ", new[] { P(id), C(c) }.Where(x => x.Length > 0));
        string Line(ElementId pattern, Color c, int weight) => string.Join(" ", new[] { P(pattern), C(c), weight > 0 ? "w" + weight : "" }.Where(x => x.Length > 0));
        return DrawingFormat.Describe(new[]
        {
            ("lines", Line(o.ProjectionLinePatternId, o.ProjectionLineColor, o.ProjectionLineWeight)),
            ("cut lines", Line(o.CutLinePatternId, o.CutLineColor, o.CutLineWeight)),
            ("surface", Fill(o.SurfaceForegroundPatternId, o.SurfaceForegroundPatternColor, o.IsSurfaceForegroundPatternVisible)),
            ("surface back", Fill(o.SurfaceBackgroundPatternId, o.SurfaceBackgroundPatternColor, o.IsSurfaceBackgroundPatternVisible)),
            ("cut", Fill(o.CutForegroundPatternId, o.CutForegroundPatternColor, o.IsCutForegroundPatternVisible)),
            ("cut back", Fill(o.CutBackgroundPatternId, o.CutBackgroundPatternColor, o.IsCutBackgroundPatternVisible)),
            ("transparency", o.Transparency > 0 ? o.Transparency.ToString(CultureInfo.InvariantCulture) : ""),
            ("halftone", o.Halftone ? "on" : ""),
        });
    }

    private static Dictionary<string, string> ObjectStyles(Document doc)
    {
        var styles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Category cat in doc.Settings.Categories)
            if (cat.CategoryType is CategoryType.Model or CategoryType.Annotation)
                try { styles[cat.Name] = Style(doc, cat); } catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        return styles;
    }

    private static string Style(Document doc, Category cat)
    {
        var c = cat.LineColor;
        var pattern = cat.GetLinePatternId(GraphicsStyleType.Projection);
        return $"proj {cat.GetLineWeight(GraphicsStyleType.Projection)?.ToString(CultureInfo.InvariantCulture) ?? "-"}, cut {cat.GetLineWeight(GraphicsStyleType.Cut)?.ToString(CultureInfo.InvariantCulture) ?? "-"}, " +
               $"colour {(c.IsValid ? $"{c.Red}.{c.Green}.{c.Blue}" : "-")}, pattern {(pattern == LinePatternElement.GetSolidPatternId() ? "Solid" : doc.GetElement(pattern)?.Name ?? "-")}";
    }

    private static Dictionary<string, string> MaterialsIn(Document doc, View view)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<long>();
        foreach (var e in new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType().Take(3000))
        {
            if (e.Category?.CategoryType != CategoryType.Model) continue;
            ICollection<ElementId> ids;
            try { ids = e.GetMaterialIds(false); } catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
            foreach (var id in ids)
                if (seen.Add(id.Value) && doc.GetElement(id) is Material m) found[m.Name] = MaterialLook(doc, m);
        }
        return found;
    }

    private static string MaterialLook(Document doc, Material m)
    {
        string C(Color c) => c.IsValid ? $"{c.Red}.{c.Green}.{c.Blue}" : "";
        string P(ElementId id) => doc.GetElement(id)?.Name ?? "";
        return DrawingFormat.Describe(new[]
        {
            ("cut", $"{P(m.CutForegroundPatternId)} {C(m.CutForegroundPatternColor)}".Trim()),
            ("cut back", $"{P(m.CutBackgroundPatternId)} {C(m.CutBackgroundPatternColor)}".Trim()),
            ("surface", $"{P(m.SurfaceForegroundPatternId)} {C(m.SurfaceForegroundPatternColor)}".Trim()),
            ("surface back", $"{P(m.SurfaceBackgroundPatternId)} {C(m.SurfaceBackgroundPatternColor)}".Trim()),
            ("shading", C(m.Color)),
        });
    }

    // ---- small lookups -------------------------------------------------------------------------------------------------

    private static bool Same(Color a, Color b) => a.IsValid == b.IsValid && (!a.IsValid || (a.Red == b.Red && a.Green == b.Green && a.Blue == b.Blue));

    private static FilterElement? FilterNamed(Document doc, string name) =>
        new FilteredElementCollector(doc).OfClass(typeof(FilterElement)).Cast<FilterElement>().FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

    private static Category? CategoryNamed(Document doc, string name)
    {
        foreach (Category c in doc.Settings.Categories) if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) return c;
        return null;
    }

    /// <summary>This model's type of the same class, family and name as the reference's.</summary>
    private static ElementType? TypeNamed(Document doc, ElementType refType) =>
        new FilteredElementCollector(doc).OfClass(refType.GetType()).OfType<ElementType>()
            .FirstOrDefault(t => string.Equals(t.Name, refType.Name, StringComparison.OrdinalIgnoreCase) && string.Equals(t.FamilyName, refType.FamilyName, StringComparison.OrdinalIgnoreCase));

    /// <summary>Copies one element from the reference into this model (this model's types of the same name are used); null on failure.</summary>
    private static Element? CopyIn(Document reference, ElementId id, Document doc)
    {
        try
        {
            var ids = ElementTransformUtils.CopyElements(reference, [id], doc, Transform.Identity, LegendSeeds.CopyOptions());
            var want = reference.GetElement(id)?.GetType();
            return ids.Select(doc.GetElement).FirstOrDefault(e => e is not null && (want is null || want.IsInstanceOfType(e))) ?? ids.Select(doc.GetElement).FirstOrDefault();
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException) { return null; }
    }

    private static ViewSheet? SheetOf(Document doc, View view)
    {
        if (view is ViewSheet s) return s;
        var number = view.get_Parameter(BuiltInParameter.VIEWPORT_SHEET_NUMBER)?.AsString();
        if (string.IsNullOrEmpty(number)) return null;
        return new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().FirstOrDefault(x => x.SheetNumber == number);
    }

    private static Viewport? PortOf(Document doc, View view) =>
        view is ViewSheet ? null : new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>().FirstOrDefault(p => p.ViewId == view.Id);

    private static FamilyInstance? TitleBlockOn(Document doc, ViewSheet sheet) =>
        new FilteredElementCollector(doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().FirstOrDefault();

    /// <summary>The reference model: already open (by path or title), else opened in the background, detached when workshared.</summary>
    private static Document? OpenReference(UIApplication app, Document doc, string pathOrTitle, bool allWorksets, out bool opened, out string? why)
    {
        opened = false;
        why = null;
        var open = app.Application.Documents.Cast<Document>().FirstOrDefault(d => !d.IsFamilyDocument && !d.IsLinked && !d.Equals(doc) && !SketchProMax.Revit.ChangeKeeper.IsKept(d)
            && (string.Equals(d.PathName, pathOrTitle, StringComparison.OrdinalIgnoreCase) || string.Equals(d.Title, pathOrTitle, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileNameWithoutExtension(d.PathName ?? ""), Path.GetFileNameWithoutExtension(pathOrTitle), StringComparison.OrdinalIgnoreCase)));
        if (open is not null) return open;
        if (!File.Exists(pathOrTitle)) { why = "no such file, and no open model of that name"; return null; }
        if (string.Equals(Path.GetFullPath(pathOrTitle), doc.PathName, StringComparison.OrdinalIgnoreCase)) { why = "that is this model"; return null; }
        var options = new OpenOptions { Audit = false };
        try
        {
            var info = BasicFileInfo.Extract(pathOrTitle);
            if (int.TryParse(info.Format, out var year) && int.TryParse(app.Application.VersionNumber, out var revit) && year > revit) { why = $"saved in Revit {year}"; return null; }
            if (info.IsWorkshared)
            {
                options.DetachFromCentralOption = DetachFromCentralOption.DetachAndPreserveWorksets;
                options.SetOpenWorksetsConfiguration(new WorksetConfiguration(allWorksets ? WorksetConfigurationOption.OpenAllWorksets : WorksetConfigurationOption.CloseAllWorksets));
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        try
        {
            var reference = app.Application.OpenDocumentFile(ModelPathUtils.ConvertUserVisiblePathToModelPath(pathOrTitle), options);
            opened = true;
            return reference;
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or IOException or UnauthorizedAccessException)
        {
            why = ex.Message.Trim();
            return null;
        }
    }

    // ---- pictures ------------------------------------------------------------------------------------------------------

    /// <summary>Where a format's pictures are kept on this PC.</summary>
    internal static string Folder(string name)
    {
        var safe = new string((name.Length == 0 ? "format" : name).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SketchProMax", "drawing-formats", safe);
    }

    private static string? ExportTo(Document doc, ElementId id, string folder, string fileName)
    {
        if (Export(doc, id, 1400) is not { } png) return null;
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, fileName + ".png");
            File.WriteAllBytes(path, png);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A view or sheet printed to a PNG the way an image export prints it; null when Revit can't.</summary>
    private static byte[]? Export(Document doc, ElementId id, int pixels)
    {
        var dir = Path.Combine(Path.GetTempPath(), "SketchProMax", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var options = new ImageExportOptions
            {
                ExportRange = ExportRange.SetOfViews,
                FilePath = Path.Combine(dir, "view"),
                ZoomType = ZoomFitType.FitToPage,
                PixelSize = pixels,
                HLRandWFViewsFileType = ImageFileType.PNG,
                ShadowViewsFileType = ImageFileType.PNG,
                ImageResolution = ImageResolution.DPI_150,
            };
            options.SetViewsAndSheets([id]);
            doc.ExportImage(options);
            return Directory.GetFiles(dir, "*.png").FirstOrDefault() is { } file ? File.ReadAllBytes(file) : null;
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or IOException or UnauthorizedAccessException) { return null; }
        finally { try { Directory.Delete(dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>The first page of a PDF as a PNG kept in the format's folder; null when it can't be read.</summary>
    private static string? PdfPicture(string pdf, string folder, string fileName)
    {
        try
        {
            var picture = PdfEngine.Run(() =>
            {
                using var d = PdfEngine.Doc.Open(pdf);
                return PdfEngine.Draw(d, 0, 0, 1400, 1400);
            });
            var bitmap = BitmapSource.Create(picture.Width, picture.Height, 96, 96, PixelFormats.Bgr32, null, picture.Pixels, picture.Stride);
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, fileName + ".png");
            File.WriteAllBytes(path, Png(bitmap));
            return path;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    private static byte[] Png(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>Two pictures side by side, each scaled to the same width, with a label over each.</summary>
    internal static byte[] SideBySide(byte[] left, string leftLabel, byte[] right, string rightLabel)
    {
        static BitmapSource Load(byte[] bytes)
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            return image;
        }
        const double Half = 1200, Label = 34;
        var a = Load(left);
        var b = Load(right);
        double ha = a.PixelHeight * Half / Math.Max(1, a.PixelWidth), hb = b.PixelHeight * Half / Math.Max(1, b.PixelWidth);
        var height = Label + Math.Max(ha, hb);
        var visual = new DrawingVisual();
        using (var g = visual.RenderOpen())
        {
            g.DrawRectangle(Brushes.White, null, new Rect(0, 0, Half * 2 + 8, height));
            g.DrawRectangle(Brushes.Gray, null, new Rect(Half, 0, 8, height));
            g.DrawImage(a, new Rect(0, Label, Half, ha));
            g.DrawImage(b, new Rect(Half + 8, Label, Half, hb));
            var face = new Typeface("Segoe UI");
            g.DrawText(new FormattedText(leftLabel, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 18, Brushes.Black, 1.0), new Point(8, 6));
            g.DrawText(new FormattedText(rightLabel, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 18, Brushes.Black, 1.0), new Point(Half + 16, 6));
        }
        var target = new RenderTargetBitmap((int)(Half * 2 + 8), (int)Math.Ceiling(height), 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        return Png(target);
    }

    /// <summary>Fill and line patterns of the reference found in this model by name, created here when missing.</summary>
    private sealed class PatternMap(Document reference, Document doc)
    {
        private readonly Dictionary<long, ElementId> _fills = new(), _lines = new();

        public ElementId Fill(ElementId id)
        {
            if (id == ElementId.InvalidElementId) return id;
            if (_fills.TryGetValue(id.Value, out var have)) return have;
            var found = ElementId.InvalidElementId;
            if (reference.GetElement(id) is FillPatternElement source)
            {
                var pattern = source.GetFillPattern();
                var mine = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                    .FirstOrDefault(f => f.GetFillPattern() is { } p && p.Target == pattern.Target && (pattern.IsSolidFill ? p.IsSolidFill : string.Equals(f.Name, source.Name, StringComparison.OrdinalIgnoreCase)));
                try { found = mine?.Id ?? FillPatternElement.Create(doc, pattern).Id; } catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            }
            return _fills[id.Value] = found;
        }

        public ElementId Line(ElementId id)
        {
            if (id == ElementId.InvalidElementId || id == LinePatternElement.GetSolidPatternId()) return id;
            if (_lines.TryGetValue(id.Value, out var have)) return have;
            var found = ElementId.InvalidElementId;
            if (reference.GetElement(id) is LinePatternElement source)
            {
                var mine = LinePatternElement.GetLinePatternElementByName(doc, source.Name);
                try { found = mine?.Id ?? LinePatternElement.Create(doc, source.GetLinePattern()).Id; } catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            }
            return _lines[id.Value] = found;
        }

        /// <summary>The reference's overrides with this model's pattern ids.</summary>
        public OverrideGraphicSettings Translate(OverrideGraphicSettings o)
        {
            var t = new OverrideGraphicSettings();
            if (o.ProjectionLineColor.IsValid) t.SetProjectionLineColor(o.ProjectionLineColor);
            if (o.ProjectionLineWeight > 0) t.SetProjectionLineWeight(o.ProjectionLineWeight);
            if (Line(o.ProjectionLinePatternId) is { } plp && plp != ElementId.InvalidElementId) t.SetProjectionLinePatternId(plp);
            if (o.CutLineColor.IsValid) t.SetCutLineColor(o.CutLineColor);
            if (o.CutLineWeight > 0) t.SetCutLineWeight(o.CutLineWeight);
            if (Line(o.CutLinePatternId) is { } clp && clp != ElementId.InvalidElementId) t.SetCutLinePatternId(clp);
            if (o.SurfaceForegroundPatternColor.IsValid) t.SetSurfaceForegroundPatternColor(o.SurfaceForegroundPatternColor);
            if (Fill(o.SurfaceForegroundPatternId) is { } sfp && sfp != ElementId.InvalidElementId) t.SetSurfaceForegroundPatternId(sfp);
            t.SetSurfaceForegroundPatternVisible(o.IsSurfaceForegroundPatternVisible);
            if (o.SurfaceBackgroundPatternColor.IsValid) t.SetSurfaceBackgroundPatternColor(o.SurfaceBackgroundPatternColor);
            if (Fill(o.SurfaceBackgroundPatternId) is { } sbp && sbp != ElementId.InvalidElementId) t.SetSurfaceBackgroundPatternId(sbp);
            t.SetSurfaceBackgroundPatternVisible(o.IsSurfaceBackgroundPatternVisible);
            if (o.CutForegroundPatternColor.IsValid) t.SetCutForegroundPatternColor(o.CutForegroundPatternColor);
            if (Fill(o.CutForegroundPatternId) is { } cfp && cfp != ElementId.InvalidElementId) t.SetCutForegroundPatternId(cfp);
            t.SetCutForegroundPatternVisible(o.IsCutForegroundPatternVisible);
            if (o.CutBackgroundPatternColor.IsValid) t.SetCutBackgroundPatternColor(o.CutBackgroundPatternColor);
            if (Fill(o.CutBackgroundPatternId) is { } cbp && cbp != ElementId.InvalidElementId) t.SetCutBackgroundPatternId(cbp);
            t.SetCutBackgroundPatternVisible(o.IsCutBackgroundPatternVisible);
            if (o.Transparency > 0) t.SetSurfaceTransparency(o.Transparency);
            if (o.Halftone) t.SetHalftone(true);
            return t;
        }
    }
}
