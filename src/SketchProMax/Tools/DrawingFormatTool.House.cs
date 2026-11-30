using Autodesk.Revit.DB;
using SketchProMax.Revit;
using Color = Autodesk.Revit.DB.Color;

namespace SketchProMax.Tools;

/// <summary>
/// The built-in office standard (HouseStyle) applied to and checked on this model's views: each part's colour per kind of
/// view through one filter per part ("Sketch ProMax - &lt;part&gt;"), the whole categories' colours, text and dimension
/// styles, detail level and halftone grids, and the water, tidal, earth and seabed hatches made ready (bug 142).
/// </summary>
public sealed partial class DrawingFormatTool
{
    internal const string FilterPrefix = "Sketch ProMax - ";
    private const double MmToFeet = 1.0 / 304.8;

    private static ToolResult HouseApply(Document doc, ToolArgs args)
    {
        var style = HouseStyle.BuiltIn();
        if (style.Roles.Count == 0) return ToolResult.Error("The built-in drawing standard is missing from this install; update Sketch ProMax.");
        var (views, asked) = DrawingStandardTool.Views(doc, args);
        if (views.Count == 0) return ToolResult.Error($"No views in {asked}.");
        var later = views.Count > MaxViews ? $"{views.Count - MaxViews} more view(s): apply again with the rest" : null;
        views = views.Take(MaxViews).ToList();

        var done = new List<object>();
        var problems = new List<object>();
        var templatesTouched = new HashSet<long>();
        using var t = RevitHelpers.StartTransaction(doc, "Apply the drawing standard");
        var textType = EnsureTextType(doc, style);
        var dimType = EnsureDimensionType(doc, style);
        var regions = EnsureRegionTypes(doc, style);
        foreach (var view in views)
        {
            CancelPoint.ThrowIfRequested();
            var kind = HouseStyle.KindFor(DrawingStandardTool.Kind(view));
            if (kind.Length == 0) { problems.Add(new { view = view.Name, reason = "legends, drafting views and schedules keep their own look" }); continue; }
            using var sub = new SubTransaction(doc);
            sub.Start();
            try
            {
                var changes = HouseLook(doc, view, kind, style, textType, dimType, templatesTouched, out var unknown);
                sub.Commit();
                done.Add(new { view = view.Name, view_id = view.Id.Value, changes, parts_not_known = unknown.Count > 0 ? unknown : null });
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException or ArgumentException)
            {
                sub.RollBack();
                problems.Add(new { view = view.Name, view_id = view.Id.Value, reason = ex.Message.Trim() });
            }
        }
        if (done.Count == 0) { t.RollBack(); return ToolResult.Error("Nothing was changed: " + System.Text.Json.JsonSerializer.Serialize(problems)); }
        t.Commit();
        return ToolResult.Ok(new
        {
            standard = style.Name,
            views_changed = done.Count,
            views = done,
            not_changed = problems.Count > 0 ? problems : null,
            text_style = textType?.Name,
            dimension_style = dimType?.Name,
            hatches_ready = regions,
            templates_changed = templatesTouched.Count > 0 ? templatesTouched.Select(id => doc.GetElement(new ElementId(id))?.Name) : null,
            not_done_yet = later,
            next = "Parts the standard didn't know (parts_not_known) keep their look: give them a Mark or Comments the standard knows, or tell the user which part they are. " +
                   "In sections, draw water, tidal zone, earth and seabed with the hatches named in hatches_ready and the tide lines (LAT to MHWS) as in the standard. " +
                   "Then match_drawing_format action=check, and look at every sheet (capture_view_image) before saying the drawings are done.",
        });
    }

