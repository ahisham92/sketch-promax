using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace SketchProMax.Tools;

/// <summary>
/// copy_sheet_from_berth (bug 206, 31 Dec 2026): makes another berth's sheets like a finished berth's in one run. For
/// each view on the finished sheet and its match on the other berth's sheet: the view's look (template or filters,
/// categories and links, title, crop display, hidden elements), its grid heads, its viewport (type, title, place), then
/// every tag, dimension, spot level, text and detail line, moved by the motion between the two views and put on the
/// matching elements; ones already there but out of place are moved, not made twice. Ends with one list of what still
/// differs. Each view, and each few annotations, is its own short Revit step.
/// </summary>
public sealed class CopySheetFromBerthTool : IRevitTool
{
    public const string ToolName = "copy_sheet_from_berth";

    public string Name => ToolName;
    public string Description =>
        "Make a berth's sheets like a finished berth's, in one run with no code: give the finished berth's sheets (or the " +
        "berth and sheet numbers) and the berths to make like it. For every view on each sheet and the same view of the " +
        "other berth (named alike with the berth number swapped, else by detail number): the view template or the " +
        "filters, colours, categories and linked-model display (so piles show their legend colours), the view title, crop " +
        "display and hidden elements; grid heads shown or hidden end for end with their drawn length; the viewport's type, " +
        "title place and position on the sheet; schedule positions. Then every tag (with its direction and leader), " +
        "dimension string, spot level, text note and detail line, moved by the fitted motion between the two views and " +
        "put on the matching elements (linked models too); one already there but out of place is moved instead of made " +
        "twice; nothing on the drawing is deleted. Answers one list of only what still differs (Revit refused, nothing to " +
        "match, or extra on the other berth). check_only=true makes the list without changing anything. Use it instead of " +
        "comparing and fixing sheets one item at a time.";
    public string PropertiesJson => """
    {
      "source_sheets": {"type": "array", "items": {"type": "string"}, "description": "The finished berth's sheets: sheet numbers (or their ends, e.g. '07-SC-101') or ids. With source_berth, sheet number ends like '101' or 'all'."},
      "source_berth": {"type": "integer", "description": "The finished berth, e.g. 7 (default: read from the sheet numbers)."},
      "target_berths": {"type": "array", "items": {"type": "integer"}, "description": "The berths to make like it, e.g. [4, 5, 6]. Their sheets are found by the sheet number with the berth swapped (07-SC-101 -> 06-SC-101)."},
      "check_only": {"type": "boolean", "description": "true: change nothing, only list what differs."},
      "parts": {"type": "array", "items": {"type": "string", "enum": ["settings", "grids", "viewports", "tags", "dimensions", "spots", "text", "lines"]}, "description": "Only these parts (default all)."},
      "match_reach_mm": {"type": "number", "description": "How far (mm, in the model) a matching element may be from where the finished berth's element lands. Default 1500."},
      "max_new": {"type": "integer", "description": "At most this many new annotations in the run (default 300; 150 a view). A view that would get more than its finished example holds gets none and is listed."}
    }
    """;
    public string[] Required => ["source_sheets", "target_berths"];
    public bool ModifiesModel => true;

