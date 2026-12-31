using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;

namespace SketchProMax.Revit;

/// <summary>
/// What changed in each open model since Sketch ProMax started watching it (opened, or open when Sketch ProMax started):
/// the ids added or changed, and the ids deleted, from Revit's DocumentChanged (every transaction, undo, redo and sync).
/// Submissions status takes them at Update status to read only the berths that changed (BerthStatusFacts.Touched).
/// </summary>
internal static class ChangeTracker
{
    /// <param name="Since">Since when changes are known: a reading from before it can't be trusted to be current.</param>
    /// <param name="Overflow">Too many changes to keep: read everything.</param>
    public sealed record Changes(DateTime Since, HashSet<long> Changed, HashSet<long> Deleted, bool Overflow);

    private sealed class Log
    {
        public DateTime Since;
        public HashSet<long> Changed = [];
        public HashSet<long> Deleted = [];
        public bool Overflow;
        /// <summary>Raised at every change of the model (never reset, unlike the ids): see <see cref="Version"/>.</summary>
        public long Version;
    }

    private static long _versions;

    private const int Cap = 100_000;
    private static readonly Dictionary<string, Log> Logs = new(StringComparer.OrdinalIgnoreCase);
    private static DateTime _started = DateTime.MaxValue;
    private static Autodesk.Revit.ApplicationServices.Application? _app;

    public static void Start(UIApplication app)
    {
        if (_app is not null) return;
        _app = app.Application;
        _started = DateTime.Now;
        _app.DocumentChanged += OnChanged;
        _app.DocumentOpened += OnOpened;
        _app.DocumentClosing += OnClosing;
    }

    public static void Stop()
    {
        if (_app is null) return;
        try { _app.DocumentChanged -= OnChanged; _app.DocumentOpened -= OnOpened; _app.DocumentClosing -= OnClosing; } catch (Exception) { }
        _app = null;
        lock (Logs) Logs.Clear();
    }

    private static string Key(Document doc) => doc.Title;

    private static Log For(Document doc) => Logs.TryGetValue(Key(doc), out var log) ? log : Logs[Key(doc)] = new Log { Since = _started, Version = ++_versions };

    /// <summary>
    /// A number that changes whenever the model changes (any transaction, undo, redo, a sync bringing others' work, a
    /// link reload), and differs for a model opened again: a reading kept with it is still current while it is the same.
    /// Null when changes are not being watched (the tracker didn't start): then nothing read earlier is current.
    /// </summary>
    public static long? Version(Document doc)
    {
        if (_app is null) return null;
        try { lock (Logs) return For(doc).Version; }
        catch (Exception) { return null; }
    }

    private static void OnOpened(object? sender, DocumentOpenedEventArgs e)
    {
        try { if (e.Document is { IsFamilyDocument: false } doc) lock (Logs) Logs[Key(doc)] = new Log { Since = DateTime.Now, Version = ++_versions }; } catch (Exception) { }
    }

    private static void OnClosing(object? sender, DocumentClosingEventArgs e)
    {
        try
        {
            lock (Logs)
            {
                Logs.Remove(Key(e.Document));
                foreach (var k in Watchers.Keys.Where(k => k.Model == Key(e.Document)).ToList()) Watchers.Remove(k);
            }
        }
        catch (Exception) { }
    }

    // ---- A reader of its own (bug 183) ----------------------------------------------------------------------------
    // berth_gaps keeps every berth's list and re-reads only what changed since its last run, without taking the changes
    // that Submissions status reads (Take): each watcher has its own list of changed ids.

    private static readonly Dictionary<(string Model, string Who), Log> Watchers = new();

    /// <summary>From now on the changes of this model are kept for <paramref name="who"/> too (it has just read everything).</summary>
    public static void Watch(Document doc, string who)
    {
        try { WatchTitle(Key(doc), who); } catch (Exception) { }
    }

    /// <summary><see cref="Watch"/> by the model's title (any thread: no Revit call).</summary>
    public static void WatchTitle(string title, string who)
    {
        lock (Logs) Watchers[(title, who)] = new Log { Since = DateTime.Now };
    }