    private static List<string> HouseLook(Document doc, View view, string kind, HouseStyle.Style style, TextNoteType? textType, DimensionType? dimType,
        HashSet<long> templatesTouched, out List<string> unknown)
    {
        var changes = new List<string>();
        unknown = [];
        // A view under a template takes its graphics from the template: the template gets them (and so do its other views).
        var target = view.ViewTemplateId != ElementId.InvalidElementId && doc.GetElement(view.ViewTemplateId) is View template ? template : view;
        if (target != view && templatesTouched.Add(target.Id.Value)) changes.Add($"view template '{target.Name}' (its other views change too)");

        if (Enum.TryParse<ViewDetailLevel>(style.DetailLevel, out var level) && target.DetailLevel != level)
        {
            try { target.DetailLevel = level; changes.Add($"detail level {level}"); } catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        }
        if (style.GridsHalftone && Category.GetCategory(doc, BuiltInCategory.OST_Grids) is { } grids && target.IsCategoryOverridable(grids.Id) && !target.GetCategoryOverrides(grids.Id).Halftone)
        {
            var o = target.GetCategoryOverrides(grids.Id);
            o.SetHalftone(true);
            target.SetCategoryOverrides(grids.Id, o);
            changes.Add("grids halftone");
        }

        // Whole categories first: the parts no role names (plain concrete) are coloured by their category.
        if (style.Categories.TryGetValue(kind, out var cats))
            foreach (var c in cats)
                if (CategoryNamed(doc, c.Key) is { } cat && target.IsCategoryOverridable(cat.Id))
                {
                    var want = Paint(doc, new HouseStyle.Look(c.Value, "", null, false));
                    if (Describe(doc, target.GetCategoryOverrides(cat.Id)) != Describe(doc, want)) { target.SetCategoryOverrides(cat.Id, want); changes.Add($"{cat.Name} {c.Value}"); }
                }

        // Parts by role: the elements in the view, named by Mark, Comments, type, family and material.
        var roleCats = style.Roles.SelectMany(r => r.Categories).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(n => CategoryNamed(doc, n)).Where(c => c is not null).Select(c => c!.Id).ToList();
        var found = new Dictionary<HouseStyle.Role, HashSet<string>>();
        var notKnown = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (roleCats.Count > 0)
            foreach (var e in new FilteredElementCollector(doc, view.Id).WherePasses(new ElementMulticategoryFilter(roleCats)).WhereElementIsNotElementType().Take(20000))
            {
                var catName = e.Category?.Name ?? "";
                var role = HouseStyle.RoleOf(style, catName, Names(doc, e));
                if (role is null)
                {
                    if (!cats?.ContainsKey(catName) ?? true) notKnown[catName] = (notKnown.TryGetValue(catName, out var n) ? n : 0) + 1;
                    continue;
                }
                if (!found.TryGetValue(role, out var set)) found[role] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(catName);
            }
        foreach (var role in style.Roles.Where(found.ContainsKey))
        {
            var look = HouseStyle.LookOf(role, kind);
            if (look.IsNothing) continue;
            var filter = EnsureRoleFilter(doc, role, found[role]);
            if (filter is null) { changes.Add($"{role.Name}: no filter could be made from Mark, Comments, type or family name"); continue; }
            if (!target.IsFilterApplied(filter.Id)) target.AddFilter(filter.Id);
            target.SetFilterVisibility(filter.Id, !look.Hidden);
            if (!look.Hidden) target.SetFilterOverrides(filter.Id, Paint(doc, look));
            changes.Add($"{role.Name}: {look}");
        }
        unknown = notKnown.OrderByDescending(n => n.Value).Select(n => $"{n.Value} {n.Key}").ToList();

        // Text and dimensions in the view itself take the standard's styles (titles over 3.5 mm keep theirs).
        if (textType is not null)
        {
            var n = 0;
            foreach (var note in new FilteredElementCollector(doc, view.Id).OfClass(typeof(TextNote)).Cast<TextNote>().Where(x => x.OwnerViewId == view.Id).ToList())
            {
                if (doc.GetElement(note.GetTypeId()) is not TextNoteType have || have.Id == textType.Id) continue;
                var size = (have.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? 0) / MmToFeet;
                if (!HouseStyle.IsBodyText(size) || HouseStyle.IsStandardText(style, have.get_Parameter(BuiltInParameter.TEXT_FONT)?.AsString() ?? "", size)) continue;
                try { note.ChangeTypeId(textType.Id); n++; } catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            }
            if (n > 0) changes.Add($"{n} text note(s) to '{textType.Name}'");
        }
        if (dimType is not null)
        {
            var n = 0;
            foreach (var d in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>().Where(x => x is not SpotDimension && x.OwnerViewId == view.Id).ToList())
            {
                if (doc.GetElement(d.GetTypeId()) is not DimensionType have || have.Id == dimType.Id || have.StyleType != DimensionStyleType.Linear || IsStandardDimension(style, have)) continue;
                try { d.ChangeTypeId(dimType.Id); n++; } catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            }
            if (n > 0) changes.Add($"{n} dimension(s) to '{dimType.Name}'");
        }
        if (changes.Count == 0) changes.Add("already to the standard");
        return changes;
    }

