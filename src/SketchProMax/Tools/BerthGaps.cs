using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace SketchProMax.Tools;

/// <summary>
/// The model side of finding what a berth lacks against the other berths (bug 183): every berth's elements (by the
/// "Berth Number" parameter) and every berth sheet's annotations, read once in short steps and kept per model
/// (BerthCompleteness.Ledger); later runs read only what changed since (ChangeTracker.TakeFor). The owner, 30 Dec 2026:
/// "we need finding gaps to be easy as well, we take so long to find a gap given that doing things are very slow".
/// </summary>
internal static class BerthGaps
{
    private const string Who = "berth_gaps";

    private static readonly Dictionary<string, BerthCompleteness.Ledger> Ledgers = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Busy = new(StringComparer.Ordinal);

    /// <summary>Another job is reading this model's berths right now: wait for it, then build on its list.</summary>
    internal sealed class BusyException() : InvalidOperationException("Another job is comparing this model's berths right now.");

    /// <summary>One run: what to read, read in pieces by <see cref="Step"/>, then <see cref="Finish"/>.</summary>
    internal sealed class Run
    {
        private readonly BerthCompleteness.Ledger _ledger;
        private readonly Queue<long> _pending;
        private readonly ChangeTracker_Changes? _taken;
        private readonly string _model;
        public readonly bool Full;
        public readonly int ToRead;
        public int Read { get; private set; }
        public readonly Dictionary<long, (int Berth, int Series)> Owners = new();
        public readonly List<(int Berth, int Series, string What)> Placed = [];
        public readonly Dictionary<(int Berth, int Series), string> Numbers = new();
        /// <summary>Each view on a berth sheet: its sheet, name and berth (berth_gaps inventory, bug 193).</summary>
        public readonly List<BerthInventoryMath.Placed> Views = [];
        /// <summary>Every annotation kept, by the view that owns it (filled at <see cref="Finish"/>).</summary>
        public List<BerthCompleteness.Note> Notes { get; private set; } = [];

        public Run(Document doc)
        {
            _model = Checks.ModelKey(doc);
            lock (Ledgers)
            {
                if (!Busy.Add(_model)) throw new BusyException();
                _ledger = Ledgers.TryGetValue(_model, out var l) ? l : Ledgers[_model] = new BerthCompleteness.Ledger();
            }
            try { (_taken, Full, _pending) = Begin(doc); }
            catch (Exception) { lock (Ledgers) Busy.Remove(_model); throw; }
            ToRead = _pending.Count;
        }

        private (ChangeTracker_Changes?, bool, Queue<long>) Begin(Document doc)
        {
            var changes = _ledger.Complete ? Revit.ChangeTracker.TakeFor(doc, Who) : null;
            var taken = changes is null ? null : new ChangeTracker_Changes(changes);
            Queue<long> pending;
            if (changes is null)
            {
                _ledger.Items.Clear();
                _ledger.Notes.Clear();
                _ledger.Complete = false;
                Revit.ChangeTracker.Watch(doc, Who);
                pending = new Queue<long>(AllIds(doc));
            }
            else
            {
                foreach (var id in changes.Deleted) { _ledger.Set(id, null); _ledger.SetNote(id, null); }
                pending = new Queue<long>(changes.Changed.Where(id => !changes.Deleted.Contains(id)));
            }
            ReadSheets(doc);
            return (taken, changes is null, pending);
        }

        public string Progress => $"{(Full ? "reading every berth" : "reading what changed")}: {Read} of {ToRead}";

        /// <summary>Reads for about <paramref name="budgetMs"/>; true when everything is read.</summary>
        public bool Step(Document doc, int budgetMs)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (_pending.Count > 0)
            {
                var id = _pending.Dequeue();
                Take(doc, id);
                Read++;
                if ((Read & 63) == 0 && clock.ElapsedMilliseconds >= budgetMs) break;
            }
            return _pending.Count == 0;
        }

        /// <summary>The berths' contents; the kept list is complete from now on.</summary>
        public SubmissionFormatTool.Contents Finish()
        {
            _ledger.Complete = true;
            Notes = _ledger.Notes.Values.ToList();
            lock (Ledgers) Busy.Remove(_model);
            return new SubmissionFormatTool.Contents(_ledger.Berths(), _ledger.Sheets(Owners, Placed), Numbers);
        }

