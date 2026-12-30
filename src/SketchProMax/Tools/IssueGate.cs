using System.IO;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using SketchProMax.Settings;

namespace SketchProMax.Tools;

/// <summary>
/// The zero-mistake issue gate on Revit's side: runs check_drawings, spec_check, boq_check and check_model (the tools
/// themselves, through <see cref="Drafting.Call"/>) one after the other with progress and Stop between them
/// (<see cref="CancelPoint"/>), maps each finding to the sheets of the issue set through the views on them, and keeps
/// acceptances per model. The rules (grouping, keys, blocking) are in <see cref="IssueGateMath"/>.
///
/// Used by issue_check (the chat), issue_drawings (it runs the gate first), export_pdf of sheets from the chat (it runs
/// the gate first, see <see cref="ExportPdfTool"/>) and the ribbon (UI/IssueGateWindow), which hands a run it cleared
/// to the issue_drawings call that follows (<see cref="Clear"/> / <see cref="TakeCleared"/>), so the checks don't run twice.
/// </summary>
internal static class IssueGate
{
    /// <summary>The field test's folder for the per-model files (null: %APPDATA%\SketchProMax\issue-gate).</summary>
    internal static string? FolderOverride;

    /// <summary>The self-test lets issue_drawings go ahead with open items (it issues a throwaway sheet); off otherwise.</summary>
    internal static bool TestOverride;

    /// <summary>Whether "allow issue with open items" is on (Settings; off by default).</summary>
    public static bool OverrideAllowed => TestOverride || AgentSettings.Load().AllowIssueWithOpenItems;

    public static string StorePath(Document doc) => Path.Combine(
        FolderOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SketchProMax", "issue-gate"),
        Checks.ModelKey(doc) + ".json");

    /// <summary>One run of the gate: the pass/fail list and how each check ran.</summary>
    internal sealed class Run
    {
        public required string ModelKey;
        public required string Model;
        public required List<IssueGateMath.Sheet> Sheets;
        public List<IssueGateMath.GroupResult> Groups = [];
        public List<(string Tool, string Outcome)> Checks = [];
        public List<string> Notes = [];
        public string? Report;
        public DateTime At = DateTime.Now;
        public bool Blocked => IssueGateMath.Blocked(Groups);
        public IEnumerable<IssueGateMath.Item> Open => Groups.SelectMany(g => g.Items).Where(i => i.Status == IssueGateMath.Status.Open);
        public bool Covers(IEnumerable<string> numbers) => new HashSet<string>(numbers, StringComparer.Ordinal).SetEquals(Sheets.Select(s => s.Number));
    }

    /// <summary>The last run (the ribbon window reads it after running issue_check as a job).</summary>
    internal static Run? Last;

