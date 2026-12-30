using System.Text;

namespace SketchProMax.Chat;

/// <summary>
/// What the user changed by hand in Revit while they had a job taken over (Take over / Hand back on a job's card): the
/// elements added, changed and deleted, by model, with their categories and the Revit commands (transaction names) that
/// did it. Changes made by any Sketch ProMax call (the other jobs keep working meanwhile) are not the user's and are left
/// out, and so are a sync's reloads of colleagues' work. On Hand back the job is told exactly this, so it reads those
/// elements back and builds on them instead of undoing or redoing them. Fed from Revit's DocumentChanged (TimeLog, the one
/// subscription); no Revit or WPF here (the tests compile it). Kept in memory only: after a restart the job is told the
/// changes couldn't be listed.
/// </summary>
internal static class HandEdits
{
    /// <summary>Most element ids kept per kind of change and model (past it the rest isn't listed).</summary>
    public const int MaxIds = 50_000;

    /// <summary>Most ids written into the hand-back message per kind of change.</summary>
    public const int ShownIds = 60;

    private sealed class Model
    {
        public readonly HashSet<long> Added = [], Changed = [], Deleted = [];
        public readonly Dictionary<string, int> Categories = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int> Commands = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class Watch
    {
        public DateTime From;
        public readonly Dictionary<string, Model> Models = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Watch> Watches = new(StringComparer.Ordinal);
    private static int _toolDepth;

    /// <summary>True while a job is taken over (DocumentChanged then has something to record).</summary>
    public static bool Watching
    {
        get { lock (Gate) return Watches.Count > 0; }
    }

    /// <summary>Take over: from now on the user's changes are kept for <paramref name="jobKey"/>.</summary>
    public static void Start(string jobKey, DateTime now)
    {
        lock (Gate) Watches[jobKey] = new Watch { From = now };
    }

    /// <summary>A Sketch ProMax call runs in Revit (the bridge): its changes are not the user's.</summary>
    public static void ToolStarted()
    {
        lock (Gate) _toolDepth++;
    }

    public static void ToolEnded()
    {
        lock (Gate) _toolDepth = Math.Max(0, _toolDepth - 1);
    }

    /// <summary>True while a Sketch ProMax call runs in Revit.</summary>
    public static bool InTool
    {
        get { lock (Gate) return _toolDepth > 0; }
    }

    /// <summary>
    /// Not the user's own changes: a sync with central (or Reload Latest) bringing in colleagues' work, and Sketch ProMax's
    /// own work outside a call (Lifeline, BIM-ready filling, the field test), whose transactions carry its name.
    /// </summary>
    public static bool NotByHand(IEnumerable<string> commands) =>
        commands.Any(c => c.IndexOf("Synchroniz", StringComparison.OrdinalIgnoreCase) >= 0 || c.IndexOf("Reload Latest", StringComparison.OrdinalIgnoreCase) >= 0
                          || c.StartsWith("Sketch ProMax", StringComparison.OrdinalIgnoreCase) || c.StartsWith("Field test", StringComparison.OrdinalIgnoreCase)
                          || c.StartsWith("Self-test", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// One committed, undone or redone transaction in <paramref name="model"/> outside any Sketch ProMax call: kept for
    /// every job taken over now. <paramref name="category"/> names an added or changed element's category ("" unknown).
    /// An element added and then deleted again counts as neither.
    /// </summary>
    public static void Record(string model, IReadOnlyCollection<long> added, IReadOnlyCollection<long> changed, IReadOnlyCollection<long> deleted,
        IEnumerable<string> commands, Func<long, string> category)
    {
        var names = commands.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList();
        lock (Gate)
        {
            if (Watches.Count == 0 || _toolDepth > 0 || NotByHand(names)) return;
            var cats = new Dictionary<long, string>();
            string Cat(long id) => cats.TryGetValue(id, out var c) ? c : cats[id] = category(id) ?? "";
            foreach (var watch in Watches.Values)
            {
                if (!watch.Models.TryGetValue(model, out var m)) watch.Models[model] = m = new Model();
                foreach (var name in names) m.Commands[name] = m.Commands.TryGetValue(name, out var n) ? n + 1 : 1;
                foreach (var id in added)
                    if (m.Added.Count < MaxIds && m.Added.Add(id)) Count(m, Cat(id));
                foreach (var id in changed)
                    if (!m.Added.Contains(id) && m.Changed.Count < MaxIds && m.Changed.Add(id)) Count(m, Cat(id));
                foreach (var id in deleted)
                {
                    // Added and deleted again while taken over: nothing to tell.
                    if (m.Added.Remove(id)) continue;
                    m.Changed.Remove(id);
                    if (m.Deleted.Count < MaxIds) m.Deleted.Add(id);
                }
            }
        }
    }

    private static void Count(Model m, string category)
    {
        if (category.Length == 0) return;
        m.Categories[category] = m.Categories.TryGetValue(category, out var n) ? n + 1 : 1;
    }

    /// <summary>Since when the job's changes are kept, or null when it has no watch (Revit restarted since it was taken over).</summary>
    public static DateTime? Since(string jobKey)
    {
        lock (Gate) return Watches.TryGetValue(jobKey, out var w) ? w.From : null;
    }

    /// <summary>
    /// Hand back: what the user changed by hand since Take over, as the job reads it (and forgotten here). Null when
    /// nothing was kept for the job (Revit or Sketch ProMax restarted since): the job is told to read the area back itself.
    /// </summary>
    public static string? Take(string jobKey)
    {
        Watch? watch;
        lock (Gate)
        {
            if (!Watches.TryGetValue(jobKey, out watch)) return null;
            Watches.Remove(jobKey);
        }
        return Describe(watch);
    }

    /// <summary>Stops keeping changes for the job (it was stopped or removed instead of handed back).</summary>
    public static void Drop(string jobKey)
    {
        lock (Gate) Watches.Remove(jobKey);
    }

    private static string Describe(Watch watch)
    {
        var models = watch.Models.Where(kv => kv.Value.Added.Count + kv.Value.Changed.Count + kv.Value.Deleted.Count > 0).ToList();
        if (models.Count == 0) return "";
        var sb = new StringBuilder();
        foreach (var kv in models)
        {
            var m = kv.Value;
            sb.Append($"In \"{kv.Key}\": ");
            var parts = new List<string>();
            if (m.Added.Count > 0) parts.Add($"{m.Added.Count} element(s) added{Ids(m.Added)}");
            if (m.Changed.Count > 0) parts.Add($"{m.Changed.Count} changed{Ids(m.Changed)}");
            if (m.Deleted.Count > 0) parts.Add($"{m.Deleted.Count} deleted{Ids(m.Deleted)}");
            sb.Append(string.Join("; ", parts)).Append('.');
            if (m.Categories.Count > 0)
                sb.Append(" Categories: ").Append(string.Join(", ", m.Categories.OrderByDescending(c => c.Value).Take(12).Select(c => $"{c.Key} ({c.Value})"))).Append('.');
            if (m.Commands.Count > 0)
                sb.Append(" Revit commands used: ").Append(string.Join(", ", m.Commands.OrderByDescending(c => c.Value).Take(12).Select(c => c.Value > 1 ? $"{c.Key} ×{c.Value}" : c.Key))).Append('.');
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    private static string Ids(HashSet<long> ids)
    {
        var shown = ids.OrderBy(i => i).Take(ShownIds).ToList();
        return " (ids " + string.Join(", ", shown) + (ids.Count > shown.Count ? $", and {ids.Count - shown.Count} more" : "") + ")";
    }

    /// <summary>
    /// The message a job gets on Hand back: what the user did meanwhile (<paramref name="changes"/>: <see cref="Take"/>'s
    /// text, "" nothing, null not known), to be read back and kept, then carry on with what is left.
    /// </summary>
    public static string HandBackMessage(string? changes, DateTime from, DateTime to)
    {
        var minutes = Math.Max(1, (int)Math.Round((to - from).TotalMinutes));
        var what = changes switch
        {
            null => "Their changes by hand couldn't be listed (Revit or Sketch ProMax restarted meanwhile), so read back in the model what your part covers now before you change anything.",
            "" => "They made no change to the model by hand (they may have only looked, or changed nothing your part needs). Check the model is as you left it, then go on.",
            _ => "What they changed by hand (other jobs' changes left out):\n" + changes,
        };
        return "The user took this job over for about " + minutes + " minute" + (minutes == 1 ? "" : "s") + " and did part of it by hand in Revit; they have now handed it back to you.\n" +
               what + "\n" +
               "First read those elements back (query them by id) and compare them with your task. Their changes are deliberate: keep them as they are, " +
               "never undo, move, delete or redo them, and use them as the starting point (the same types, sizes and positions for the rest). " +
               "Then carry on with only what is still left of your task, without doing anything twice. If something they did conflicts with your task, " +
               "follow what they did and say so in one line in your report.";
    }

    /// <summary>For the tests.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            Watches.Clear();
            _toolDepth = 0;
        }
    }
}