        /// <summary>A run that stopped: what it took goes back, and a full read that didn't finish starts again next time.</summary>
        public void Abandon(Document doc)
        {
            if (_taken is { } t) Revit.ChangeTracker.GiveBackFor(doc, Who, t.Changes);
            else _ledger.Complete = false;
            lock (Ledgers) Busy.Remove(_model);
        }

        private void Take(Document doc, long id)
        {
            var e = doc.GetElement(new ElementId(id));
            _ledger.Set(id, null);
            _ledger.SetNote(id, null);
            if (e is null || e is ElementType) return;
            switch (e)
            {
                case IndependentTag or Dimension or TextNote:
                    var type = doc.GetElement(e.GetTypeId()) as ElementType;
                    var typeName = type is null ? "" : (type.FamilyName.Length > 0 ? type.FamilyName + ": " : "") + type.Name;
                    var what = e switch { IndependentTag => "tag: ", SpotDimension => "spot level: ", Dimension => "dimension: ", _ => "text note: " } + typeName;
                    _ledger.SetNote(id, new BerthCompleteness.Note(e.OwnerViewId.Value, what));
                    return;
            }
            if (e.Category is not { CategoryType: CategoryType.Model } category || e.ViewSpecific) return;
            var p = e.LookupParameter(BerthCompleteness.Parameter);
            var berth = BerthCompleteness.NumberOf(p is null ? null : p.StorageType == StorageType.String ? p.AsString() : p.AsValueString());
            if (berth == 0) return;
            var t = doc.GetElement(e.GetTypeId()) as ElementType;
            var kind = category.Name + ": " + (t is null ? "(no type)" : (t.FamilyName.Length > 0 ? t.FamilyName + ": " : "") + t.Name);
            XYZ? at = e.Location switch { LocationPoint lp => lp.Point, LocationCurve lc when lc.Curve.IsBound => lc.Curve.Evaluate(0.5, true), _ => null };
            var box = e.get_BoundingBox(null);
            _ledger.Set(id, new BerthCompleteness.Item(berth, kind, at?.X ?? 0, at?.Y ?? 0, at is not null, e is FamilyInstance && e.Location is LocationPoint,
                box?.Min.X ?? 0, box?.Min.Y ?? 0, box?.Max.X ?? 0, box?.Max.Y ?? 0, box is not null));
        }

