using System.Collections.Concurrent;
using System.IO;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using SketchProMax.Settings;
using M = SketchProMax.Revit.ChangeFileMath;

namespace SketchProMax.Revit;

/// <summary>
/// Writes each open model's change file (format and rules: <see cref="ChangeFileMath"/>; playing it back:
/// <see cref="ChangeReplay"/>). Nothing here saves or changes the model, and nothing waits on Revit's thread for the
/// disk: DocumentChanged only notes which elements changed; at the next idle moments their states are read, a few
/// hundred at a time, and a background thread appends the lines. Deleted elements are written at once, by the
/// UniqueId noted for them (Revit can't tell it once they are gone): after a model opens, its elements' UniqueIds are
/// noted a few milliseconds at a time (<see cref="ChangeFileMath.KnownIds"/>), so a deletion always names what was
/// deleted. A family loaded after the last save is copied next to the file, so a replay can load it again.
/// </summary>
internal static class ChangeFile
{
    private sealed class Model
    {
        public string Path = "", Folder = "", Central = "";
        public readonly HashSet<long> Pending = [];
        public bool Incoming;
        /// <summary>Elements made since the last save (marked New, so only they are made again when missing).</summary>
        public readonly HashSet<long> Added = [];
        /// <summary>The views open, as last written (a line only when they change), and whether the file has lines since the last save.</summary>
        public M.Line? Views;
        public string? ViewsKey;
        public bool Started;
        /// <summary>The values last written for each element, so a later line holds only what changed.</summary>
        public readonly Dictionary<long, Dictionary<string, string>> Written = [];
        /// <summary>The UniqueId of each element seen (noted after opening, read, added or selected), so a deletion can still name it.</summary>
        public readonly M.KnownIds Known = new();
        /// <summary>Noting the model's elements: the ids still to look at (null before the listing), whether it is done, and the highest id listed.</summary>
        public Queue<long>? ToIndex;
        public bool Indexed;
        public long IndexedUpTo;
        /// <summary>Families loaded since the last save, waiting for their copy next to the file (and how often each was tried).</summary>
        public readonly Queue<long> Families = new();
        public readonly Dictionary<long, int> FamilyTries = [];
        /// <summary>Families loaded again over themselves since the last save (seen by the name of Revit's own step), so their new file is kept too.</summary>
        public readonly HashSet<long> Reloaded = [];
        /// <summary>New elements waiting for their copy in the kept-elements project, and whether copies stopped for the session (one took too long).</summary>
        public readonly HashSet<long> Keeps = [];
        /// <summary>The project units as last seen (<see cref="ChangeSettings.Units"/>): Revit names no element of their own when they change.</summary>
        public string? Units;
        public bool KeepOff;
        /// <summary>
        /// What each group type is made of (<see cref="ChangeExtras.GroupShape"/>), by the type's id: as the model had it
        /// (Unique null: noted after opening or at a save), or as edited since, with the group whose copy is kept.
        /// </summary>
        public readonly Dictionary<long, (string Shape, string? Unique)> GroupShapes = [];
        public int LastKeep = unchecked(Environment.TickCount - M.KeepEveryMs);
        /// <summary>The go of copying into the kept-elements project that is running (a step at each idle moment), the elements it has still to copy, and whether a save made it unneeded.</summary>
        public ChangeKeeper.Go? KeepGo;
        public readonly Queue<long> KeepTodo = new();
        public bool KeepDrop;
        /// <summary>The elements selected while each view was the active one (what Hide in View and Override Graphics act on): looked at when the view's graphics are read.</summary>
        public readonly Dictionary<long, HashSet<long>> Touched = [];
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Model> Models = new(StringComparer.OrdinalIgnoreCase);
    private const int KnownCap = 200_000;
    private const int MaxTouched = 500;
    /// <summary>A changed element that was in the model already is kept as a copy only when few changed together (a hand edit, not a tool's batch).</summary>
    private const int KeepChangedUpTo = 25;
    // Documents being closed (Revit's id for the closing, to the model's path): forgotten only once Revit says it closed.
    private static readonly Dictionary<int, string> Closing = [];
    private static readonly BlockingCollection<Action> Disk = new();
    private static Thread? _writer;
    private static Autodesk.Revit.ApplicationServices.Application? _app;
    private static UIApplication? _ui;
    private static bool _on = true;
    private static int _lastSettings, _lastViews;

    /// <summary>For the field test: where the folders go instead of Documents (and models in the temp folder count).</summary>
    internal static string? RootForTest;

    /// <summary>For the field test: keep the file even when Settings turned it off.</summary>
    internal static bool ForceForTest;

    private static bool On => _on || ForceForTest;

    public static string Root => RootForTest ?? M.Root;

    public static void Start(UIApplication app)
    {
        if (_app is not null) return;
        _ui = app;
        _app = app.Application;
        ReadSettings();
        if (_writer is not { IsAlive: true })
        {
            _writer = new Thread(() => { foreach (var write in Disk.GetConsumingEnumerable()) { try { write(); } catch (Exception ex) { LifelineBugs.Note("write", "a change couldn't be written to the change file", null, ex); } } })
            { IsBackground = true, Name = "Sketch ProMax change file", Priority = ThreadPriority.BelowNormal };
            _writer.Start();
        }
        _app.DocumentChanged += OnChanged;
        _app.DocumentOpened += OnOpened;
        _app.DocumentClosing += OnClosing;
        _app.DocumentClosed += OnClosed;
        _app.DocumentSaved += OnSaved;
        _app.DocumentSavedAs += OnSavedAs;
        _app.DocumentSynchronizingWithCentral += OnSyncing;
        _app.DocumentSynchronizedWithCentral += OnSynced;
        _app.DocumentReloadingLatest += OnReloading;
        _app.DocumentReloadedLatest += OnReloaded;
        try { app.SelectionChanged += OnSelection; } catch (Exception) { /* deletions of elements never read are named by id only */ }
        RevitDispatcher.Idle += OnIdle;
        // Models already open (a newer core switched to while Revit runs): their file carries on.
        try { foreach (Document doc in _app.Documents) Track(doc, opened: false); } catch (Exception) { }
    }

    public static void Stop()
    {
        if (_app is not { } app) return;
        RevitDispatcher.Idle -= OnIdle;
        try
        {
            app.DocumentChanged -= OnChanged;
            app.DocumentOpened -= OnOpened;
            app.DocumentClosing -= OnClosing;
            app.DocumentClosed -= OnClosed;
            app.DocumentSaved -= OnSaved;
            app.DocumentSavedAs -= OnSavedAs;
            app.DocumentSynchronizingWithCentral -= OnSyncing;
            app.DocumentSynchronizedWithCentral -= OnSynced;
            app.DocumentReloadingLatest -= OnReloading;
            app.DocumentReloadedLatest -= OnReloaded;
            if (_ui is { } ui) ui.SelectionChanged -= OnSelection;
        }
        catch (Exception) { }
        // What was noted but not read yet is read now, while the models are still open.
        try { foreach (Document doc in app.Documents) ReadPending(doc, int.MaxValue); } catch (Exception) { }
        // A go of copies running (a newer core takes over): what it copied is saved and its project closed.
        try { foreach (Document doc in app.Documents) if (For(doc) is { KeepGo: not null } model) EndKeepGo(doc, model, save: true); } catch (Exception) { }
        _app = null;
        _ui = null;
        lock (Gate) { Models.Clear(); Closing.Clear(); }
        Flush(TimeSpan.FromSeconds(3));
    }

    public static void ReadSettings()
    {
        _on = AgentSettings.Load().ChangeFile;
        _lastSettings = Environment.TickCount;
    }

    // ---- Files ----------------------------------------------------------------------------------------------------------