    /// <summary><see cref="TakeFor"/> by the model's title (any thread: no Revit call).</summary>
    public static Changes? TakeForTitle(string title, string who)
    {
        lock (Logs)
        {
            if (_app is null || !Watchers.TryGetValue((title, who), out var log) || log.Overflow) { Watchers.Remove((title, who)); return null; }
            Watchers.Remove((title, who));
            return new Changes(log.Since, log.Changed, log.Deleted, false);
        }
    }

    /// <summary>The changes of this model are no longer kept for <paramref name="who"/>.</summary>
    public static void Unwatch(Document doc, string who)
    {
        try { lock (Logs) Watchers.Remove((Key(doc), who)); } catch (Exception) { }
    }

    /// <summary>What changed since <paramref name="who"/> last took it; null when unknown (not watched, too many, no tracker): read everything.</summary>
    public static Changes? TakeFor(Document doc, string who)
    {
        lock (Logs)
        {
            if (_app is null || !Watchers.TryGetValue((Key(doc), who), out var log) || log.Overflow) { Watchers.Remove((Key(doc), who)); return null; }
            var taken = new Changes(log.Since, log.Changed, log.Deleted, false);
            Watchers[(Key(doc), who)] = new Log { Since = DateTime.Now };
            return taken;
        }
    }

    /// <summary>Puts back what <paramref name="who"/> took but didn't finish reading.</summary>
    public static void GiveBackFor(Document doc, string who, Changes changes)
    {
        lock (Logs)
            if (Watchers.TryGetValue((Key(doc), who), out var log)) { log.Changed.UnionWith(changes.Changed); log.Deleted.UnionWith(changes.Deleted); }
    }

    /// <summary>Each watcher of this model gets the change (called under the lock).</summary>
    private static void Feed(Document doc, DocumentChangedEventArgs e)
    {
        foreach (var w in Watchers.Where(w => w.Key.Model == Key(doc)).Select(w => w.Value))
        {
            if (w.Overflow) continue;
            foreach (var id in e.GetAddedElementIds().Concat(e.GetModifiedElementIds())) w.Changed.Add(id.Value);
            foreach (var id in e.GetDeletedElementIds()) w.Deleted.Add(id.Value);
            if (w.Changed.Count + w.Deleted.Count > Cap) { w.Overflow = true; w.Changed.Clear(); w.Deleted.Clear(); }
        }
    }

    /// <summary>The name of capture_view_image's zoom, which is always rolled back.</summary>
    public const string PictureZoom = "Sketch ProMax: zoom for image";

    private static bool OnlyPictureZoom(DocumentChangedEventArgs e)
    {
        var names = e.GetTransactionNames();
        return names.Count > 0 && names.All(n => n == PictureZoom);
    }

    private static void OnChanged(object? sender, DocumentChangedEventArgs e)
    {
        try
        {
            var doc = e.GetDocument();
            if (doc.IsFamilyDocument || doc.IsLinked) return;
            lock (Logs)
            {
                var log = For(doc);
                Feed(doc, e);
                // A picture's zoom, made and rolled back by capture_view_image, leaves the model as it was (bug 190).
                if (!OnlyPictureZoom(e)) log.Version = ++_versions;
                if (log.Overflow) return;
                foreach (var id in e.GetAddedElementIds().Concat(e.GetModifiedElementIds())) log.Changed.Add(id.Value);
                foreach (var id in e.GetDeletedElementIds()) log.Deleted.Add(id.Value);
                if (log.Changed.Count + log.Deleted.Count > Cap) { log.Overflow = true; log.Changed.Clear(); log.Deleted.Clear(); }
            }
        }
        catch (Exception) { /* best effort: the next Update status reads everything it can't trust */ }
    }

    /// <summary>The changes so far, forgotten here (a reading takes them; <see cref="GiveBack"/> if it doesn't finish).</summary>
    public static Changes Take(Document doc)
    {
        lock (Logs)
        {
            var log = For(doc);
            var taken = new Changes(log.Since, log.Changed, log.Deleted, log.Overflow || _app is null);
            log.Changed = [];
            log.Deleted = [];
            log.Overflow = false;
            return taken;
        }
    }

    /// <summary>Puts back changes a reading took but didn't finish.</summary>
    public static void GiveBack(Document doc, Changes changes)
    {
        lock (Logs)
        {
            var log = For(doc);
            log.Changed.UnionWith(changes.Changed);
            log.Deleted.UnionWith(changes.Deleted);
            log.Overflow |= changes.Overflow;
        }
    }
}