    private static ToolResult HouseCheck(Document doc, ToolArgs args)
    {
        var style = HouseStyle.BuiltIn();
        var (views, asked) = DrawingStandardTool.Views(doc, args);
        if (views.Count == 0) return ToolResult.Error($"No views in {asked}.");
        var left = Math.Max(0, views.Count - MaxViews);
        var results = new List<object>();
        var matching = 0;
        foreach (var view in views.Take(MaxViews))
        {
            CancelPoint.ThrowIfRequested();
            var viewKind = DrawingStandardTool.Kind(view);
            var kind = HouseStyle.KindFor(viewKind);
            if (kind.Length == 0) continue;
            var issues = new List<DrawingStandard.Issue>();
            var fix = $"match_drawing_format action=apply view_ids [{view.Id.Value}]";
            var target = view.ViewTemplateId != ElementId.InvalidElementId && doc.GetElement(view.ViewTemplateId) is View template ? template : view;
            if (Enum.TryParse<ViewDetailLevel>(style.DetailLevel, out var level) && target.DetailLevel != level) issues.Add(new($"Detail level is {target.DetailLevel}; the standard draws {style.DetailLevel}.", fix));
            if (HouseStyle.ScaleNote(style, viewKind, view.Scale) is { Length: > 0 } scale) issues.Add(new(scale, "Keep it when the sheet needs this scale."));
            if (style.GridsHalftone && Category.GetCategory(doc, BuiltInCategory.OST_Grids) is { } grids && target.IsCategoryOverridable(grids.Id) && !target.GetCategoryOverrides(grids.Id).Halftone)
                issues.Add(new("Grids are not halftone.", fix));

            var applied = target.GetFilters().Select(id => doc.GetElement(id)).OfType<FilterElement>().ToDictionary(f => f.Name, f => f.Id, StringComparer.OrdinalIgnoreCase);
            var roleCats = style.Roles.SelectMany(r => r.Categories).Distinct(StringComparer.OrdinalIgnoreCase).Select(n => CategoryNamed(doc, n)).Where(c => c is not null).Select(c => c!.Id).ToList();
            var counts = new Dictionary<HouseStyle.Role, int>();
            var unknown = 0;
            if (roleCats.Count > 0)
                foreach (var e in new FilteredElementCollector(doc, view.Id).WherePasses(new ElementMulticategoryFilter(roleCats)).WhereElementIsNotElementType().Take(20000))
                {
                    var role = HouseStyle.RoleOf(style, e.Category?.Name ?? "", Names(doc, e));
                    if (role is null) { if (!(style.Categories.TryGetValue(kind, out var c) && c.ContainsKey(e.Category?.Name ?? ""))) unknown++; continue; }
                    counts[role] = (counts.TryGetValue(role, out var n) ? n : 0) + 1;
                }
            foreach (var pair in counts)
            {
                var look = HouseStyle.LookOf(pair.Key, kind);
                if (look.IsNothing) continue;
                if (!applied.TryGetValue(FilterPrefix + pair.Key.Name, out var fid))
                    issues.Add(new($"{pair.Value} {pair.Key.Name.ToLowerInvariant()} not drawn the standard way ({look}).", fix));
                else if (target.GetFilterVisibility(fid) == look.Hidden || (!look.Hidden && Describe(doc, target.GetFilterOverrides(fid)) != Describe(doc, Paint(doc, look))))
                    issues.Add(new($"{pair.Key.Name} drawn otherwise than the standard ({look}).", fix));
            }
            if (unknown > 0) issues.Add(new($"{unknown} part(s) have no name the standard knows, so they keep their own look.", "Give them a Mark or Comments the standard knows (action=show lists the words), or ask the user which part they are."));

            var odd = new FilteredElementCollector(doc, view.Id).OfClass(typeof(TextNote)).Cast<TextNote>().Where(x => x.OwnerViewId == view.Id)
                .Select(x => doc.GetElement(x.GetTypeId()) as TextNoteType).Where(x => x is not null)
                .Count(x => { var size = (x!.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? 0) / MmToFeet; return HouseStyle.IsBodyText(size) && !HouseStyle.IsStandardText(style, x.get_Parameter(BuiltInParameter.TEXT_FONT)?.AsString() ?? "", size); });
            if (odd > 0) issues.Add(new($"{odd} text note(s) are not {style.Text.Font} {style.Text.SizeMm} mm.", fix));
            var oddDims = new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>().Where(x => x is not SpotDimension && x.OwnerViewId == view.Id)
                .Select(x => doc.GetElement(x.GetTypeId()) as DimensionType).Count(x => x is { StyleType: DimensionStyleType.Linear } && !IsStandardDimension(style, x));
            if (oddDims > 0) issues.Add(new($"{oddDims} dimension(s) are not {style.Dimensions.Font} {style.Dimensions.SizeMm} mm red with {style.Dimensions.Tick.ToLowerInvariant()} ticks.", fix));
            if (view.IsTemporaryHideIsolateActive()) issues.Add(new("Temporary hide/isolate is on, so the view prints differently from what it shows.", "Reset it, or make it permanent."));
            if (issues.Count == 0) matching++;
            results.Add(new { view = view.Name, view_id = view.Id.Value, kind = viewKind, matches = issues.Count == 0, differs = issues.Select(i => new { what = i.What, fix = i.Fix }) });
        }
        return ToolResult.Ok(new
        {
            standard = style.Name,
            checked_views = results.Count,
            matching,
            not_checked_yet = left > 0 ? $"{left} more view(s): check again with the rest" : null,
            views = results,
            next = "Look at every sheet as a drawing (capture_view_image on the sheet): water, tidal zone, earth and seabed hatches and tide lines in sections, nothing stacked or overlapping, nothing from another project.",
        });
    }