    private static string PathOf(Document doc)
    {
        try { return doc.PathName ?? ""; }
        catch (Exception) { return ""; }
    }

    private static bool Watched(Document doc, out string path)
    {
        path = "";
        try
        {
            if (!doc.IsValidObject || doc.IsFamilyDocument || doc.IsLinked) return false;
            path = PathOf(doc);
            if (path.Length == 0 || ChangeKeeper.Is(path)) return false;
            // The field test's own throwaway projects stay out of Documents.
            if (RootForTest is null && path.StartsWith(System.IO.Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
        catch (Exception) { return false; }
    }

    private static Model? For(Document doc)
    {
        if (!Watched(doc, out var path)) return null;
        lock (Gate) return Models.TryGetValue(path, out var model) ? model : null;
    }

    /// <summary>For the field test: watch <paramref name="doc"/> (its folder under <see cref="RootForTest"/>), read what changed now, and stop watching.</summary>
    internal static void TrackForTest(Document doc) => Track(doc, opened: false);

    /// <summary>How many elements have changed since the model's last save, as Lifeline has them (0 for a model it doesn't watch).</summary>
    public static int ChangedCount(Document doc)
    {
        if (For(doc) is not { } model) return 0;
        lock (Gate) return model.Written.Count + model.Pending.Count;
    }

    internal static void ReadNow(Document doc)
    {
        // What a read queues for the next one (project information, for the project units) is read too.
        for (var round = 0; round < 4 && ReadPending(doc, int.MaxValue); round++) { }
    }

    internal static void ForgetForTest(Document doc)
    {
        if (For(doc) is { } model) lock (Gate) Models.Remove(model.Path);
    }

    public static string FolderFor(string modelPath) => System.IO.Path.Combine(Root, M.FolderName(modelPath));

    public static string CurrentFor(string modelPath) => System.IO.Path.Combine(FolderFor(modelPath), M.CurrentName);

    /// <summary>The open models watched and their current change files (for the Rescue window, off Revit's thread).</summary>
    public static List<(string Model, string File)> CurrentFiles()
    {
        lock (Gate) return Models.Values.Select(m => (m.Path, System.IO.Path.Combine(m.Folder, M.CurrentName))).ToList();
    }

    private static void Track(Document doc, bool opened)
    {
        if (!Watched(doc, out var path)) return;
        var central = CentralOf(doc);
        Model model;
        lock (Gate)
        {
            // Opened again after a close Revit never reported as finished: a fresh start, not the closed model's state.
            var stale = opened ? Closing.Where(c => string.Equals(c.Value, path, StringComparison.OrdinalIgnoreCase)).Select(c => c.Key).ToList() : [];
            foreach (var id in stale) { Closing.Remove(id); Models.Remove(path); }
            // Opened twice (a new local is saved as, then opened): the model watched already carries on.
            if (opened && Models.TryGetValue(path, out var known)) model = known;
            else Models[path] = model = new Model { Path = path, Folder = FolderFor(path), Central = central };
        }
        if (model.Units is null) model.Units = ChangeSettings.Units(doc);
        // Opened: a file left from before (Revit closed by itself, or closed without saving) is kept with its time.
        if (opened) Queue(() => KeepLeftover(model));
        // Carried on (a newer core while Revit runs): what the file marks as made in the session stays marked.
        else SeedAdded(model);
    }

    private static void SeedAdded(Model model)
    {
        try
        {
            var current = System.IO.Path.Combine(model.Folder, M.CurrentName);
            if (!File.Exists(current)) return;
            var ids = M.Read(ReadLines(current)).Elements.Where(l => l.New && l.Id != 0).Select(l => l.Id).ToList();
            lock (Gate) foreach (var id in ids) if (model.Added.Count < KnownCap) model.Added.Add(id);
        }
        catch (Exception) { }
    }

    /// <summary>The energy model and analysis results (spaces, surfaces, constructions, display styles): Revit makes and
    /// remakes thousands of them by itself, so they are never written or replayed.</summary>
    internal static bool IsAnalysis(long categoryId) => AnalysisCategories.Contains(categoryId);

    private static readonly HashSet<long> AnalysisCategories =
    [
        (long)BuiltInCategory.OST_AnalyticSpaces, (long)BuiltInCategory.OST_AnalyticSurfaces, (long)BuiltInCategory.OST_EAConstructions,
        (long)BuiltInCategory.OST_AnalysisDisplayStyle, (long)BuiltInCategory.OST_AnalysisResults, (long)BuiltInCategory.OST_MassZone,
    ];

    private static void KeepLeftover(Model model)
    {
        var kept = new List<string>();
        if (Keep(model.Folder) is { } own) kept.Add(own);
        // A new local of the same central (another file name or folder): its file left from last time is this model's too.
        if (model.Central.Length > 0 && Directory.Exists(Root))
            foreach (var dir in Directory.GetDirectories(Root))
            {
                if (string.Equals(dir, model.Folder, StringComparison.OrdinalIgnoreCase)) continue;
                var current = System.IO.Path.Combine(dir, M.CurrentName);
                if (!File.Exists(current)) continue;
                var head = M.Read(ReadLines(current));
                if (!string.Equals(head.Central, model.Central, StringComparison.OrdinalIgnoreCase)) continue;
                bool open;
                lock (Gate) open = head.Model is { } other && Models.ContainsKey(other);
                if (!open && Keep(dir) is { } theirs) kept.Add(theirs);
            }
        if (kept.Count == 0) return;
        var newest = kept.OrderByDescending(File.GetLastWriteTime).First();
        // Shown once the model is open: Revit closed by itself last time, or the model was closed without saving.
        App.Dispatcher.Later(() => UI.RecoverWindow.OfferLeftover(newest));
    }

    /// <summary>The folder's file from last time, kept as "not saved" with its time (an empty one is deleted); null when there is none.</summary>
    private static string? Keep(string folder)
    {
        var current = System.IO.Path.Combine(folder, M.CurrentName);
        if (!File.Exists(current)) return null;
        if (!M.Read(ReadLines(current)).Any) { File.Delete(current); return null; }
        var kept = System.IO.Path.Combine(folder, M.LeftoverName(File.GetLastWriteTime(current)));
        if (File.Exists(kept)) File.Delete(kept);
        File.Move(current, kept);
        Drop(M.MadeMapName(current));
        foreach (var old in M.LeftoversToDelete(Directory.GetFiles(folder, "*.txt")))
            try { File.Delete(old); Drop(M.MadeMapName(old)); } catch (Exception) { }
        TidyFamilies(folder);
        return kept;
    }

    /// <summary>
    /// The files a model's changes may need bringing back from (its own folder, and other locals of the same central): those
    /// left when it closed without saving, and the one cleared at the last save, newest first. Files already replayed are
    /// left out.
    /// </summary>
    public static List<string> LeftoversFor(string modelPath, string central)
    {
        var found = new List<string>();
        try
        {
            if (!Directory.Exists(Root)) return found;
            var own = FolderFor(modelPath);
            foreach (var dir in Directory.GetDirectories(Root))
            {
                var mine = string.Equals(dir, own, StringComparison.OrdinalIgnoreCase);
                foreach (var file in Directory.GetFiles(dir, "*.txt"))
                {
                    if (M.LeftoverTime(file) is null && M.ReplayedTime(file) is null && !string.Equals(System.IO.Path.GetFileName(file), M.LastSaveName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (mine) { found.Add(file); continue; }
                    if (central.Length == 0) break;
                    var head = M.Read(ReadLines(file));
                    if (string.Equals(head.Central, central, StringComparison.OrdinalIgnoreCase)) found.Add(file);
                    else break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return found.OrderByDescending(File.GetLastWriteTime).ToList();
    }

    private static void Drop(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Kept families that no change file of the folder names any more are deleted.</summary>
    private static void TidyFamilies(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                ChangeKeeper.Tidy(folder, Directory.GetFiles(folder, "*.txt").Where(f => !string.Equals(System.IO.Path.GetFileName(f), M.KeptMapName, StringComparison.OrdinalIgnoreCase))
                    .Select(f => string.Join("\n", ReadLines(f).Where(l => l.Contains("\"kept\":")))));
            var families = System.IO.Path.Combine(folder, M.FamiliesFolder);
            if (!Directory.Exists(families)) return;
            var texts = Directory.GetFiles(folder, "*.txt").Select(f => string.Join("\n", ReadLines(f).Where(l => l.Contains("\"file\":"))));
            foreach (var old in M.FamiliesToDelete(Directory.GetFiles(families), texts)) Drop(old);
            if (Directory.GetFileSystemEntries(families).Length == 0) Directory.Delete(families);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Where a change file's kept families are: the "families" folder next to it.</summary>
    public static string FamiliesFolderOf(string changeFile) => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(changeFile) ?? "", M.FamiliesFolder);

    /// <summary>What earlier replays of <paramref name="file"/> made again (old UniqueId to new), so playing it again doesn't make them twice.</summary>
    public static Dictionary<string, string> ReadMade(string file)
    {
        try
        {
            var map = M.MadeMapName(file);
            return File.Exists(map) ? M.ParseMade(File.ReadAllLines(map)) : new(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(StringComparer.Ordinal); }
    }

    public static void WriteMade(string file, IReadOnlyDictionary<string, string> map)
    {
        try { if (map.Count > 0) File.WriteAllLines(M.MadeMapName(file), M.WriteMade(map)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A file replayed in full: renamed so it isn't offered again (still in the folder, as "replayed ...", with its time).</summary>
    public static void MarkReplayed(string file)
    {
        try
        {
            // The file being written now stays where it is; one replayed already keeps its name (it can be replayed again).
            if (string.Equals(System.IO.Path.GetFileName(file), M.CurrentName, StringComparison.OrdinalIgnoreCase) || M.ReplayedTime(file) is not null) return;
            var at = M.LeftoverTime(file) ?? File.GetLastWriteTime(file);
            var to = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(file)!, M.ReplayedName(at));
            if (File.Exists(to)) File.Delete(to);
            File.Move(file, to);
            // What the replay made goes with it (the file can be replayed again).
            Drop(M.MadeMapName(to));
            if (File.Exists(M.MadeMapName(file))) File.Move(M.MadeMapName(file), M.MadeMapName(to));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The open model's central, as the change file names it ("" when it isn't workshared).</summary>
    public static string CentralOf(Document doc)
    {
        try
        {
            if (doc.IsWorkshared && !doc.IsDetached) return ModelPathUtils.ConvertModelPathToUserVisiblePath(doc.GetWorksharingCentralModelPath());
        }
        catch (Exception) { }
        return "";
    }

    /// <summary>Saved or synchronized: the file is cleared, the one cleared kept as "before last save".</summary>
    private static void Cleared(Document doc, string why)
    {
        if (For(doc) is not { } model) return;
        lock (Gate) { model.Pending.Clear(); model.Written.Clear(); model.Added.Clear(); model.Started = false; model.Families.Clear(); model.FamilyTries.Clear(); model.Reloaded.Clear(); model.Keeps.Clear(); model.Touched.Clear(); }
        // A go of copies running: what it copies is in the saved model now, so it is closed at the next idle moment without saving.
        lock (Gate) if (model.KeepGo is not null) { model.KeepDrop = true; model.KeepTodo.Clear(); }
        // What the groups are made of now is what the model has.
        lock (Gate) foreach (var type in model.GroupShapes.Keys.ToList()) model.GroupShapes[type] = (model.GroupShapes[type].Shape, null);
        Queue(() =>
        {
            var current = System.IO.Path.Combine(model.Folder, M.CurrentName);
            if (!File.Exists(current)) { TidyFamilies(model.Folder); return; }
            var last = System.IO.Path.Combine(model.Folder, M.LastSaveName);
            // Which Revit event cleared it, so a file cleared when nothing was really saved can be told apart.
            try { File.AppendAllText(current, M.Write(new M.Line { Kind = M.Kinds.Cleared, At = Now, Text = why }) + Environment.NewLine); } catch (IOException) { }
            if (File.Exists(last)) File.Delete(last);
            File.Move(current, last);
            Drop(M.MadeMapName(last));
            Drop(M.MadeMapName(current));
            TidyFamilies(model.Folder);
        });
    }

    private static void Append(Model model, IReadOnlyCollection<M.Line> lines)
    {
        var text = string.Join(Environment.NewLine, lines.Select(M.Write));
        if (text.Length == 0) return;
        var path = model.Path;
        var central = model.Central;
        var views = model.Views;
        model.Started = true;
        Queue(() =>
        {
            Directory.CreateDirectory(model.Folder);
            var file = System.IO.Path.Combine(model.Folder, M.CurrentName);
            var fresh = !File.Exists(file) || new FileInfo(file).Length == 0;
            using var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream);
            if (fresh)
            {
                writer.WriteLine(M.HeaderComment);
                writer.WriteLine(M.Write(new M.Line { Kind = M.Kinds.Model, At = Now, Path = path, Central = central.Length > 0 ? central : null, Format = M.FormatNew }));
                if (views is not null && !lines.Contains(views)) writer.WriteLine(M.Write(views));
            }
            writer.WriteLine(text);
        });
    }

    private static volatile int _busy;

    private static void Queue(Action write)
    {
        try
        {
            if (Disk.IsAddingCompleted) return;
            Interlocked.Increment(ref _busy);
            Disk.Add(() => { try { write(); } finally { Interlocked.Decrement(ref _busy); } });
        }
        catch (InvalidOperationException) { }
    }

    /// <summary>Waits (up to <paramref name="wait"/>) for the lines queued so far to reach the disk.</summary>
    internal static void Flush(TimeSpan wait)
    {
        var until = DateTime.Now + wait;
        while (_busy > 0 && DateTime.Now < until) Thread.Sleep(20);
    }

    internal static List<string> ReadLines(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line) lines.Add(line);
            return lines;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    // ---- Events (best effort: nothing here may stop Revit's own work) -------------------------------------------------

    private static void OnOpened(object? sender, DocumentOpenedEventArgs e)
    {
        try { if (e.Document is { } doc) Track(doc, opened: true); } catch (Exception) { }
    }

    private static void OnClosing(object? sender, DocumentClosingEventArgs e)
    {
        try
        {
            if (For(e.Document) is not { } model) return;
            // Everything noted is read now (a few seconds at most). The model stays watched: the close can still be
            // cancelled (Cancel on "save changes?"), and then its changes must go on being written.
            ReadPending(e.Document, int.MaxValue, 3000);
            // And the copies still waiting are kept (closed without saving is when they are needed).
            KeepElements(e.Document, model, now: true);
            lock (Gate) Closing[e.DocumentId] = model.Path;
        }
        catch (Exception) { }
    }

    private static void OnClosed(object? sender, DocumentClosedEventArgs e)
    {
        try
        {
            lock (Gate)
            {
                if (!Closing.TryGetValue(e.DocumentId, out var path)) return;
                Closing.Remove(e.DocumentId);
                if (e.Status == RevitAPIEventStatus.Succeeded) Models.Remove(path);
            }
        }
        catch (Exception) { }
    }

    private static void OnSaved(object? sender, DocumentSavedEventArgs e)
    {
        try { if (e.Status == RevitAPIEventStatus.Succeeded) Cleared(e.Document, "saved"); } catch (Exception) { }
    }

    /// <summary>
    /// Save As: the model now lives at a new path, with a file of its own that starts empty. A model that wasn't watched
    /// before (Revit saving a new local copy of a central model as it opens it) is opened, not saved: its file left from
    /// last time is kept, not cleared.
    /// </summary>
    private static void OnSavedAs(object? sender, DocumentSavedAsEventArgs e)
    {
        try
        {
            if (e.Status != RevitAPIEventStatus.Succeeded || e.Document is not { } doc) return;
            bool watched;
            lock (Gate) watched = e.OriginalPath is { Length: > 0 } before && Models.ContainsKey(before);
            if (!watched) { Track(doc, opened: true); return; }
            Track(doc, opened: false);
            Cleared(doc, "saved as " + e.OriginalPath);
        }
        catch (Exception) { }
    }

    private static void OnSyncing(object? sender, DocumentSynchronizingWithCentralEventArgs e) => Incoming(e.Document, true);

    private static void OnSynced(object? sender, DocumentSynchronizedWithCentralEventArgs e)
    {
        Incoming(e.Document, false);
        try { if (e.Status == RevitAPIEventStatus.Succeeded) Cleared(e.Document, "synchronized"); } catch (Exception) { }
    }

    private static void OnReloading(object? sender, DocumentReloadingLatestEventArgs e) => Incoming(e.Document, true);

    private static void OnReloaded(object? sender, DocumentReloadedLatestEventArgs e) => Incoming(e.Document, false);

    /// <summary>While central's elements come in (reload latest, sync), what changes is other people's work, not this file's.</summary>
    private static void Incoming(Document doc, bool on)
    {
        try
        {
            if (For(doc) is not { } model) return;
            model.Incoming = on;
            // Other people's elements came in: they are noted too (only the ones above the highest id noted so far).
            if (!on) lock (Gate) { if (model.Indexed) { model.Indexed = false; model.ToIndex = null; } }
        }
        catch (Exception) { }
    }

    private static void OnSelection(object? sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (!On) return;
            var doc = e.GetDocument();
            if (For(doc) is not { } model) return;
            var ids = e.GetSelectedElements();
            if (ids.Count > 2000) return;
            foreach (var id in ids)
                if (doc.GetElement(id) is { } element) Remember(model, id.Value, element.UniqueId, element.Category?.Name);
            // What is selected in a view is what its Hide in View and Override Graphics act on.
            if (ids.Count is > 0 and <= MaxTouched && doc.ActiveView is { } active)
                lock (Gate)
                {
                    if (!model.Touched.TryGetValue(active.Id.Value, out var touched) && model.Touched.Count < 200) model.Touched[active.Id.Value] = touched = [];
                    if (touched is not null) foreach (var id in ids) if (touched.Count < MaxTouched) touched.Add(id.Value);
                }
        }
        catch (Exception) { }
    }

    private static void Remember(Model model, long id, string unique, string? category)
    {
        lock (Gate) model.Known.Remember(id, unique, category);
    }

    // When Revit last gave an idle moment, and when a change last read the waiting elements itself (M.ReadNow).
    private static int _lastIdle = Environment.TickCount, _lastEager = Environment.TickCount;

    private static void OnChanged(object? sender, DocumentChangedEventArgs e)
    {
        var start = UiCost.Start();
        try
        {
            if (!On) return;
            var doc = e.GetDocument();
            if (For(doc) is not { } model || model.Incoming) return;
            var added = e.GetAddedElementIds();
            lock (Gate)
            {
                foreach (var id in added) { model.Pending.Add(id.Value); if (model.Added.Count < KnownCap) model.Added.Add(id.Value); }
                foreach (var id in e.GetModifiedElementIds()) model.Pending.Add(id.Value);
            }
            // A family loaded again over itself (Revit's own step is named for it): its new file is kept like a new family's.
            if (e.GetTransactionNames().Any(M.IsFamilyLoad))
                foreach (var id in e.GetModifiedElementIds())
                    try { if (doc.GetElement(id) is Family) lock (Gate) model.Reloaded.Add(id.Value); } catch (Exception) { }
            // New elements are noted at once: one deleted again before the next idle moment is still named.
            if (added.Count <= 5000)
                foreach (var id in added)
                    try { if (doc.GetElement(id) is { } made) Remember(model, id.Value, made.UniqueId, made.Category?.Name); } catch (Exception) { }
            // A stairs run or landing changed: its stairs' line is written again (looked at only for edits of a few elements).
            var touched = e.GetAddedElementIds().Concat(e.GetModifiedElementIds()).Take(501).ToList();
            if (touched.Count <= 500)
                foreach (var id in touched)
                    if (ChangeStairs.StairsOf(doc.GetElement(id)) is { } stairs) lock (Gate) model.Pending.Add(stairs.Value);
            var deleted = e.GetDeletedElementIds();
            if (deleted.Count > 0)
            {
                var tx = string.Join(", ", e.GetTransactionNames().Distinct());
                var lines = new List<M.Line>();
                lock (Gate)
                {
                    foreach (var id in deleted)
                    {
                        model.Pending.Remove(id.Value);
                        var named = model.Known.TryGet(id.Value, out var unique, out var category);
                        // Made after the last save and deleted again: marked New, so a replay knows there is nothing to delete.
                        var made = model.Added.Remove(id.Value);
                        model.Written.Remove(id.Value);
                        // What Revit makes and deletes by itself (and was never noted) gets no line.
                        if (!named && !made && model.Indexed) continue;
                        lines.Add(new M.Line { Kind = M.Kinds.Deleted, At = Now, Id = id.Value, Unique = named ? unique : null, Category = category, New = made, Tx = tx.Length > 0 ? tx : null });
                    }
                }
                Append(model, lines);
            }
            // No idle moment for a while (a sketch, a group or a family is being edited, or a long job runs): what is
            // waiting is read now, a little at a time, so it is in the file if Revit closes before the next idle moment.
            var tick = Environment.TickCount;
            if (M.ReadNow(unchecked(tick - _lastIdle), unchecked(tick - _lastEager)))
            {
                _lastEager = tick;
                ReadPending(doc, M.ReadPerIdle, M.ReadBudgetMs);
            }
        }
        catch (Exception ex) { LifelineBugs.Note("capture", "deleted elements couldn't be noted", Safe(() => e.GetDocument().PathName), ex); /* this change is missing from the file; the model is not affected */ }
        finally { UiCost.End("Lifeline noting a change", start); }
    }

    /// <summary>At Revit's idle moments: the elements changed since the last look are read and written.</summary>
    private static void OnIdle(UIApplication app)
    {
        _lastIdle = Environment.TickCount;
        try
        {
            if (unchecked(Environment.TickCount - _lastSettings) > 60_000) ReadSettings();
            if (!On) return;
            var more = false;
            foreach (Document doc in app.Application.Documents)
            {
                // A go's kept-elements project, open between idle moments: not a model.
                if (ChangeKeeper.IsKept(doc)) continue;
                var reading = ReadPending(doc, M.ReadPerIdle, M.ReadBudgetMs);
                more |= reading;
                // Only when nothing is waiting to be read: a loaded family's copy, then noting the model's elements.
                if (!reading && For(doc) is { } model) more |= KeepFamily(doc, model) || KeepElements(doc, model) || NoteElements(doc, model);
            }
            if (more) RevitDispatcher.IdleAgain();
            if (unchecked(Environment.TickCount - _lastViews) > 5000) { _lastViews = Environment.TickCount; NoteOpenViews(app); }
        }
        catch (Exception) { }
    }

    /// <summary>The views open in each model, written when they change (and at the top of each new file), so a replay opens them again.</summary>
    private static void NoteOpenViews(UIApplication app)
    {
        Document? active = null;
        try { active = app.ActiveUIDocument?.Document; } catch (Exception) { }
        foreach (Document doc in app.Application.Documents)
        {
            if (For(doc) is not { } model) continue;
            try
            {
                var open = new UIDocument(doc).GetOpenUIViews().Select(v => doc.GetElement(v.ViewId)?.UniqueId).OfType<string>().ToList();
                if (open.Count == 0) continue;
                var current = active is not null && active.Equals(doc) ? doc.ActiveView?.UniqueId : model.Views?.View;
                var key = string.Join(",", open) + "|" + current;
                if (key == model.ViewsKey) continue;
                model.ViewsKey = key;
                model.Views = new M.Line { Kind = M.Kinds.Views, At = Now, Open = open, View = current };
                // Only into a file that has changes: open views alone don't make a file.
                if (model.Started) Append(model, [model.Views]);
            }
            catch (Exception ex) { LifelineBugs.Note("capture", "the open views couldn't be read", Safe(() => doc.PathName), ex, "open views"); }
        }
    }

    /// <summary>
    /// Reads and writes up to <paramref name="max"/> changed elements, stopping once <paramref name="budgetMs"/> is spent
    /// so Revit stays responsive after a big change; true when some are left for the next idle moment.
    /// </summary>
    private static bool ReadPending(Document doc, int max, int budgetMs = int.MaxValue)
    {
        if (For(doc) is not { } model) return false;
        List<long> ids;
        lock (Gate)
        {
            if (model.Pending.Count == 0) return false;
            ids = model.Pending.Take(max).ToList();
            foreach (var id in ids) model.Pending.Remove(id);
        }
        var lines = new List<M.Line>();
        var asked = new HashSet<long>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var unitsMaybe = false;
        for (var i = 0; i < ids.Count; i++)
        {
            var id = ids[i];
            if (clock.ElapsedMilliseconds >= budgetMs)
            {
                // Out of time: the rest go back for the next idle moment (unless a newer change took them meanwhile).
                lock (Gate) for (var j = i; j < ids.Count; j++) model.Pending.Add(ids[j]);
                break;
            }
            try
            {
                if (doc.GetElement(new ElementId(id)) is not { } element) continue;
                // A nameless element of no category changed: the project units may have (they have no element of their own).
                if (element.Category is null && element.GetType() == typeof(Element)) unitsMaybe = true;
                if (Capture(doc, element) is not { } line) continue;
                Remember(model, id, element.UniqueId, element.Category?.Name ?? line.Category);
                // A member of a group changed: its group is looked at too (an edit inside the group is told by what the group is made of).
                try { if (element.GroupId is { } inGroup && inGroup != ElementId.InvalidElementId && !ids.Contains(inGroup.Value) && asked.Add(inGroup.Value)) lock (Gate) model.Pending.Add(inGroup.Value); }
                catch (Exception) { }
                lock (Gate)
                {
                    line.New = model.Added.Contains(id);
                    if (line.What == "family")
                    {
                        // Only a family loaded (or loaded again) after the last save has a line: its copy is kept next to the file.
                        var again = model.Reloaded.Remove(id);
                        if (!line.New && !again) continue;
                        line.File = M.FamilyFileName(element.UniqueId);
                        if (!model.Families.Contains(id)) { model.FamilyTries[id] = 0; model.Families.Enqueue(id); }
                    }
                    else if (!model.KeepOff && (line.New || ChangeKeeper.IsDocItem(element) || (ids.Count <= KeepChangedUpTo && ChangeKeeper.OnlyByCopy(element))) && ChangeKeeper.Wants(element, line))
                    {
                        // What can't be made again from a line is kept as a copy next to the file, and copied back
                        // (one changed is put back from its copy when its shape isn't the line's any more).
                        (line.Extra ??= [])["kept"] = "1";
                        if (ChangeExtras.Signature(element) is { } shape) line.Extra["shape"] = shape;
                        model.Keeps.Add(id);
                    }
                    else if (element is Group grouped && !model.KeepOff && grouped.GroupType is { } groupType && !model.Added.Contains(groupType.Id.Value)
                        && ChangeExtras.GroupShape(grouped) is { } made)
                    {
                        // A group of a type that was in the model: moved or copied, it is as the model has it and needs
                        // nothing; edited (what it is made of changed), one group of the type is kept as a copy next to
                        // the file, and a replay gives the type back what the copy has.
                        var known = model.GroupShapes.TryGetValue(groupType.Id.Value, out var noted);
                        if (!(known && noted.Shape == made && noted.Unique is null))
                        {
                            (line.Extra ??= [])["gshape"] = made;
                            if (known && noted.Shape == made && noted.Unique is { } other && other != element.UniqueId) line.Extra["glike"] = other;
                            else
                            {
                                line.Extra["gkept"] = "1";
                                if (!(known && noted.Shape == made)) model.Keeps.Add(id);
                                model.GroupShapes[groupType.Id.Value] = (made, element.UniqueId);
                            }
                        }
                    }
                    if (element is View drawn)
                    {
                        List<ElementId> touched = model.Touched.TryGetValue(id, out var selected) ? selected.Select(t => new ElementId(t)).ToList() : [];
                        if (ChangeExtras.ReadGraphics(doc, drawn, touched) is { } graphics) (line.Extra ??= [])["vg"] = graphics;
                    }
                    model.Written.TryGetValue(id, out var written);
                    var all = line.Values ?? [];
                    var changed = M.Changed(all, written);
                    line.Values = changed.Count > 0 ? changed : null;
                    if (written is null && model.Written.Count < KnownCap) model.Written[id] = written = [];
                    if (written is not null) foreach (var v in all) written[M.KeyOf(v)] = M.Print(v);
                }
                lines.Add(line);
            }
            catch (Exception ex) { LifelineBugs.Note("capture", $"an element couldn't be read ({Safe(() => doc.GetElement(new ElementId(id))?.Category?.Name) ?? "no category"})", doc.PathName, ex); }
        }
        Append(model, lines);
        // The project units changed: project information's line carries them, so it is read next.
        if (unitsMaybe)
            try
            {
                if (ChangeSettings.Units(doc) is { } units && doc.ProjectInformation is { } info)
                    lock (Gate)
                    {
                        if (model.Units != units) model.Pending.Add(info.Id.Value);
                        model.Units = units;
                    }
            }
            catch (Exception) { }
        lock (Gate) return model.Pending.Count > 0;
    }

    // ---- An element's state ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Built-in values left out: the type and family (written as Type), and values Revit works out itself.
    /// </summary>
    private static readonly HashSet<BuiltInParameter> Skip =
    [
        BuiltInParameter.ELEM_TYPE_PARAM, BuiltInParameter.ELEM_FAMILY_AND_TYPE_PARAM, BuiltInParameter.ELEM_FAMILY_PARAM,
        BuiltInParameter.SYMBOL_ID_PARAM, BuiltInParameter.ELEM_PARTITION_PARAM,
    ];

    /// <summary>The element as it is now; null for what isn't worth a line (Revit's own bookkeeping elements).</summary>
    internal static M.Line? Capture(Document doc, Element element)
    {
        if (element is Family family) return FamilyLine(family);
        if (element is GraphicsStyle style) return StyleLine(doc, style);
        var category = element.Category;
        var viewKind = ChangeViews.Kind(element);
        var setup = ChangeKeeper.SetupKind(element);
        var setting = ChangeSettings.Kind(element);
        if (element is ParameterElement and not GlobalParameter && !ChangeSettings.Bound(doc, (ParameterElement)element)) return null;
        var item = element switch { ParameterFilterElement => "filter", LinePatternElement => "linepattern", FillPatternElement => "fillpattern", ViewSheetSet => "sheetset", _ => setup is not null ? "setup" : setting };
        if (category is null && element is not ElementType && viewKind is null && item is null) return null;
        // What Revit makes by itself with something else (a sketch's automatic dimensions, a view's camera and section
        // box, a loaded type's preview), and what belongs to a title block or isn't on a sheet.
        if (category is not null && setting is null && M.IsRevitsOwn(category.Id.Value)) return null;
        if (ChangeViews.IsRevitsOwn(element)) return null;
        // Work plane grids and the marks of views (sections, callouts) change with the view or come with it: no line of their own.
        if (category is not null && element is not View && category.Id.Value is (long)BuiltInCategory.OST_IOSSketchGrid or (long)BuiltInCategory.OST_Viewers or (long)BuiltInCategory.OST_Views) return null;
        if (category is not null && IsAnalysis(category.Id.Value) || element.GetType().Namespace == "Autodesk.Revit.DB.Analysis") return null;
        if (ChangeViews.Ignored(element) || element is ElementType { Category: null } and not (TextElementType or DimensionType) || ChangeShapes.IsSketchLine(element) || ChangeNotes.IsPart(element)
            || ChangeViews.IsPart(element) || ChangeStairs.IsPart(element)) return null;
        var line = new M.Line
        {
            Kind = M.Kinds.State, At = Now, Id = element.Id.Value, Unique = element.UniqueId,
            Category = setup ?? category?.Name ?? item switch { "filter" => "View filter", "linepattern" => "Line pattern", "fillpattern" => "Fill pattern", "sheetset" => "Sheet set", "global" => "Global parameter", "startview" => "Starting view", "place" => "Site location", "revsetting" => "Revision settings", "areavol" => "Area and volume settings", "param" => "Project parameter", _ => null }, CategoryId = category?.Id.Value ?? 0,
            What = item ?? ChangeShapes.Kind(element) ?? ChangeNotes.Kind(element) ?? viewKind ?? element switch
            {
                Level => "level", Grid => "grid", ElementType => "type", Wall => "wall", FamilyInstance => "instance", Material => "material",
                Autodesk.Revit.DB.Architecture.Stairs => "stairs", _ => "other",
            },
        };
        try { line.Name = element.Name; } catch (Exception) { }
        if (setting is not null) ChangeSettings.Read(doc, element, line);
        // Project information carries the project units (Revit names no element of their own when they change).
        if (element is ProjectInfo && ChangeSettings.Units(doc) is { } units) (line.Extra ??= [])["units"] = units;
        // A sheet/view set: the views and sheets in it.
        if (element is ViewSheetSet sheetSet)
            try { (line.Extra ??= [])["views"] = M.JoinViews(sheetSet.Views.Cast<View>().Select(v => v.UniqueId)); } catch (Exception) { }
        if (element is not ElementType && doc.GetElement(element.GetTypeId()) is ElementType type)
        {
            line.Type = $"{type.FamilyName}: {type.Name}";
            line.TypeUnique = type.UniqueId;
        }
        var levelId = element.LevelId;
        if (levelId == ElementId.InvalidElementId)
            levelId = element.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM)?.AsElementId()
                      ?? element.get_Parameter(BuiltInParameter.FAMILY_LEVEL_PARAM)?.AsElementId() ?? ElementId.InvalidElementId;
        if (doc.GetElement(levelId) is Level level) { line.Level = level.Name; line.LevelUnique = level.UniqueId; }
        if (element is FamilyInstance fi)
        {
            line.Host = fi.Host?.UniqueId;
            line.Structural = fi.StructuralType.ToString();
            try { line.FacingFlipped = fi.FacingFlipped; line.HandFlipped = fi.HandFlipped; } catch (Exception) { }
            // On a face (a face-based family): the face and which way it points along it, so it is made on that face again.
            try
            {
                if (fi.HostFace is { } face && fi.HandOrientation is { } hand)
                {
                    var x = line.Extra ??= [];
                    x["face"] = face.ConvertToStableRepresentation(doc);
                    x["hand"] = FormattableString.Invariant($"{M.Round(hand.X)} {M.Round(hand.Y)} {M.Round(hand.Z)}");
                }
            }
            catch (Exception) { }
        }
        switch (element)
        {
            case Level lv:
                line.Elevation = M.Round(lv.Elevation);
                break;
            case Grid g when g.Curve is Line gl:
                line.P = P(gl.GetEndPoint(0));
                line.Q = P(gl.GetEndPoint(1));
                break;
            default:
                if (element.Location is LocationPoint lp)
                {
                    line.P = P(lp.Point);
                    try { line.Rotation = M.Round(lp.Rotation); } catch (Exception) { }
                }
                else if (element.Location is LocationCurve { Curve: Line or Arc { IsBound: true } } lc)
                {
                    var approx = false;
                    var seg = ChangeShapes.Segs(lc.Curve, ref approx).First();
                    (line.P, line.Q, line.M) = (seg.P, seg.Q, seg.M);
                }
                break;
        }
        // Sketches (floors, ceilings, roofs, openings, regions, toposolids, edited wall profiles), paths and shape points.
        try { ChangeShapes.Read(doc, element, line); } catch (Exception ex) { LifelineBugs.Note("capture", $"the shape of {line.What} ({line.Category}) couldn't be read", doc.PathName, ex); }
        // Annotations, rooms and reinforcement: what they point at, their text, bars and the view they are drawn in.
        try { ChangeNotes.Read(doc, element, line); } catch (Exception ex) { LifelineBugs.Note("capture", $"{line.What} ({line.Category}) couldn't be read in full", doc.PathName, ex); }
        // Types (and their layers) and stairs (and their runs).
        try
        {
            if (element is ElementType asType) ChangeTypes.Read(doc, asType, line);
            else if (element is Material material) ChangeTypes.ReadMaterial(doc, material, line);
            else if (element is Autodesk.Revit.DB.Architecture.Stairs stairs) ChangeStairs.Read(doc, stairs, line);
        }
        catch (Exception ex) { LifelineBugs.Note("capture", $"{line.What} ({line.Category}) couldn't be read in full", doc.PathName, ex); }
        // Views, sheets, what is placed on sheets, groups, links and CAD.
        try { ChangeViews.Read(doc, element, line); } catch (Exception ex) { LifelineBugs.Note("capture", $"{line.What} ({line.Category}) couldn't be read in full", doc.PathName, ex); }
        // What it is joined to, cut by and attached to.
        try { ChangeExtras.ReadRelations(doc, element, line); } catch (Exception) { }
        var values = new List<M.Value>();
        foreach (Parameter p in element.Parameters)
        {
            if (values.Count >= M.MaxValues) break;
            try
            {
                if (p.IsReadOnly || !p.HasValue || p.StorageType == StorageType.None) continue;
                var bip = p.Definition is InternalDefinition def ? def.BuiltInParameter : BuiltInParameter.INVALID;
                if (Skip.Contains(bip)) continue;
                var v = new M.Value { Bip = bip == BuiltInParameter.INVALID ? 0 : (int)bip, Guid = p.IsShared ? p.GUID.ToString("N") : null };
                // The name only where nothing else finds the value again (project parameters that aren't shared).
                if (v.Bip == 0 && v.Guid is null) v.Name = p.Definition?.Name ?? "";
                switch (p.StorageType)
                {
                    case StorageType.Double: v.Kind = "d"; v.Number = M.Round(p.AsDouble()); break;
                    case StorageType.Integer: v.Kind = "i"; v.Whole = p.AsInteger(); break;
                    case StorageType.String: v.Kind = "s"; v.Text = p.AsString() ?? ""; break;
                    case StorageType.ElementId:
                        v.Kind = "e";
                        var target = p.AsElementId();
                        v.Ref = target == ElementId.InvalidElementId ? "" : doc.GetElement(target)?.UniqueId;
                        if (v.Ref is null) continue;
                        break;
                }
                values.Add(v);
            }
            catch (Exception) { }
        }
        if (values.Count > 0) line.Values = values;
        return line;
    }

    /// <summary>A line style's or object style's line (only the project's own: <see cref="ChangeExtras.IsStyle"/>).</summary>
    private static M.Line? StyleLine(Document doc, GraphicsStyle style)
    {
        try
        {
            if (!ChangeExtras.IsStyle(style)) return null;
            var line = new M.Line { Kind = M.Kinds.State, At = Now, Id = style.Id.Value, Unique = style.UniqueId, What = "style", Category = style.GraphicsStyleCategory.Parent?.Name ?? "Object style" };
            ChangeExtras.ReadStyle(doc, style, line);
            return line;
        }
        catch (Exception) { return null; }
    }

    /// <summary>A loadable family's line (in-place families can't be kept as a file): written only when it was loaded after the last save.</summary>
    private static M.Line? FamilyLine(Family family)
    {
        try
        {
            if (family.IsInPlace || !family.IsEditable) return null;
            var category = family.FamilyCategory;
            return new M.Line
            {
                Kind = M.Kinds.State, At = Now, Id = family.Id.Value, Unique = family.UniqueId, What = "family", Name = family.Name,
                Category = category?.Name, CategoryId = category?.Id.Value ?? 0,
            };
        }
        catch (Exception) { return null; }
    }

    // ---- Loaded families and the model's elements, a little at each idle moment -------------------------------------

    /// <summary>
    /// Copies one family loaded after the last save next to the change file (Revit has no other way to get a family
    /// back than its file); true when more are waiting. Nothing in the model changes.
    /// </summary>
    private static bool KeepFamily(Document doc, Model model)
    {
        long id;
        lock (Gate)
        {
            if (model.Families.Count == 0) return false;
            id = model.Families.Dequeue();
        }
        var start = UiCost.Start();
        try
        {
            if (doc.GetElement(new ElementId(id)) is not Family { IsInPlace: false, IsEditable: true } family) return Waiting(model);
            // Revit is in the middle of something: tried again at a later idle moment, a few times.
            if (doc.IsModifiable || doc.IsReadOnly) { Again(model, id); return false; }
            SaveFamily(doc, family, System.IO.Path.Combine(model.Folder, M.FamiliesFolder));
        }
        catch (Exception ex)
        {
            if (!Again(model, id)) LifelineBugs.Note("capture", "a loaded family couldn't be copied next to the change file", Safe(() => doc.PathName), ex, "family copy");
        }
        finally { UiCost.End("Lifeline keeping a loaded family", start); }
        return Waiting(model);
    }

    /// <summary>
    /// Opens the family in memory (as Edit Family does), saves a copy of it in <paramref name="folder"/> and closes it
    /// again, whatever happens. Also for the field test.
    /// </summary>
    internal static void SaveFamily(Document doc, Family family, string folder)
    {
        Document? opened = null;
        try
        {
            Directory.CreateDirectory(folder);
            opened = doc.EditFamily(family);
            opened.SaveAs(System.IO.Path.Combine(folder, M.FamilyFileName(family.UniqueId)), new SaveAsOptions { OverwriteExistingFile = true, MaximumBackups = 1 });
        }
        finally { try { opened?.Close(false); } catch (Exception) { } }
    }

    /// <summary>
    /// Copies the new elements that can't be made again from a line into the kept-elements project next to the change
    /// file (<see cref="ChangeKeeper"/>), at most every <see cref="ChangeFileMath.KeepEveryMs"/> and when the model
    /// closes. The model is only read. At idle moments a go runs a step at a time (bug 159: in one piece it held Revit
    /// 3 to 15 s): the project opens at one idle moment, each later one copies what fits in
    /// <see cref="ChangeFileMath.KeepStepMs"/> (one element at least), and the last saves and closes it. When the mouse
    /// or keyboard is used again, what was copied is saved at once and the rest waits for the next go. True while a go
    /// runs. When the model closes everything waiting is copied in one piece, as before. A step that takes too long
    /// stops the copies for this session, so Revit never feels heavy.
    /// </summary>
    private static bool KeepElements(Document doc, Model model, bool now = false)
    {
        if (model.KeepGo is { } running)
        {
            if (KeepStep(doc, model, running, now)) return true;
            if (!now) return false;
            // The model closes: the go is saved; what is still waiting goes in one piece below.
        }
        List<long> ids;
        lock (Gate)
        {
            if (model.Keeps.Count == 0 || model.KeepOff) return false;
            // Not after every change: the project is opened and saved each time, so what gathered goes in together.
            // Never while the user is working: each go holds Revit for seconds (bug 119).
            // And seldom while the chat's jobs keep calling: each go holds Revit for seconds (bug 133).
            if (!M.KeepNow(now, unchecked(Environment.TickCount - model.LastKeep), SwitchGate.SinceInput(), unchecked(Environment.TickCount - RunningCall.LastEnded))) return false;
            model.LastKeep = Environment.TickCount;
            ids = model.Keeps.ToList();
        }
        // Revit is in the middle of something: at a later idle moment.
        if (doc.IsModifiable || doc.IsReadOnly) return false;
        // A few at a time: a step that made hundreds of such elements (a tool, a paste) is not copied one by one.
        // The rest stay for the next go (bug 119: with copies waiting for a pause, more gather between goes).
        var taking = ids.Take(M.KeepMost).ToList();
        lock (Gate) model.Keeps.ExceptWith(taking);
        var start = UiCost.Start();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (now)
        {
            // The model closes: all in one piece (closed without saving is when the copies are needed).
            try
            {
                var elements = taking.Select(id => doc.GetElement(new ElementId(id))).Where(e => e is not null).ToList();
                ChangeKeeper.Keep(doc, model.Folder, elements!);
            }
            catch (Exception ex) { LifelineBugs.Note("capture", "new elements couldn't be kept as copies next to the change file", Safe(() => doc.PathName), ex, "kept copies"); }
            finally { UiCost.End("Lifeline keeping a copy of new elements", start); }
            return false;
        }
        // The first step: the project opens (and gets the model's levels).
        try
        {
            var go = ChangeKeeper.Go.Begin(doc, model.Folder);
            lock (Gate)
            {
                model.KeepGo = go;
                model.KeepDrop = false;
                model.KeepTodo.Clear();
                foreach (var id in taking) model.KeepTodo.Enqueue(id);
            }
        }
        catch (Exception ex) { LifelineBugs.Note("capture", "new elements couldn't be kept as copies next to the change file", Safe(() => doc.PathName), ex, "kept copies"); }
        finally { UiCost.End("Lifeline opening the kept-elements project", start); }
        TooSlow(doc, model, clock);
        return model.KeepGo is not null;
    }

    /// <summary>One step of the go that runs (see <see cref="KeepElements"/>); true while it still runs.</summary>
    private static bool KeepStep(Document doc, Model model, ChangeKeeper.Go go, bool now)
    {
        // Closed by someone else (a replay saved what it had copied and closed it): what it had still to copy waits for the next go.
        if (!go.IsOpen) { EndKeepGo(doc, model, save: false); return false; }
        // Saved or synchronized since the go began: what it copies is in the model now.
        if (model.KeepDrop) { EndKeepGo(doc, model, save: false); return false; }
        if (now)
        {
            // The model closes: what the go has still to copy is copied now, and it is saved.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var start = UiCost.Start();
            try { while (model.KeepTodo.Count > 0 && clock.ElapsedMilliseconds < M.KeepLimitMs / 2) KeepOne(doc, model, go); }
            finally { UiCost.End("Lifeline keeping a copy of new elements", start); }
            EndKeepGo(doc, model, save: true);
            return false;
        }
        // The user is back (or the go has run long, or copies stopped): what was copied is saved now, the rest waits for the next go.
        if (M.KeepStopGo(SwitchGate.SinceInput(), unchecked(Environment.TickCount - go.Began), model.KeepOff))
        {
            EndKeepGo(doc, model, save: true);
            return false;
        }
        // Revit is in the middle of something: at a later idle moment (the go stays open; it stops once it has run too long).
        if (doc.IsModifiable || doc.IsReadOnly) return false;
        if (model.KeepTodo.Count > 0)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var start = UiCost.Start();
            try { do KeepOne(doc, model, go); while (model.KeepTodo.Count > 0 && clock.ElapsedMilliseconds < M.KeepStepMs); }
            finally { UiCost.End("Lifeline keeping a copy of new elements", start); }
            TooSlow(doc, model, clock);
            return true;
        }
        // All copied: the last step saves and closes the project.
        EndKeepGo(doc, model, save: true);
        return false;
    }

    /// <summary>Copies the next element waiting in the go (one that is gone is passed over).</summary>
    private static void KeepOne(Document doc, Model model, ChangeKeeper.Go go)
    {
        long id;
        lock (Gate) { if (model.KeepTodo.Count == 0) return; id = model.KeepTodo.Dequeue(); }
        try { if (doc.GetElement(new ElementId(id)) is { } element) go.Copy(element); }
        catch (Exception ex) { LifelineBugs.Note("capture", "a new element couldn't be kept as a copy next to the change file", Safe(() => doc.PathName), ex, "kept copy"); }
    }

    /// <summary>
    /// Ends the go: saves what it copied (<paramref name="save"/>) and closes its project, whatever happens. What it
    /// had still to copy goes back to wait for the next go (unless copies stopped or a save made them unneeded).
    /// </summary>
    private static void EndKeepGo(Document doc, Model model, bool save)
    {
        ChangeKeeper.Go? go;
        List<long> rest;
        bool drop;
        lock (Gate)
        {
            go = model.KeepGo;
            model.KeepGo = null;
            rest = model.KeepTodo.ToList();
            model.KeepTodo.Clear();
            drop = model.KeepDrop;
            model.KeepDrop = false;
            if (!drop && !model.KeepOff) model.Keeps.UnionWith(rest);
        }
        if (go is null) return;
        var start = UiCost.Start();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try { if (save && !drop && go.Unsaved > 0) go.Finish(); }
        catch (Exception ex) { LifelineBugs.Note("capture", "new elements couldn't be kept as copies next to the change file", Safe(() => doc.PathName), ex, "kept copies"); }
        finally
        {
            go.Close();
            UiCost.End("Lifeline saving the kept-elements project", start);
        }
        // Saved while the go ran: the project may be one nothing names any more (it couldn't be deleted while open).
        if (drop) Queue(() => TidyFamilies(model.Folder));
        TooSlow(doc, model, clock);
    }

    /// <summary>One step that held Revit past <see cref="ChangeFileMath.KeepLimitMs"/>: copies stop for this session.</summary>
    private static void TooSlow(Document doc, Model model, System.Diagnostics.Stopwatch clock)
    {
        if (clock.ElapsedMilliseconds <= M.KeepLimitMs) return;
        lock (Gate) model.KeepOff = true;
        LifelineBugs.Note("capture", $"keeping copies of new elements took {clock.ElapsedMilliseconds / 1000} s: stopped for this session", Safe(() => doc.PathName), null, "kept copies slow");
    }

    private static bool Waiting(Model model) { lock (Gate) return model.Families.Count > 0; }

    /// <summary>Puts a family back in the queue for another try (three in all); false when it has had them.</summary>
    private static bool Again(Model model, long id)
    {
        lock (Gate)
        {
            model.FamilyTries.TryGetValue(id, out var tries);
            model.FamilyTries[id] = ++tries;
            if (tries >= 3) return false;
            model.Families.Enqueue(id);
            return true;
        }
    }

    private static void NoteGroup(Model model, Group group)
    {
        var type = group.GroupType.Id.Value;
        lock (Gate) if (model.Started || model.Pending.Count > 0 || model.GroupShapes.ContainsKey(type) || model.GroupShapes.Count >= 5000) return;
        if (ChangeExtras.GroupShape(group) is not { } shape) return;
        lock (Gate) if (!model.Started && model.Pending.Count == 0 && !model.GroupShapes.ContainsKey(type)) model.GroupShapes[type] = (shape, null);
    }

    /// <summary>
    /// Notes the UniqueId and category of the model's elements, <see cref="ChangeFileMath.IndexBudgetMs"/> at a time, so
    /// a later deletion names what was deleted; true while some are left. Read only.
    /// </summary>
    private static bool NoteElements(Document doc, Model model)
    {
        if (model.Indexed) return false;
        var start = UiCost.Start();
        try
        {
            if (model.ToIndex is null)
            {
                // One listing of the ids; elements noted already (and those below the last listing's highest id) are passed over.
                var from = model.IndexedUpTo;
                var ids = new FilteredElementCollector(doc).WherePasses(new LogicalOrFilter(new ElementIsElementTypeFilter(false), new ElementIsElementTypeFilter(true)))
                    .ToElementIds().Select(i => i.Value).Where(i => i > from).ToList();
                lock (Gate) { model.ToIndex = new Queue<long>(ids); if (ids.Count > 0) model.IndexedUpTo = Math.Max(from, ids.Max()); }
                return true;
            }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < M.IndexBudgetMs)
            {
                var batch = new List<(long, string, string?)>();
                for (var i = 0; i < 200 && model.ToIndex.Count > 0; i++)
                {
                    var id = model.ToIndex.Dequeue();
                    if (model.Known.Has(id)) continue;
                    try
                    {
                        if (doc.GetElement(new ElementId(id)) is not { } element) continue;
                        // Only what could have a line: Revit's own bookkeeping elements (no category) are passed over.
                        var category = element.Category;
                        if (category is null && element is not (ElementType or View or Family or ParameterFilterElement or LinePatternElement or FillPatternElement) && !ChangeExtras.IsStyle(element)) continue;
                        if (category is not null && (M.IsRevitsOwn(category.Id.Value) || IsAnalysis(category.Id.Value))) continue;
                        batch.Add((id, element.UniqueId, category?.Name));
                        // What each group type is made of, while nothing has changed yet: a later edit inside a group is told from a move.
                        if (element is Group group && group.GroupId == ElementId.InvalidElementId) NoteGroup(model, group);
                    }
                    catch (Exception) { }
                }
                lock (Gate) foreach (var (id, unique, category) in batch) model.Known.Remember(id, unique, category);
                if (model.ToIndex.Count == 0) { lock (Gate) { model.Indexed = true; model.ToIndex = null; } return false; }
            }
            return true;
        }
        catch (Exception ex)
        {
            lock (Gate) { model.Indexed = true; model.ToIndex = null; }
            LifelineBugs.Note("capture", "the model's elements couldn't be noted (deletions may be listed by id only)", Safe(() => doc.PathName), ex, "note elements");
            return false;
        }
        finally { UiCost.End("Lifeline noting the model's elements", start); }
    }

    /// <summary>For the field test: note all of <paramref name="doc"/>'s elements now.</summary>
    internal static void NoteAllForTest(Document doc)
    {
        if (For(doc) is not { } model) return;
        for (var i = 0; i < 100_000 && NoteElements(doc, model); i++) { }
    }

    private static M.Xyz P(XYZ p) => new(M.Round(p.X), M.Round(p.Y), M.Round(p.Z));

    private static string? Safe(Func<string?> get) { try { return get(); } catch (Exception) { return null; } }

    /// <summary>The time on a line, to the second (shorter lines).</summary>
    private static DateTime Now => new(DateTime.Now.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Unspecified);
}