    public ToolResult Execute(UIApplication app, ToolArgs args)
    {
        var doc = app.ActiveUIDocument?.Document;
        if (doc is null) return ToolResult.Error("No model is open.");
        var run = Run.Plan(doc, args, out var why);
        if (run is null) return ToolResult.Error(why!);
        if (Bridge.Jobs.CanContinue(Name) is { } job)
        {
            var chat = Bridge.Approvals.Call?.Chat;
            job.ReadsInSteps = true;
            job.Continuation = InSteps(job, chat, run);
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

    internal static async Task<ToolResult> InSteps(Bridge.Job job, Bridge.JobControl? chat, Run run, string tool = ToolName)
    {
        bool Stopping() => job.CancelRequested || chat?.Halting == true;
        try
        {
            for (var done = false; !done;)
            {
                if (Stopping()) return run.Answer(stopped: true);
                await Revit.GiveWay.WaitAsync(Stopping, tool).ConfigureAwait(false);
                done = await App.Dispatcher.InvokeAsync(app =>
                {
                    Revit.RunningCall.Begin("the chat", tool, app.ActiveUIDocument?.Document?.Title, null);
                    try
                    {
                        if (app.ActiveUIDocument?.Document is not { } doc || doc.Title != run.Model)
                            throw new InvalidOperationException("Another model is active in Revit now; run it again on that model.");
                        return run.Step(doc, IssueGate.StepBudgetMs * 2);
                    }
                    finally { Revit.RunningCall.End(); }
                }).ConfigureAwait(false);
                Bridge.Jobs.Report(run.Progress);
            }
            return run.Answer();
        }
        catch (Exception ex) { return run.Answer(error: $"{ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            job.Finished = DateTime.UtcNow;
            if (Bridge.Jobs.Running == job) Bridge.Jobs.Running = null;
        }
    }

    /// <summary>One run over the sheets, step by step.</summary>
    internal sealed class Run
    {
        public required string Model { get; init; }
        public bool CheckOnly { get; init; }
        public required HashSet<string> Parts { get; init; }
        public double ReachMm { get; init; } = 1500;
        /// <summary>At most this many new annotations in one run, and <see cref="ViewLimit"/> in one view (max_new).</summary>
        public int MaxNew { get; init; } = 300;
        public int ViewLimit => Math.Min(MaxNew, 150);
        /// <summary>An annotation whose nearby elements fit worse than this (mm) is left out and listed.</summary>
        public double BadFitMm { get; init; } = 60;
        /// <summary>A view whose elements fit worse than this (mm) gets no change at all and is listed.</summary>
        public double ViewFitMm { get; init; } = 50;
        private int _planned;
        public List<SheetWork> Sheets { get; } = [];
        private int _sheet, _view;
        private readonly Queue<Action<Document>> _todo = new();

        public sealed class SheetWork
        {
            public required long Source { get; init; }
            public required long Target { get; init; }
            public required string SourceNumber { get; init; }
            public required string TargetNumber { get; init; }
            /// <summary>How the finished one's names read on the other one (berth number, zone, level...).</summary>
            public required BerthSheetCopyMath.Swap Names { get; init; }
            /// <summary>The finished one and the other, for the answer: "berth 7" and "berth 6", or the sheet numbers.</summary>
            public required string FromLabel { get; init; }
            public required string ToLabel { get; init; }
            public List<(long Source, long? Target, string How)> Views { get; } = [];
            public List<ViewWork> Done { get; } = [];
            public List<string> SheetChanges { get; } = [];
            public List<string> Missing { get; } = [];
        }

        public sealed class ViewWork
        {
            public required string Source { get; init; }
            public required string Target { get; init; }
            public string How { get; init; } = "";
            public int Fitted { get; set; }
            public double FitMm { get; set; }
            public List<string> Changed { get; } = [];
            public int Made { get; set; }
            public int Moved { get; set; }
            public int Same { get; set; }
            public List<string> Left { get; } = [];
        }

        private bool Wants(string part) => Parts.Count == 0 || Parts.Contains(part);

        public string Progress => _sheet < Sheets.Count
            ? $"Sheet {_sheet + 1} of {Sheets.Count} ({Sheets[_sheet].TargetNumber}), view {Math.Min(_view + 1, Math.Max(1, Sheets[_sheet].Views.Count))} of {Sheets[_sheet].Views.Count}"
            : "Done";

        public static Run? Plan(Document doc, ToolArgs args, out string? why)
        {
            why = null;
            var all = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Where(s => !s.IsPlaceholder).ToList();
            var asked = args.StringList("source_sheets");
            var berth = (int?)args.OptLong("source_berth");
            var sources = new List<ViewSheet>();
            foreach (var a in asked)
            {
                var text = a.Trim();
                if (long.TryParse(text, out var id) && doc.GetElement(new ElementId(id)) is ViewSheet byId) { sources.Add(byId); continue; }
                var hits = all.Where(s => s.SheetNumber.Equals(text, StringComparison.OrdinalIgnoreCase) || s.SheetNumber.EndsWith(text, StringComparison.OrdinalIgnoreCase)).ToList();
                if (berth is { } b)
                {
                    hits = text.Equals("all", StringComparison.OrdinalIgnoreCase)
                        ? all.Where(s => BerthSheetCopyMath.BerthOf(s.SheetNumber) == b).ToList()
                        : hits.Where(s => BerthSheetCopyMath.BerthOf(s.SheetNumber) == b).ToList();
                }
                if (hits.Count == 0) { why = $"No sheet numbered '{text}'" + (berth is null ? "" : $" for berth {berth}") + "."; return null; }
                sources.AddRange(hits);
            }
            sources = sources.Distinct().OrderBy(s => s.SheetNumber, StringComparer.Ordinal).ToList();
            var targets = args.LongList("target_berths").Select(t => (int)t).Where(t => t > 0).Distinct().ToList();
            if (sources.Count == 0 || targets.Count == 0) { why = "Give source_sheets (the finished berth's sheets) and target_berths."; return null; }
            var run = new Run
            {
                Model = doc.Title, CheckOnly = args.OptBool("check_only"), Parts = args.StringList("parts").Select(p => p.Trim().ToLowerInvariant()).ToHashSet(),
                ReachMm = args.OptDouble("match_reach_mm") is > 0 and var r ? r : 1500,
                MaxNew = args.OptLong("max_new") is > 0 and var mx ? (int)mx : 300,
            };
            var missing = new List<string>();
            foreach (var s in sources)
            {
                var from = berth ?? BerthSheetCopyMath.BerthOf(s.SheetNumber) ?? 0;
                if (from == 0) { missing.Add($"{s.SheetNumber}: no berth in its number; give source_berth"); continue; }
                foreach (var to in targets.Where(t => t != from))
                {
                    var number = BerthSheetCopyMath.SwapBerth(s.SheetNumber, from, to);
                    var t = all.FirstOrDefault(x => x.SheetNumber.Equals(number, StringComparison.OrdinalIgnoreCase));
                    if (t is null) { missing.Add($"{number}: no such sheet (make it first, e.g. build_berth_sheets_from_template)"); continue; }
                    var work = new SheetWork { Source = s.Id.Value, Target = t.Id.Value, SourceNumber = s.SheetNumber, TargetNumber = t.SheetNumber, Names = BerthSheetCopyMath.Swap.Berths(from, to), FromLabel = $"berth {from}", ToLabel = $"berth {to}" };
                    var sp = Placed(doc, s); var tp = Placed(doc, t);
                    foreach (var (a, b, how) in BerthSheetCopyMath.Pair(sp, tp, from, to))
                    {
                        work.Views.Add((a.ViewId, b?.ViewId, how));
                        if (b is null) work.Missing.Add($"view '{BerthSheetCopyMath.SwapBerth(a.Name, from, to)}' is not on {t.SheetNumber} (place it, e.g. copy_views_to_berth_by_offset)");
                    }
                    run.Sheets.Add(work);
                }
            }
            if (run.Sheets.Count == 0) { why = "No sheet of those berths to work on: " + string.Join("; ", missing); return null; }
            run._unmatched.AddRange(missing);
            return run;
        }

        /// <summary>
        /// copy_sheet_like (bug 207): any finished sheets or views and the ones to make like them, not only berths. The other
        /// sheet is given (target_sheets, in the same order) or found by swapping words of the sheet number and name
        /// (swap, e.g. ZONE A -> ZONE B, LEVEL 02 -> LEVEL 03, -A- -> -B-); views on them pair by name with the same swap,
        /// then by detail number. Views not on a sheet are given as source_views and target_views, in the same order.
        /// </summary>
        public static Run? PlanLike(Document doc, ToolArgs args, out string? why)
        {
            why = null;
            var all = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Where(s => !s.IsPlaceholder).ToList();
            var swap = BerthSheetCopyMath.Swap.Of(SwapPairs(args));
            var run = new Run
            {
                Model = doc.Title, CheckOnly = args.OptBool("check_only"), Parts = args.StringList("parts").Select(p => p.Trim().ToLowerInvariant()).ToHashSet(),
                ReachMm = args.OptDouble("match_reach_mm") is > 0 and var r ? r : 1500,
                MaxNew = args.OptLong("max_new") is > 0 and var mx ? (int)mx : 300,
            };
            var missing = new List<string>();
            ViewSheet? SheetOf(string text)
            {
                text = text.Trim();
                if (long.TryParse(text, out var id) && doc.GetElement(new ElementId(id)) is ViewSheet byId) return byId;
                return all.FirstOrDefault(s => s.SheetNumber.Equals(text, StringComparison.OrdinalIgnoreCase))
                       ?? all.Where(s => s.SheetNumber.EndsWith(text, StringComparison.OrdinalIgnoreCase)).OrderBy(s => s.SheetNumber.Length).FirstOrDefault();
            }
            var sources = args.StringList("source_sheets");
            var targets = args.StringList("target_sheets");
            // No sheets named: every sheet whose number or name has a word the swap changes, and whose swapped one exists.
            if (sources.Count == 0 && targets.Count == 0 && !swap.IsEmpty && args.StringList("source_views").Count == 0)
                sources = all.Where(s => swap.Apply(s.SheetNumber) != s.SheetNumber || swap.Apply(s.Name) != s.Name)
                    .Where(s => all.Any(x => x.Id != s.Id && (x.SheetNumber.Equals(swap.Apply(s.SheetNumber), StringComparison.OrdinalIgnoreCase)
                        || swap.Apply(s.SheetNumber) == s.SheetNumber && x.Name.Equals(swap.Apply(s.Name), StringComparison.OrdinalIgnoreCase))))
                    .OrderBy(s => s.SheetNumber, StringComparer.Ordinal).Select(s => s.Id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
            if (targets.Count > 0 && targets.Count != sources.Count) { why = "Give as many target_sheets as source_sheets (the first is made like the first, and so on)."; return null; }
            for (var i = 0; i < sources.Count; i++)
            {
                if (SheetOf(sources[i]) is not { } s) { missing.Add($"{sources[i]}: no such sheet"); continue; }
                ViewSheet? t;
                if (targets.Count > 0) t = SheetOf(targets[i]);
                else if (swap.IsEmpty) { why = "Give target_sheets, or swap (which words of the finished sheet's number and name differ on the other one)."; return null; }
                else
                {
                    var number = swap.Apply(s.SheetNumber); var name = swap.Apply(s.Name);
                    t = all.FirstOrDefault(x => x.Id != s.Id && x.SheetNumber.Equals(number, StringComparison.OrdinalIgnoreCase))
                        ?? all.FirstOrDefault(x => x.Id != s.Id && number == s.SheetNumber && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                }
                if (t is null || t.Id == s.Id) { missing.Add($"{(targets.Count > 0 ? targets[i] : swap.Apply(s.SheetNumber))}: no such sheet (make it first)"); continue; }
                var work = new SheetWork { Source = s.Id.Value, Target = t.Id.Value, SourceNumber = s.SheetNumber, TargetNumber = t.SheetNumber, Names = swap, FromLabel = s.SheetNumber, ToLabel = t.SheetNumber };
                foreach (var (a, b, how) in BerthSheetCopyMath.Pair(Placed(doc, s), Placed(doc, t), swap))
                {
                    work.Views.Add((a.ViewId, b?.ViewId, how));
                    if (b is null) work.Missing.Add($"view '{swap.Apply(a.Name)}' is not on {t.SheetNumber} (place it first)");
                }
                run.Sheets.Add(work);
            }
            var sv = args.StringList("source_views"); var tv = args.StringList("target_views");
            if (sv.Count != tv.Count) { why = "Give as many target_views as source_views (the first is made like the first, and so on)."; return null; }
            var views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).ToList();
            View? ViewOf(string text) => long.TryParse(text.Trim(), out var id) && doc.GetElement(new ElementId(id)) is View byId ? byId
                : views.FirstOrDefault(v => v.Name.Equals(text.Trim(), StringComparison.OrdinalIgnoreCase));
            Viewport? On(View v) => new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>().FirstOrDefault(p => p.ViewId == v.Id);
            for (var i = 0; i < sv.Count; i++)
            {
                if (ViewOf(sv[i]) is not { } a) { missing.Add($"view {sv[i]}: not found"); continue; }
                if (ViewOf(tv[i]) is not { } b || b.Id == a.Id) { missing.Add($"view {tv[i]}: not found"); continue; }
                var work = new SheetWork
                {
                    Source = On(a)?.SheetId.Value ?? 0, Target = On(b)?.SheetId.Value ?? 0, SourceNumber = a.Name, TargetNumber = b.Name,
                    Names = swap, FromLabel = $"'{a.Name}'", ToLabel = $"'{b.Name}'",
                };
                if (work.Source == 0 || work.Target == 0) work = new SheetWork { Source = 0, Target = 0, SourceNumber = a.Name, TargetNumber = b.Name, Names = swap, FromLabel = $"'{a.Name}'", ToLabel = $"'{b.Name}'" };
                work.Views.Add((a.Id.Value, b.Id.Value, "given"));
                run.Sheets.Add(work);
            }
            if (run.Sheets.Count == 0) { why = "Nothing to work on" + (missing.Count > 0 ? ": " + string.Join("; ", missing) : ": give source_sheets (with target_sheets or swap) or source_views with target_views."); return null; }
            run._unmatched.AddRange(missing);
            return run;
        }

        private static List<(string From, string To)> SwapPairs(ToolArgs args)
        {
            var list = new List<(string, string)>();
            if (args.Raw.TryGetValue("swap", out var e) && e.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var x in e.EnumerateArray())
                    if (x.ValueKind == System.Text.Json.JsonValueKind.Object && x.TryGetProperty("from", out var f) && x.TryGetProperty("to", out var t))
                        list.Add((f.GetString() ?? "", t.GetString() ?? ""));
            return list;
        }

        private readonly List<string> _unmatched = [];

        private static List<BerthSheetCopyMath.Placed> Placed(Document doc, ViewSheet sheet) =>
            sheet.GetAllViewports().Select(id => doc.GetElement(id) as Viewport).OfType<Viewport>()
                .Select(vp => (vp, v: doc.GetElement(vp.ViewId) as View))
                .Where(x => x.v is not null)
                .Select(x => new BerthSheetCopyMath.Placed(x.v!.Id.Value, x.v.Name, x.vp.get_Parameter(BuiltInParameter.VIEWPORT_DETAIL_NUMBER)?.AsString() ?? "", x.v.ViewType.ToString()))
                .ToList();

        /// <summary>One short step: a sheet's schedules, a view's settings, or a few annotations. True when all is done.</summary>
        public bool Step(Document doc, int budgetMs)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            do
            {
                if (_todo.Count > 0) { _todo.Dequeue()(doc); continue; }
                if (_sheet >= Sheets.Count) return true;
                var sheet = Sheets[_sheet];
                if (_view == 0 && sheet.Done.Count == 0 && Wants("viewports")) Schedules(doc, sheet);
                if (_view >= sheet.Views.Count) { _sheet++; _view = 0; continue; }
                var (s, t, how) = sheet.Views[_view++];
                if (t is null) continue;
                View(doc, sheet, s, t.Value, how);
            }
            while (clock.ElapsedMilliseconds < budgetMs);
            return _todo.Count == 0 && _sheet >= Sheets.Count;
        }

        private void Schedules(Document doc, SheetWork sheet)
        {
            if (sheet.Source <= 0 || doc.GetElement(new ElementId(sheet.Source)) is not ViewSheet s || doc.GetElement(new ElementId(sheet.Target)) is not ViewSheet t) return;
            var mine = SheetElements.Of(doc, t.Id).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>().Where(i => !i.IsTitleblockRevisionSchedule).ToList();
            foreach (var si in SheetElements.Of(doc, s.Id).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>().Where(i => !i.IsTitleblockRevisionSchedule))
            {
                var name = sheet.Names.Apply(si.Name);
                var ti = mine.FirstOrDefault(i => i.Name == name) ?? mine.FirstOrDefault(i => i.ScheduleId == si.ScheduleId);
                if (ti is null) { sheet.Missing.Add($"schedule '{name}' is not on {t.SheetNumber}"); continue; }
                var d = si.Point - ti.Point;
                if (d.GetLength() <= 0.5 * BerthSheetCopy.Mm) continue;
                if (CheckOnly) { sheet.Missing.Add($"schedule '{name}' sits {d.GetLength() / BerthSheetCopy.Mm:0} mm from where it is on {s.SheetNumber}"); continue; }
                if (Write(doc, "Sketch ProMax: schedule place", () => ti.Point = si.Point) is { } err) sheet.Missing.Add($"schedule '{name}': {err}");
                else sheet.SheetChanges.Add($"schedule '{name}' moved {d.GetLength() / BerthSheetCopy.Mm:0} mm");
            }
        }

        private void View(Document doc, SheetWork sheet, long sourceId, long targetId, string how)
        {
            if (doc.GetElement(new ElementId(sourceId)) is not View sv || doc.GetElement(new ElementId(targetId)) is not View tv) return;
            var work = new ViewWork { Source = sv.Name, Target = tv.Name, How = how };
            sheet.Done.Add(work);
            Viewport? Port(long sheetId, View v) => sheetId > 0 ? SheetElements.Of(doc, new ElementId(sheetId)).OfClass(typeof(Viewport)).Cast<Viewport>().FirstOrDefault(p => p.ViewId == v.Id) : null;
            if (sv.ViewType != tv.ViewType) { work.Left.Add($"different kinds of view ({sv.ViewType} and {tv.ViewType}): only the viewport is matched"); }
            var pair = BerthSheetCopy.Pair(doc, sv, tv, Port(sheet.Source, sv), Port(sheet.Target, tv), ReachMm);
            work.Fitted = pair.Fitted;
            work.FitMm = pair.FitRms < 1e9 ? pair.FitRms / BerthSheetCopy.Mm : -1;
            if (sv.ViewType is ViewType.Legend or ViewType.Schedule || sv.Id == tv.Id)
            {
                if (Wants("viewports") && pair.SourcePort is { } lp && pair.TargetPort is { } ltp && (lp.GetBoxCenter() - ltp.GetBoxCenter()).GetLength() > 0.5 * BerthSheetCopy.Mm)
                {
                    if (CheckOnly) work.Left.Add("sits elsewhere on the sheet");
                    else if (Write(doc, "Sketch ProMax: viewport place", () => ltp.SetBoxCenter(lp.GetBoxCenter())) is null) work.Changed.Add("moved on the sheet");
                }
                return;
            }
            if (sv.ViewType != tv.ViewType) return;
            work.FitMm = pair.LocalRms < 1e9 ? pair.LocalRms / BerthSheetCopy.Mm : -1;
            // The safety limit: a view that doesn't fit its finished example closely gets no change at all.
            if (!BerthSheetCopyMath.Trusted(pair.Fitted, pair.LocalRms, ViewFitMm * BerthSheetCopy.Mm))
            {
                work.Left.Add(pair.Fitted < 3
                    ? $"only {pair.Fitted} element(s) of the two views could be matched: nothing changed in this view, look at it"
                    : $"the two views fit only to {pair.LocalRms / BerthSheetCopy.Mm:0} mm on {pair.Fitted} elements (limit {ViewFitMm:0} mm): nothing changed in this view, look at it");
                return;
            }
            var names = sheet.Names;
            // The look first (a view template or filter decides what shows), then the grid heads, then the viewport.
            if (Wants("settings")) Changes(doc, work, "view settings", () => BerthSheetCopy.Settings(doc, pair, names));
            if (Wants("grids")) Changes(doc, work, "grid heads", () => BerthSheetCopy.Grids(doc, pair));
            if (Wants("viewports")) Changes(doc, work, "viewport", () => BerthSheetCopy.Port(doc, pair));

            // The annotations: each source one against the target's, then made or moved in short steps.
            var kinds = new[] { ("tag", "tags"), ("dimension", "dimensions"), ("spot", "spots"), ("text", "text"), ("line", "lines") }
                .Where(k => Wants(k.Item2)).Select(k => k.Item1).ToHashSet();
            if (kinds.Count == 0) return;
            // Only what each view itself shows inside its crop, never invisible lines or what this tool made before.
            var source = BerthSheetCopy.Counted(doc, sv, example: true, out _);
            var target = BerthSheetCopy.Counted(doc, tv, example: false, out _);
            var sn = source.Select(e => (e, n: BerthSheetCopy.Note(doc, pair, e, true, names))).Where(x => x.n is not null && kinds.Contains(x.n.Kind)).ToList();
            var tn = target.Select(e => (e, n: BerthSheetCopy.Note(doc, pair, e, false, names))).Where(x => x.n is not null && kinds.Contains(x.n.Kind)).ToList();
            var same = Math.Max(1.5 * tv.Scale, 50) * BerthSheetCopy.Mm;
            var verdicts = BerthSheetCopyMath.Compare(sn.Select(x => x.n!).ToList(), tn.Select(x => x.n!).ToList(), same, ReachMm * BerthSheetCopy.Mm);
            var byId = source.Concat(target).GroupBy(e => e.Id.Value).ToDictionary(g => g.Key, g => g.First());
            // A run that would add far more than the example holds is a fault, not work: nothing is made in this view.
            var toMake = verdicts.Count(v => v.Verdict == BerthSheetCopyMath.Verdict.Missing);
            var stopMaking = !CheckOnly && (BerthSheetCopyMath.Runaway(toMake, sn.Count, ViewLimit) || _planned + toMake > MaxNew);
            if (stopMaking)
                work.Left.Add($"would add {toMake} annotations (the finished view has {sn.Count}; this run's limit is {MaxNew}, {ViewLimit} a view): nothing made here, look at this view");
            else _planned += toMake;
            foreach (var (s, t, verdict, off) in verdicts)
            {
                // Where the elements near it fit badly (a curve the fit can't follow), it is left out and listed.
                if (s is not null && verdict is BerthSheetCopyMath.Verdict.Missing or BerthSheetCopyMath.Verdict.Moved
                    && BerthSheetCopy.Anchor(byId[s.Id]) is { } at && pair.FitAt(at) is var fit && fit > BadFitMm * BerthSheetCopy.Mm)
                {
                    work.Left.Add($"{s.Kind} {Label(s)} left out: the elements near it fit only to {fit / BerthSheetCopy.Mm:0} mm, so its place can't be trusted");
                    continue;
                }
                if (verdict == BerthSheetCopyMath.Verdict.Missing && stopMaking) continue;
                switch (verdict)
                {
                    case BerthSheetCopyMath.Verdict.Same: work.Same++; break;
                    case BerthSheetCopyMath.Verdict.Extra:
                        work.Left.Add($"extra {t!.Kind} {Label(t)} on {sheet.ToLabel} (not on {sheet.FromLabel}'s view; left as it is)");
                        break;
                    case BerthSheetCopyMath.Verdict.Moved when s is not null && t is not null:
                        if (CheckOnly) { work.Left.Add($"{s.Kind} {Label(s)} sits {off / BerthSheetCopy.Mm:0} mm from where it is on {sheet.FromLabel}" + (s.Extra != t.Extra ? $" ({t.Extra} instead of {s.Extra})" : "")); break; }
                        var se = byId[s.Id]; var te = byId[t.Id];
                        _todo.Enqueue(d =>
                        {
                            if (Write(d, "Sketch ProMax: annotation as on the finished example", () => BerthSheetCopy.Move(d, pair, se, te)) is { } err) work.Left.Add($"{s.Kind} {Label(s)} not moved: {err}");
                            else work.Moved++;
                        });
                        break;
                    case BerthSheetCopyMath.Verdict.Missing when s is not null:
                        if (CheckOnly) { work.Left.Add($"missing {s.Kind} {Label(s)}"); break; }
                        var me = byId[s.Id];
                        _todo.Enqueue(d =>
                        {
                            string? why = null;
                            Element? made = null;
                            var err = Write(d, "Sketch ProMax: annotation as on the finished example", () => why = BerthSheetCopy.Make(d, pair, me, names, out made));
                            if (err is not null || why is not null) work.Left.Add($"missing {s.Kind} {Label(s)}: {why ?? err}");
                            else
                            {
                                work.Made++;
                                if (made is not null && made.IsValidObject) SheetCopyLedger.Add(d, [made.UniqueId]);
                            }
                        });
                        break;
                }
            }
        }

        private static string Label(BerthSheetCopyMath.Note n) =>
            (n.Type.Length > 0 ? $"'{n.Type}'" : "") + (n.Text.Length > 0 ? $" \"{(n.Text.Length > 40 ? n.Text.Substring(0, 40) + "…" : n.Text)}\"" : "");

        private void Changes(Document doc, ViewWork work, string what, Func<List<string>> change)
        {
            if (CheckOnly)
            {
                // Measured inside a transaction that is rolled back, so the list is what would change.
                var seen = new List<string>();
                using var t = new Transaction(doc, "Sketch ProMax: check " + what);
                if (t.Start() != TransactionStatus.Started) return;
                try { seen = change(); }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException) { seen.Add($"{what}: {ex.Message}"); }
                finally { t.RollBack(); }
                work.Left.AddRange(seen.Select(s => $"{what}: {s} (differs)"));
                return;
            }
            List<string> made = [];
            if (Write(doc, "Sketch ProMax: " + what + " as on the finished example", () => made = change()) is { } err) work.Left.Add($"{what} not copied: {err}");
            else work.Changed.AddRange(made);
        }

        /// <summary>One change in its own transaction: warnings dropped, Revit's errors rolled back. Null when it was kept.</summary>
        private static string? Write(Document doc, string name, Action change)
        {
            var errors = new List<string>();
            using var t = new Transaction(doc, name);
            var o = t.GetFailureHandlingOptions();
            o.SetFailuresPreprocessor(new Failures(errors));
            o.SetForcedModalHandling(false);
            o.SetClearAfterRollback(true);
            t.SetFailureHandlingOptions(o);
            if (t.Start() != TransactionStatus.Started) return "Revit didn't start the change";
            try { change(); }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or ArgumentException or InvalidOperationException)
            {
                t.RollBack();
                return ex.Message;
            }
            var status = t.Commit();
            return status == TransactionStatus.Committed ? null : errors.Count > 0 ? "Revit refused: " + string.Join("; ", errors.Distinct()) : "Revit refused it";
        }

        private sealed class Failures(List<string> errors) : IFailuresPreprocessor
        {
            public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
            {
                var bad = false;
                foreach (var m in a.GetFailureMessages())
                {
                    if (m.GetSeverity() == FailureSeverity.Warning) { a.DeleteWarning(m); continue; }
                    bad = true;
                    errors.Add(m.GetDescriptionText());
                }
                return bad ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
            }
        }

        public ToolResult Answer(bool stopped = false, string? error = null)
        {
            var sheets = Sheets.Select(s => new
            {
                sheet = s.TargetNumber,
                from = s.SourceNumber,
                changed = s.Done.Sum(v => v.Changed.Count) + s.SheetChanges.Count,
                made = s.Done.Sum(v => v.Made),
                moved = s.Done.Sum(v => v.Moved),
                alreadyAlike = s.Done.Sum(v => v.Same),
                matches = s.Missing.Count == 0 && s.Done.All(v => v.Left.Count == 0) && (CheckOnly ? s.Done.All(v => v.Changed.Count == 0) : true),
                left = BerthSheetCopyMath.Left(s.Missing.Concat(s.Done.SelectMany(v => v.Left.Select(l => $"{v.Target}: {l}")))),
                views = s.Done.Select(v => new
                {
                    view = v.Target, like = v.Source, paired = v.How, fittedOn = v.Fitted, fitMm = Math.Round(v.FitMm, 1),
                    changed = v.Changed.Count > 0 ? BerthSheetCopyMath.Left(v.Changed, 15) : null, made = v.Made, moved = v.Moved,
                }).ToList(),
            }).ToList();
            var matching = sheets.Count(s => s.matches);
            return ToolResult.Ok(new
            {
                checkOnly = CheckOnly,
                stopped = stopped ? "stopped on request; what is listed was done" : null,
                error,
                sheetsMatching = $"{matching} of {sheets.Count}",
                notFound = _unmatched.Count > 0 ? _unmatched : null,
                sheets,
                next = CheckOnly
                    ? "Run it again without check_only to make these sheets like the finished ones in one go."
                    : "What is under 'left' still differs: fix only those (they need a decision or a different element), then look at each sheet once.",
            });
        }
    }
}