    /// <summary>The names a part is known by: Mark, Comments, type and family names, its type's Mark and Comments, and its materials.</summary>
    private static IEnumerable<string?> Names(Document doc, Element e)
    {
        yield return e.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString();
        yield return e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString();
        if (doc.GetElement(e.GetTypeId()) is ElementType type)
        {
            yield return type.Name;
            yield return type.FamilyName;
            yield return type.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_COMMENTS)?.AsString();
            yield return type.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK)?.AsString();
        }
        if (e is FamilyInstance fi) yield return fi.Symbol?.FamilyName;
        ICollection<ElementId> materials;
        try { materials = e.GetMaterialIds(false); } catch (Autodesk.Revit.Exceptions.ApplicationException) { yield break; }
        foreach (var id in materials.Take(4)) yield return doc.GetElement(id)?.Name;
    }

    /// <summary>The part's filter: any of its words in Mark, Comments, type or family name, on the categories it was found in (kept and widened).</summary>
    private static FilterElement? EnsureRoleFilter(Document doc, HouseStyle.Role role, IEnumerable<string> categoryNames)
    {
        var name = FilterPrefix + role.Name;
        var existing = FilterNamed(doc, name) as ParameterFilterElement;
        var cats = categoryNames.Select(n => CategoryNamed(doc, n)).Where(c => c is not null).Select(c => c!.Id).ToList();
        if (existing is not null) foreach (var id in existing.GetCategories()) if (!cats.Contains(id)) cats.Add(id);
        if (cats.Count == 0) return existing;
        var parameters = new[] { BuiltInParameter.ALL_MODEL_MARK, BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS, BuiltInParameter.ALL_MODEL_TYPE_NAME, BuiltInParameter.ALL_MODEL_FAMILY_NAME };
        // Parameters every one of these categories can filter on; a rule on one they can't is refused by Revit.
        var usable = parameters.Select(p => new ElementId(p)).Where(p => ParameterFilterUtilities.GetFilterableParametersInCommon(doc, cats).Contains(p)).ToList();
        if (usable.Count == 0) return existing;
        var rules = role.Words.Where(w => w.Trim().Length > 0)
            .SelectMany(w => usable.Select(p => (ElementFilter)new ElementParameterFilter(ParameterFilterRuleFactory.CreateContainsRule(p, w.Trim())))).ToList();
        ElementFilter filter = rules.Count == 1 ? rules[0] : new LogicalOrFilter(rules);
        if (!ParameterFilterElement.ElementFilterIsAcceptableForParameterFilterElement(doc, cats.ToHashSet(), filter)) return existing;
        if (existing is not null)
        {
            existing.SetCategories(cats);
            existing.SetElementFilter(filter);
            return existing;
        }
        return ParameterFilterElement.Create(doc, name, cats, filter);
    }

    /// <summary>Overrides that fill a part with its colour (solid, or its named hatch over a solid background) on surfaces and in cut.</summary>
    private static OverrideGraphicSettings Paint(Document doc, HouseStyle.Look look)
    {
        var o = new OverrideGraphicSettings();
        if (HouseStyle.Rgb(look.Colour) is { } c)
        {
            var colour = new Color(c.R, c.G, c.B);
            var pattern = look.Pattern.Length > 0 ? DraftingPattern(doc, look.Pattern) ?? SolidFill(doc) : SolidFill(doc);
            o.SetSurfaceForegroundPatternId(pattern); o.SetSurfaceForegroundPatternColor(colour);
            o.SetCutForegroundPatternId(pattern); o.SetCutForegroundPatternColor(colour);
        }
        if (HouseStyle.Rgb(look.Background) is { } b)
        {
            var colour = new Color(b.R, b.G, b.B);
            o.SetSurfaceBackgroundPatternId(SolidFill(doc)); o.SetSurfaceBackgroundPatternColor(colour);
            o.SetCutBackgroundPatternId(SolidFill(doc)); o.SetCutBackgroundPatternColor(colour);
        }
        return o;
    }

    private static ElementId SolidFill(Document doc) =>
        new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
            .FirstOrDefault(f => f.GetFillPattern() is { IsSolidFill: true, Target: FillPatternTarget.Drafting })?.Id ?? ElementId.InvalidElementId;

    /// <summary>A drafting fill pattern whose name is or starts with the given name; null when the model has none.</summary>
    private static ElementId? DraftingPattern(Document doc, string name)
    {
        var all = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
            .Where(f => f.GetFillPattern()?.Target == FillPatternTarget.Drafting).ToList();
        return (all.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? all.FirstOrDefault(f => f.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)))?.Id;
    }

    private static bool IsStandardDimension(HouseStyle.Style style, DimensionType d)
    {
        var font = d.get_Parameter(BuiltInParameter.TEXT_FONT)?.AsString() ?? "";
        var size = (d.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? 0) / MmToFeet;
        var colour = d.get_Parameter(BuiltInParameter.LINE_COLOR)?.AsInteger() ?? -1;
        return string.Equals(font, style.Dimensions.Font, StringComparison.OrdinalIgnoreCase) && Math.Abs(size - style.Dimensions.SizeMm) < 0.05 && colour == RevitColour(style.Dimensions.Colour);
    }

    /// <summary>Revit stores a colour parameter as red + green·256 + blue·65536.</summary>
    internal static int RevitColour(string rgb) => HouseStyle.Rgb(rgb) is { } c ? c.R + (c.G << 8) + (c.B << 16) : 0;

    private static TextNoteType? EnsureTextType(Document doc, HouseStyle.Style style)
    {
        var all = new FilteredElementCollector(doc).OfClass(typeof(TextNoteType)).Cast<TextNoteType>().ToList();
        var have = all.FirstOrDefault(t => Math.Abs((t.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? 0) / MmToFeet - style.Text.SizeMm) < 0.05
            && string.Equals(t.get_Parameter(BuiltInParameter.TEXT_FONT)?.AsString(), style.Text.Font, StringComparison.OrdinalIgnoreCase)
            && (t.get_Parameter(BuiltInParameter.LINE_COLOR)?.AsInteger() ?? 0) == RevitColour(style.Text.Colour));
        if (have is not null || all.Count == 0) return have;
        try
        {
            var made = (TextNoteType)all[0].Duplicate(UniqueTypeName(all.Select(t => t.Name), $"{style.Text.Font} {style.Text.SizeMm:0.#} mm"));
            made.get_Parameter(BuiltInParameter.TEXT_FONT)?.Set(style.Text.Font);
            made.get_Parameter(BuiltInParameter.TEXT_SIZE)?.Set(style.Text.SizeMm * MmToFeet);
            made.get_Parameter(BuiltInParameter.LINE_COLOR)?.Set(RevitColour(style.Text.Colour));
            made.get_Parameter(BuiltInParameter.TEXT_BACKGROUND)?.Set(style.Text.Transparent ? 1 : 0);
            made.get_Parameter(BuiltInParameter.TEXT_WIDTH_SCALE)?.Set(1.0);
            return made;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
    }

    private static DimensionType? EnsureDimensionType(Document doc, HouseStyle.Style style)
    {
        var linear = new FilteredElementCollector(doc).OfClass(typeof(DimensionType)).Cast<DimensionType>().Where(d => d.StyleType == DimensionStyleType.Linear).ToList();
        var have = linear.FirstOrDefault(d => IsStandardDimension(style, d));
        if (have is not null || linear.Count == 0) return have;
        try
        {
            var made = (DimensionType)linear[0].Duplicate(UniqueTypeName(linear.Select(d => d.Name), $"{style.Dimensions.Tick} - {style.Dimensions.SizeMm:0.#} mm {style.Dimensions.Font} (red)"));
            made.get_Parameter(BuiltInParameter.TEXT_FONT)?.Set(style.Dimensions.Font);
            made.get_Parameter(BuiltInParameter.TEXT_SIZE)?.Set(style.Dimensions.SizeMm * MmToFeet);
            made.get_Parameter(BuiltInParameter.LINE_COLOR)?.Set(RevitColour(style.Dimensions.Colour));
            var tick = new FilteredElementCollector(doc).OfClass(typeof(ElementType)).Cast<ElementType>()
                .Where(t => string.Equals(t.FamilyName, "Arrowhead", StringComparison.OrdinalIgnoreCase) && t.Name.IndexOf(style.Dimensions.Tick, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(t => t.Name.Length).FirstOrDefault();
            if (tick is not null) made.get_Parameter(BuiltInParameter.DIM_LEADER_ARROWHEAD)?.Set(tick.Id);
            return made;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
    }

    /// <summary>The water, tidal zone, earth and seabed filled region types, made when missing; their names, for the chat to draw with.</summary>
    private static List<string> EnsureRegionTypes(Document doc, HouseStyle.Style style)
    {
        var ready = new List<string>();
        var all = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().ToList();
        if (all.Count == 0) return ready;
        foreach (var r in style.Regions)
        {
            var have = all.FirstOrDefault(t => string.Equals(t.Name, r.Name, StringComparison.OrdinalIgnoreCase));
            if (have is null)
            {
                try
                {
                    var made = (FilledRegionType)all[0].Duplicate(r.Name);
                    var pattern = DraftingPattern(doc, r.Pattern) ?? Hatch(doc, r.Pattern);
                    if (pattern is not null) made.ForegroundPatternId = pattern;
                    if (HouseStyle.Rgb(r.Colour) is { } c) made.ForegroundPatternColor = new Color(c.R, c.G, c.B);
                    if (HouseStyle.Rgb(r.Background) is { } b) { made.BackgroundPatternId = SolidFill(doc); made.BackgroundPatternColor = new Color(b.R, b.G, b.B); }
                    made.LineWeight = 1;
                    have = made;
                    all.Add(made);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
            }
            ready.Add($"{have.Name}: {r.Use}");
        }
        return ready;
    }

    /// <summary>A plain diagonal hatch named after the pattern the standard uses, for a model that has none like it.</summary>
    private static ElementId? Hatch(Document doc, string name)
    {
        try
        {
            var pattern = new FillPattern(name + " (Sketch ProMax)", FillPatternTarget.Drafting, FillPatternHostOrientation.ToView, Math.PI * 3 / 4, 3 * MmToFeet);
            return FillPatternElement.Create(doc, pattern).Id;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
    }

    private static string UniqueTypeName(IEnumerable<string> taken, string name)
    {
        var set = new HashSet<string>(taken, StringComparer.OrdinalIgnoreCase);
        var candidate = name;
        for (var i = 2; set.Contains(candidate); i++) candidate = $"{name} {i}";
        return candidate;
    }
}