        /// <summary>The berth sheets, their views and schedules: few elements, read whole each run.</summary>
        private void ReadSheets(Document doc)
        {
            // Schedules on sheets from one collector of the whole model, by the sheet that owns them. A collector of one sheet's
            // view (FilteredElementCollector(doc, sheetId)) makes Revit draw the sheet and every view on it first: on 30 Dec 2026
            // that drew every berth's sheets in one Revit call that held a big model for over 9 minutes and couldn't be stopped (bug 196).
            var schedules = new FilteredElementCollector(doc).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>()
                .Where(si => !si.IsTitleblockRevisionSchedule).GroupBy(si => si.OwnerViewId.Value).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var sheet in new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>())
            {
                if (sheet.IsPlaceholder || SubmissionFormat.Parse(sheet.SheetNumber) is not { Berth: > 0 } at) continue;
                Numbers[(at.Berth, at.Series)] = sheet.SheetNumber;
                Owners[sheet.Id.Value] = (at.Berth, at.Series);
                foreach (var id in sheet.GetAllPlacedViews())
                {
                    if (doc.GetElement(id) is not View view) continue;
                    Owners[id.Value] = (at.Berth, at.Series);
                    Views.Add(new BerthInventoryMath.Placed(at.Berth, sheet.SheetNumber, sheet.Name, id.Value, view.Name, view.ViewType.ToString()));
                    var title = view.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION)?.AsString() is { Length: > 0 } t ? t : view.Name;
                    Placed.Add((at.Berth, at.Series, "view: " + SheetContentMath.General(title)));
                }
                if (schedules.TryGetValue(sheet.Id.Value, out var onSheet))
                    foreach (var si in onSheet) Placed.Add((at.Berth, at.Series, "schedule: " + SheetContentMath.General(si.Name)));
            }
        }

        /// <summary>The ids to read on a first run: elements with the berth parameter (Revit's own filter), and annotations.</summary>
        private static IEnumerable<long> AllIds(Document doc)
        {
            var ids = new List<long>();
            Parameter? sample = null;
            foreach (var e in new FilteredElementCollector(doc).WhereElementIsNotElementType().WhereElementIsViewIndependent())
                if (e.Category is { CategoryType: CategoryType.Model } && e.LookupParameter(BerthCompleteness.Parameter) is { } p) { sample = p; break; }
            if (sample is not null)
            {
                var model = new FilteredElementCollector(doc).WhereElementIsNotElementType().WhereElementIsViewIndependent();
                try { ids.AddRange(model.WherePasses(new ElementParameterFilter(ParameterFilterRuleFactory.CreateHasValueParameterRule(sample.Id))).ToElementIds().Select(i => i.Value)); }
                catch (Exception) { ids.AddRange(new FilteredElementCollector(doc).WhereElementIsNotElementType().WhereElementIsViewIndependent().ToElementIds().Select(i => i.Value)); }
            }
            ids.AddRange(new FilteredElementCollector(doc).WhereElementIsNotElementType()
                .WherePasses(new ElementMulticlassFilter(new List<Type> { typeof(IndependentTag), typeof(Dimension), typeof(TextNote) })).ToElementIds().Select(i => i.Value));
            return ids;
        }
    }

    /// <summary>Wraps the tracker's changes so the run can give them back.</summary>
    private sealed record ChangeTracker_Changes(Revit.ChangeTracker.Changes Changes);

    /// <summary>Everything at once, in one Revit call (a caller already in its own step).</summary>
    public static SubmissionFormatTool.Contents ReadAll(Document doc)
    {
        var run = new Run(doc);
        try { run.Step(doc, int.MaxValue); }
        catch (Exception) { run.Abandon(doc); throw; }
        return run.Finish();
    }

    /// <summary>In short steps, each its own Revit call, giving way to the user and to other jobs between them.</summary>
    public static async Task<(SubmissionFormatTool.Contents? Contents, Run? Run)> InSteps(Func<bool> stopping, Action<string>? progress, string tool)
    {
        T Named<T>(UIApplication app, Func<T> work)
        {
            Revit.RunningCall.Begin("the chat", tool, app.ActiveUIDocument?.Document?.Title, null);
            try { return work(); }
            finally { Revit.RunningCall.End(); }
        }
        string? model = null;
        Run? run = null;
        for (var tries = 0; run is null; tries++)
        {
            if (stopping()) return (null, null);
            await Revit.GiveWay.WaitAsync(stopping, tool).ConfigureAwait(false);
            run = await App.Dispatcher.InvokeAsync(app => Named(app, () =>
            {
                var doc = app.ActiveUIDocument?.Document ?? throw new InvalidOperationException("No model is open in Revit any more.");
                model = Checks.ModelKey(doc);
                try { return new Run(doc); }
                catch (BusyException) when (tries < 300) { return null; }
            })).ConfigureAwait(false);
            if (run is null) { progress?.Invoke("Waiting for another job comparing the berths"); await Task.Delay(2000).ConfigureAwait(false); }
        }
        try
        {
            for (var done = run.ToRead == 0; !done;)
            {
                if (stopping()) { await Abandon(run).ConfigureAwait(false); return (null, run); }
                await Revit.GiveWay.WaitAsync(stopping, tool).ConfigureAwait(false);
                done = await App.Dispatcher.InvokeAsync(app => Named(app, () =>
                {
                    if (app.ActiveUIDocument?.Document is not { } doc || Checks.ModelKey(doc) != model)
                        throw new InvalidOperationException("Another model is active in Revit now; run it again on that model.");
                    return run.Step(doc, IssueGate.StepBudgetMs);
                })).ConfigureAwait(false);
                progress?.Invoke(run.Progress);
            }
        }
        catch (Exception) { await Abandon(run).ConfigureAwait(false); throw; }
        return (run.Finish(), run);
    }

    private static async Task Abandon(Run run)
    {
        try { await App.Dispatcher.InvokeAsync(app => { if (app.ActiveUIDocument?.Document is { } doc) run.Abandon(doc); return true; }).ConfigureAwait(false); }
        catch (Exception) { /* the next run reads everything */ }
    }
}