    /// <summary>The sheets of an issue set: the numbers given (or every sheet), optionally only those starting with a prefix.</summary>
    public static List<ViewSheet> Sheets(Document doc, IReadOnlyCollection<string> numbers, string? prefix) =>
        new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Where(s => !s.IsPlaceholder)
            .Where(s => (numbers.Count == 0 || numbers.Contains(s.SheetNumber)) && (prefix is null || s.SheetNumber.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(s => s.SheetNumber).ToList();

    /// <summary>
    /// Runs the four checks for <paramref name="sheets"/>. <paramref name="spec"/> and <paramref name="boq"/> are
    /// remembered for the model when given; otherwise the remembered ones are used. CSVs and the Excel report go to
    /// <paramref name="folder"/>. Throws the bridge's cancel exception when a stop is asked for between checks.
    /// </summary>
    public static Run Check(UIApplication app, IReadOnlyList<ViewSheet> sheets, string? spec, string? boq, string folder)
    {
        var checking = Begin(app, sheets, spec, boq, folder);
        for (var i = 0; i < checking.Count; i++)
        {
            // Read-only: progress per check on the job card; a stop ends the run between checks (nothing to undo).
            if (CancelPoint.Stop("Submit check", i, checking.Count)) CancelPoint.ThrowIfRequested("The submit check did not finish; nothing was submitted.");
            while (!checking.Step(app, i, 0)) { }
        }
        return checking.Finish(app);
    }

    /// <summary>
    /// The same run as <see cref="Check"/>, one check at a time: <see cref="Checking.Step"/> for each (until it says
    /// done), then <see cref="Checking.Finish"/>. A caller that gives each step its own Revit API call (issue_check and
    /// export_pdf from the chat, see <see cref="InSteps"/>) keeps Revit responsive between them.
    /// </summary>
    public static Checking Begin(UIApplication app, IReadOnlyList<ViewSheet> sheets, string? spec, string? boq, string folder)
    {
        var doc = app.ActiveUIDocument.Document;
        var path = StorePath(doc);
        var store = IssueGateStore.Load(path, out var unreadable);
        if (!unreadable && ((spec is not null && spec != store.SpecChecklist) || (boq is not null && boq != store.BoqFile)))
        {
            store.SpecChecklist = spec ?? store.SpecChecklist;
            store.BoqFile = boq ?? store.BoqFile;
            TrySave(store, path);
        }
        Directory.CreateDirectory(folder);
        var run = new Run { ModelKey = Checks.ModelKey(doc), Model = doc.Title, Sheets = sheets.Select(s => new IssueGateMath.Sheet(s.SheetNumber, s.Name, s.Id.Value)).ToList() };
        if (unreadable) run.Notes.Add($"The issue check's file {path} can't be read, so earlier acceptances are not applied (every item shows open) and nothing is saved to it.");
        return new Checking(run, store, spec ?? store.SpecChecklist, boq ?? store.BoqFile, folder);
    }

    /// <summary>
    /// The gate as a job's continuation (the chat's issue_check and export_pdf): every step its own Revit API call, so
    /// Revit answers between them and no step holds it for more than a check (the overlap search goes in parts of about
    /// <see cref="StepBudgetMs"/>). Null when <paramref name="stopping"/> said stop between steps. Each step is named as
    /// the running Sketch ProMax call, so a freeze in it is put down to issue_check, not to Revit's last command.
    /// </summary>
    public static async Task<Run?> InSteps(Func<UIApplication, Checking> begin, Func<bool> stopping, string where = "the chat")
    {
        T Named<T>(UIApplication app, Func<T> work)
        {
            Revit.RunningCall.Begin(where, "issue_check", app.ActiveUIDocument?.Document?.Title, null);
            try { return work(); }
            finally { Revit.RunningCall.End(); }
        }
        var checking = await App.Dispatcher.InvokeAsync(app => Named(app, () => begin(app))).ConfigureAwait(false);
        for (var i = 0; i < checking.Count; i++)
        {
            CancelPoint.Stop("Submit check", i, checking.Count);
            for (var done = false; !done;)
            {
                if (stopping()) return null;
                // Not back to back under the user's hand: wait while they work in Revit (bug 180).
                await Revit.GiveWay.WaitAsync(stopping, "issue_check").ConfigureAwait(false);
                if (stopping()) return null;
                var step = i;
                done = await App.Dispatcher.InvokeAsync(app => Named(app, () => checking.Step(app, step, StepBudgetMs))).ConfigureAwait(false);
            }
        }
        return await App.Dispatcher.InvokeAsync(app => Named(app, () => checking.Finish(app))).ConfigureAwait(false);
    }

    /// <summary>Each check's findings, kept while the model is unchanged, for the next run (any job's) on this Revit.</summary>
    internal static readonly IssueGateReuse Reuse = new();

    /// <summary>How long one step of a check may hold Revit when run in steps (the overlap search of boq_check).</summary>
    public const int StepBudgetMs = 1500;

    /// <summary>One run of the four checks in progress: what each found so far.</summary>
    internal sealed class Checking(Run run, IssueGateStore store, string? spec, string? boq, string folder)
    {
        public readonly Run Run = run;
        private readonly List<IssueGateMath.Finding> _findings = [];
        private DoubleCounting? _overlaps;
        private string? _keyBefore;
        private int _from, _checksFrom, _notesFrom;
        private System.Diagnostics.Stopwatch? _clock;

        public int Count => IssueGateMath.Tools.Length;

        private void Ran(string tool, ToolResult r, List<IssueGateMath.Finding>? found, string? note = null)
        {
            if (r.IsError)
            {
                Run.Checks.Add((tool, "could not run: " + r.Text));
                _findings.Add(new(tool, "not_run", 0, tool, "Could not run: " + r.Text));
                return;
            }
            _findings.AddRange(found ?? []);
            Run.Checks.Add((tool, $"ran: {found?.Count ?? 0} finding(s)" + (note is null ? "" : "; " + note)));
        }

        private static DateTime? Written(string? file)
        {
            try { return !string.IsNullOrWhiteSpace(file) && File.Exists(file) ? File.GetLastWriteTimeUtc(file) : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
        }

        /// <summary>The key check <paramref name="i"/>'s result is kept under now (null: can't be kept).</summary>
        private string? KeyNow(Document doc, int i) => IssueGateReuse.Key(Run.ModelKey, Revit.ChangeTracker.Version(doc), IssueGateMath.Tools[i], i switch
        {
            1 => [(spec, Written(spec))],
            // The overlap search looks in the sheets' plan areas (bug 177), so the sheets are part of what it read.
            2 => [(boq, Written(boq)), ("sheets:" + string.Join(",", Run.Sheets.Select(s => s.Number).OrderBy(n => n, StringComparer.Ordinal)), null)],
            // check_model also reads the exceptions saved for this model (check_model save_exceptions).
            3 => [(CheckModelTool.ExceptionsFile(doc), Written(CheckModelTool.ExceptionsFile(doc)))],
            _ => [],
        });

        /// <summary>
        /// Runs check <paramref name="i"/> (0-based, in <see cref="IssueGateMath.Tools"/> order), or the next part of it.
        /// True when the check is done. <paramref name="budgetMs"/> 0 runs it to the end in this call; otherwise the
        /// overlap search of boq_check (the long part on a big model) stops after about that long and goes on at the
        /// next call. A result kept from an earlier run on the unchanged model is used instead (<see cref="Reuse"/>).
        /// On Revit's thread.
        /// </summary>
        public bool Step(UIApplication app, int i, int budgetMs)
        {
            var doc = app.ActiveUIDocument.Document;
            var tool = IssueGateMath.Tools[i];
            if (_overlaps is null)
            {
                Bridge.Jobs.Report($"Submit check: {tool} ({i + 1} of {Count})");
                _keyBefore = KeyNow(doc, i);
                if (Reuse.Find(Run.ModelKey, tool, _keyBefore, DateTime.Now) is { } kept)
                {
                    _findings.AddRange(kept.Findings);
                    Run.Checks.Add((tool, kept.Outcome + $" (kept from {kept.At:HH:mm}: the model has not changed since)"));
                    Run.Notes.AddRange(kept.Notes.Where(n => !Run.Notes.Contains(n)));
                    return true;
                }
                (_from, _checksFrom, _notesFrom) = (_findings.Count, Run.Checks.Count, Run.Notes.Count);
                _clock = System.Diagnostics.Stopwatch.StartNew();
            }
            // One check crashing must not take the gate down: it shows as a check that could not run, which blocks.
            try
            {
                switch (i)
                {
                    case 0: { var t = new CheckDrawingsTool(); Ran(t.Name, Drafting.Call(app, t, new { folder }), t.Found); break; }
                    case 1:
                    {
                        var t = new SpecCheckTool();
                        if (string.IsNullOrWhiteSpace(spec) || !File.Exists(spec))
                        {
                            var why = string.IsNullOrWhiteSpace(spec) ? "no spec checklist is set for this model" : $"the spec checklist {spec} is not there";
                            Run.Checks.Add((t.Name, "not run: " + why));
                            _findings.Add(new(t.Name, "not_run", 0, "spec checklist",
                                $"Not run: {why}. Give spec_checklist (a JSON checklist saved by spec_check save_as), or accept this item with a reason."));
                        }
                        else Ran(t.Name, Drafting.Call(app, t, new { checklist_file = spec, folder }), t.Found);
                        break;
                    }
                    case 2:
                        if (!BoqStep(app, doc, budgetMs)) return false;
                        break;
                    default: { var t = new CheckModelTool(); Ran(t.Name, Drafting.Call(app, t, new { folder }), t.Found); break; }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !Fatal(ex))
            {
                _overlaps = null;
                Ran(tool, ToolResult.Error($"{ex.GetType().Name}: {ex.Message}{Where(ex)}"), null);
            }
            Done(doc, i);
            return true;
        }

        /// <summary>boq_check: the BOQ items at once, then the overlap search in parts. True when done.</summary>
        private bool BoqStep(UIApplication app, Document doc, int budgetMs)
        {
            var t = new BoqCheckTool();
            if (_overlaps is null)
            {
                var file = !string.IsNullOrWhiteSpace(boq) && File.Exists(boq) ? boq : null;
                if (file is null) Run.Notes.Add("BOQ items not compared: no BOQ file is set for this model (boq_file); double counting was checked.");
                // The items here; the double counting below, so it can go in parts.
                var r = Drafting.Call(app, t, file is null ? new { folder, double_counting = false } : (object)new { boq_file = file, folder, double_counting = false });
                if (r.IsError) { Ran(t.Name, r, null); return true; }
                _boqFound = t.Found ?? [];
                _boqNote = file is null ? "double counting only (no BOQ file)" : null;
                // Only where the sheets' plans look (bug 177): the issue of one berth searched every berth's concrete.
                _overlaps = DoubleCounting.Start(doc, DoubleCounting.SheetAreas(doc, Run.Sheets.Select(s => s.Id)));
                if (budgetMs > 0) return false; // the first part of the search in the next call
            }
            var done = _overlaps.Advance(budgetMs);
            if (!done)
            {
                Bridge.Jobs.Report($"Submit check: boq_check double counting, {_overlaps.Reached:N0} of {_overlaps.Count:N0} elements (3 of {Count})");
                return false;
            }
            var found = _boqFound.Concat(_overlaps.Findings(t.Name)).ToList();
            var skipped = _overlaps.SkippedInPlace > 0 ? $"{_overlaps.SkippedInPlace} in-place element(s) not checked for overlap" : null;
            var area = _overlaps.OutsideArea > 0 ? $"double counting looked where these sheets' plans show ({_overlaps.Count} concrete elements; {_overlaps.OutsideArea} elsewhere in the model left out)" : null;
            _overlaps = null;
            Ran(t.Name, ToolResult.Ok(new { }), found, string.Join("; ", new[] { _boqNote, skipped, area }.Where(x => x is not null)) is { Length: > 0 } n ? n : null);
            return true;
        }

        private List<IssueGateMath.Finding> _boqFound = [];
        private string? _boqNote;

        /// <summary>A check ended: kept for later runs if the model didn't change while it ran; a long one is logged.</summary>
        private void Done(Document doc, int i)
        {
            var tool = IssueGateMath.Tools[i];
            var outcome = Run.Checks.Skip(_checksFrom).Where(c => c.Tool == tool).Select(c => c.Outcome).LastOrDefault() ?? "ran";
            if (!outcome.StartsWith("could not run", StringComparison.Ordinal))
                Reuse.Keep(Run.ModelKey, tool, _keyBefore, KeyNow(doc, i),
                    new IssueGateReuse.Kept("", _findings.Skip(_from).ToList(), outcome, Run.Notes.Skip(_notesFrom).ToList(), DateTime.Now));
            if (_clock is { Elapsed.TotalSeconds: >= 10 } c)
                ActivityLog.Note("issue_check_slow", $"The issue check's {tool} took {c.Elapsed.TotalSeconds:0} s on '{Run.Model}'");
            _clock = null;
        }

        /// <summary>Maps the findings to the sheets, groups them with the acceptances and writes the report. On Revit's thread.</summary>
        public Run Finish(UIApplication app)
        {
            var doc = app.ActiveUIDocument.Document;
            Bridge.JobFeed.Item("Submit check", Count, Count, "");
            var where = SheetsByView(doc);
            var mapped = _findings.Select(f => f with { Sheets = SheetsOf(doc, where, f.ElementId) }).ToList();
            Run.Groups = IssueGateMath.Group(mapped, Run.Sheets, store.Accepted);
            Run.Report = WriteReport(Run, folder);
            Last = Run;
            return Run;
        }
    }

    private static bool Fatal(Exception ex) => ex is OutOfMemoryException or StackOverflowException or AccessViolationException;

    /// <summary>The first frame of the add-in's own code a crash came from, for the report (empty when there is none).</summary>
    internal static string Where(Exception ex)
    {
        var frame = ex.StackTrace?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Contains("SketchProMax."));
        return frame is null ? "" : $" ({frame})";
    }

    /// <summary>Accepts items of a run with a reason (kept with the model) and updates the run's list. Returns how many.</summary>
    public static int Accept(Document doc, Run run, IEnumerable<IssueGateMath.Item> items, string reason)
    {
        var path = StorePath(doc);
        var store = IssueGateStore.ForUpdate(path);
        var n = IssueGateMath.Accept(store.Accepted, items, reason, Environment.UserName, DateTime.Now);
        store.Save(path);
        run.Groups = IssueGateMath.Regroup(run.Groups, store.Accepted);
        return n;
    }

    /// <summary>Puts accepted items back to open.</summary>
    public static int Unaccept(Document doc, Run run, IEnumerable<string> keys)
    {
        var path = StorePath(doc);
        var store = IssueGateStore.ForUpdate(path);
        var n = IssueGateMath.Unaccept(store.Accepted, keys);
        if (n > 0) store.Save(path);
        run.Groups = IssueGateMath.Regroup(run.Groups, store.Accepted);
        return n;
    }

    /// <summary>Adds a line to the model's issue history.</summary>
    public static void Record(Document doc, IssueGateMath.IssueRecord record)
    {
        var path = StorePath(doc);
        var store = IssueGateStore.Load(path, out var unreadable);
        if (unreadable) return; // never save over a file that couldn't be read (the transmittal still has the record)
        store.Issues.Add(record);
        TrySave(store, path);
    }

    private static void TrySave(IssueGateStore store, string path)
    {
        try { store.Save(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* remembered inputs are a convenience */ }
    }

    // ---- Handing a cleared run from the ribbon window to issue_drawings ------------------------------------------------

    private static (Run Run, string? OverrideReason, DateTime At)? _cleared;

    /// <summary>The ribbon window cleared this run (or let it through with a reason): the next issue_drawings on the same sheets uses it.</summary>
    public static void Clear(Run run, string? overrideReason) => _cleared = (run, overrideReason, DateTime.Now);

    /// <summary>Drops a cleared run the ribbon flow did not use (its form was cancelled, or the tool didn't start), so a later call can't pick it up.</summary>
    public static void Discard() => _cleared = null;

    /// <summary>The cleared run for these sheets of this model, once, when it is less than ten minutes old.</summary>
    public static (Run Run, string? OverrideReason)? TakeCleared(Document doc, IEnumerable<string> numbers)
    {
        var c = _cleared;
        _cleared = null;
        if (c is not { } v || v.Run.ModelKey != Checks.ModelKey(doc) || !v.Run.Covers(numbers) || DateTime.Now - v.At > TimeSpan.FromMinutes(10)) return null;
        return (v.Run, v.OverrideReason);
    }

    // ---- Mapping and the report ----------------------------------------------------------------------------------------

    /// <summary>Each sheet and each view placed on a sheet, with the sheet numbers it is on (a legend can be on several).</summary>
    private static Dictionary<long, List<string>> SheetsByView(Document doc)
    {
        var map = new Dictionary<long, List<string>>();
        void Add(long id, string number)
        {
            if (!map.TryGetValue(id, out var list)) map[id] = list = [];
            if (!list.Contains(number)) list.Add(number);
        }
        foreach (var s in new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Where(s => !s.IsPlaceholder))
        {
            Add(s.Id.Value, s.SheetNumber);
            foreach (var v in s.GetAllPlacedViews()) Add(v.Value, s.SheetNumber);
        }
        return map;
    }

    /// <summary>
    /// The sheets a finding is on: a sheet itself; a view on sheets; an element drawn in such a view (a dimension, a
    /// text note). Model elements, views on no sheet and findings with no element are model-wide (none).
    /// </summary>
    private static IReadOnlyList<string> SheetsOf(Document doc, Dictionary<long, List<string>> where, long id)
    {
        if (id <= 0) return [];
        if (where.TryGetValue(id, out var direct)) return direct;
        var e = doc.GetElement(new ElementId(id));
        if (e is null || e.OwnerViewId == ElementId.InvalidElementId) return [];
        return where.TryGetValue(e.OwnerViewId.Value, out var owner) ? owner : [];
    }

    private static string? WriteReport(Run run, string folder)
    {
        var file = Path.Combine(folder, $"{run.Model} - Issue check {run.At:yyyy-MM-dd HHmm}.xlsx");
        try
        {
            Xlsx.Write(file, IssueGateMath.ReportSheets(run.Groups, run.Checks));
            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            run.Notes.Add($"The Excel report was not written: {ex.Message}");
            return null;
        }
    }

    /// <summary>The chat's result for a run: verdict, sheets with their open items and keys, how the checks ran, the report.</summary>
    public static object Chat(Run run, object? extra = null) => new
    {
        gate = IssueGateMath.Chat(run.Groups),
        checks = run.Checks.Select(c => new { tool = c.Tool, outcome = c.Outcome }),
        notes = run.Notes.Count > 0 ? run.Notes : null,
        report = run.Report,
        extra,
        next = run.Blocked
            ? "Show the user the open items per sheet. For each: fix it in the model and run issue_check again, or (only when the user gives a reason) " +
              "accept it with issue_check accept [{key, reason}]. issue_drawings, and export_pdf of these sheets, stay blocked until none is open."
            : "Clear: issue_drawings (or export_pdf of these sheets) can go ahead.",
    };
}

public sealed class IssueCheckTool : IRevitTool
{
    public string Name => "issue_check";
    public string Description =>
        "The zero-mistake check before an issue: runs check_drawings, spec_check, boq_check and check_model together and " +
        "gives one pass/fail list per sheet of the issue set (each finding mapped to its sheet through the views on it; " +
        "model-wide findings under 'Model'). The issue is blocked until every open item is fixed (run this again) or accepted " +
        "with the user's reason (accept: key + reason). Acceptances are kept with this model and come back when the finding " +
        "changes. issue_drawings runs this first. The spec checklist and BOQ file are remembered per model. Writes the " +
        "pass/fail report to Excel. Reads the model only.";
    public string PropertiesJson => """
    {
      "sheet_numbers": {"type": "array", "items": {"type": "string"}, "description": "The issue set (default: every sheet)."},
      "number_starts_with": {"type": "string"},
      "spec_checklist": {"type": "string", "description": "spec_check's saved checklist (JSON); remembered for this model."},
      "boq_file": {"type": "string", "description": "BOQ (CSV or .xlsx) for boq_check; remembered for this model. Without one, only double counting is checked."},
      "accept": {"type": "array", "items": {"type": "object", "properties": {"key": {"type": "string"}, "reason": {"type": "string"}}, "required": ["key", "reason"]}, "description": "Open items the user accepts, by key, each with the user's reason."},
      "unaccept": {"type": "array", "items": {"type": "string"}, "description": "Keys of accepted items to open again."},
      "folder": {"type": "string", "description": "Where the report and the checks' CSVs go (default Documents\\SketchProMax\\Issue check)."}
    }
    """;
    public string[] Required => [];
    public bool ModifiesModel => false;

    public ToolResult Execute(UIApplication app, ToolArgs args)
    {
        var doc = app.ActiveUIDocument.Document;
        var sheets = IssueGate.Sheets(doc, args.StringList("sheet_numbers"), args.OptString("number_starts_with"));
        if (sheets.Count == 0) return ToolResult.Error("No sheets match. Give sheet_numbers or number_starts_with of the issue set.");
        var folder = OutputPaths.Checked(args.OptString("folder")) ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SketchProMax", "Issue check");
        // From the chat: each check (and each part of the overlap search) its own Revit API call, so Revit stays usable
        // while it runs (bug 160: in one call it held Revit 4.5 minutes at a time on a berths model).
        if (Bridge.Jobs.CanContinue(Name) is { } job)
        {
            var chat = Bridge.Approvals.Call?.Chat;
            var ids = sheets.Select(s => s.Id).ToList();
            job.ReadsInSteps = true; // the other jobs' calls run between its steps (bug 176)
            job.Continuation = InSteps(job, chat, ids, args, folder);
            Bridge.Jobs.Report($"Submit check ({sheets.Count} sheet(s))");
            return ToolResult.Ok(new
            {
                status = "checking", job = job.Id, sheets = sheets.Count,
                next = $"The four checks run one by one, and Revit stays usable meanwhile. Call wait_for_job (job_id {job.Id}) for the result.",
            });
        }
        return Answer(doc, IssueGate.Check(app, sheets, args.OptString("spec_checklist"), args.OptString("boq_file"), folder), args);
    }

    /// <summary>The chat's issue check as the job's continuation; ends the job.</summary>
    private async Task<ToolResult> InSteps(Bridge.Job job, Bridge.JobControl? chat, List<ElementId> ids, ToolArgs args, string folder)
    {
        try
        {
            var run = await IssueGate.InSteps(app =>
            {
                var doc = app.ActiveUIDocument?.Document ?? throw new InvalidOperationException("No model is open in Revit any more.");
                var sheets = ids.Select(id => doc.GetElement(id)).OfType<ViewSheet>().ToList();
                if (sheets.Count != ids.Count) throw new InvalidOperationException("A sheet of the issue set was deleted, or another model is active now.");
                return IssueGate.Begin(app, sheets, args.OptString("spec_checklist"), args.OptString("boq_file"), folder);
            }, () => job.CancelRequested || chat?.Halting == true).ConfigureAwait(false);
            if (run is null) return ToolResult.Error($"{CancelPoint.Stopped}. The issue check did not finish.");
            return await App.Dispatcher.InvokeAsync(app => Answer(app.ActiveUIDocument.Document, run, args)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return ToolResult.Error($"The issue check stopped ({ex.GetType().Name}: {ex.Message}).");
        }
        finally
        {
            job.Finished = DateTime.UtcNow;
            if (Bridge.Jobs.Running == job) Bridge.Jobs.Running = null;
        }
    }

    /// <summary>Applies the acceptances asked for and gives the chat its answer. On Revit's thread.</summary>
    private static ToolResult Answer(Document doc, IssueGate.Run run, ToolArgs args)
    {
        var unknown = new List<string>();
        var accepted = 0;
        if (args.StringList("unaccept") is { Count: > 0 } reopen) IssueGate.Unaccept(doc, run, reopen);
        var byKey = run.Groups.SelectMany(g => g.Items).GroupBy(i => i.Key).ToDictionary(g => g.Key, g => g.First());
        // Every reason is checked before any is saved, so a missing one really leaves nothing accepted.
        var wanted = new List<(IssueGateMath.Item Item, string Reason)>();
        foreach (var a in args.Array("accept"))
        {
            var key = a.ValueKind == JsonValueKind.Object && a.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() ?? "" : "";
            var reason = a.ValueKind == JsonValueKind.Object && a.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";
            if (!byKey.TryGetValue(key, out var item)) { unknown.Add(key); continue; }
            if (string.IsNullOrWhiteSpace(reason)) return ToolResult.Error($"Item {key} needs the user's reason to be accepted. Nothing was accepted.");
            wanted.Add((item, reason.Trim()));
        }
        foreach (var w in wanted) accepted += IssueGate.Accept(doc, run, [w.Item], w.Reason);
        if (accepted > 0 && run.Report is { } report)
        {
            try { Xlsx.Write(report, IssueGateMath.ReportSheets(run.Groups, run.Checks)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { run.Notes.Add($"The report was not updated: {ex.Message}"); }
        }
        return ToolResult.Ok(IssueGate.Chat(run, accepted > 0 || unknown.Count > 0
            ? new { acceptedNow = accepted, unknownKeys = unknown.Count > 0 ? unknown : null }
            : null));
    }
}
