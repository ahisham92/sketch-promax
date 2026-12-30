using System.Text.Json;

namespace SketchProMax.Chat;

/// <summary>
/// The Sketch ProMax window (bug 187, 30 Dec 2026: "I can not answer questions, it's almost frozen and I can't click on
/// anything because Revit is always not responding"). The chat pane lives on Revit's thread, so while a job's step holds
/// Revit it can't take a click. This small window runs on a thread of its own in each Revit and never touches Revit:
/// it shows the chat's open questions and jobs from a snapshot the pane writes when Revit is free, and what the user does
/// there (an answer, a message, a pause) is written to disk first and only then shown as received. The pane that holds the
/// chat takes the answers and messages from that inbox when Revit is free; a pause is read by the bridge before a job's
/// next step, off Revit's thread. Pure (the tests compile it).
/// </summary>
internal static class CompanionMath
{
    /// <summary>The window opens by itself once Revit has been held this long.</summary>
    public static readonly TimeSpan OpenAfterHeld = TimeSpan.FromSeconds(5);

    /// <summary>A snapshot older than this is shown as old.</summary>
    public static readonly TimeSpan SnapshotFresh = TimeSpan.FromSeconds(30);

    public sealed record Question(int Number, string From, string Text, List<string> Options, int Recommended);

    public sealed record JobLine(int Number, string Name, string State);

    /// <summary>What the pane last saw: the chat, the models it works on, its open questions and jobs.</summary>
    public sealed record Snapshot(string ChatKey, string ChatName, List<string> Models, List<Question> Questions, List<JobLine> Jobs, DateTime At, int Pid);

    /// <summary>One thing the user did in the window. Kind: answer (Number, Text), message (Text).</summary>
    public sealed record Entry(string Id, string Kind, int Number, string Text, DateTime At);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public static string Line(Entry e) => JsonSerializer.Serialize(e, Json);

    /// <summary>The inbox's entries; a line cut short (Revit closed while it was written) is skipped.</summary>
    public static List<Entry> Parse(IEnumerable<string> lines)
    {
        var list = new List<Entry>();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try { if (JsonSerializer.Deserialize<Entry>(line, Json) is { Id.Length: > 0 } e) list.Add(e); }
            catch (JsonException) { }
        }
        return list;
    }

    /// <summary>The entries not taken yet (<paramref name="taken"/>: their ids).</summary>
    public static List<Entry> NotTaken(List<Entry> all, ISet<string> taken) => all.Where(e => !taken.Contains(e.Id)).ToList();

    public static string Serialize(Snapshot s) => JsonSerializer.Serialize(s, Json);

    public static Snapshot? ReadSnapshot(string text)
    {
        try { return JsonSerializer.Deserialize<Snapshot>(text, Json); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// The snapshot for a window showing <paramref name="model"/>: the newest one whose chat works on that model, else
    /// the newest of all (a window that works with no chat of its own still shows the one at work).
    /// </summary>
    public static Snapshot? For(IEnumerable<Snapshot> all, string? model)
    {
        var list = all.OrderByDescending(s => s.At).ToList();
        if (!string.IsNullOrEmpty(model))
            foreach (var s in list)
                if (s.Models.Any(m => Same(m, model!))) return s;
        return list.FirstOrDefault();
    }

    /// <summary>Model titles compared without the user-name suffix of a local copy and the .rvt.</summary>
    public static bool Same(string a, string b) => string.Equals(Bare(a), Bare(b), StringComparison.OrdinalIgnoreCase);

    public static string Bare(string title)
    {
        var t = title.Trim();
        if (t.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase)) t = t[..^4];
        var at = t.LastIndexOf('_');
        // A local copy is "<central>_<user name>" with a dot in the user name (ahmed.smith): drop that part.
        if (at > 0 && t[(at + 1)..].Contains('.')) t = t[..at];
        return t;
    }

    /// <summary>Hold states. All: no job step starts in any Revit. A process id: none starts in that Revit.</summary>
    public sealed record Hold(bool All, List<int> Windows);

    public static Hold ReadHold(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new(false, []);
        try { return JsonSerializer.Deserialize<Hold>(text!, Json) ?? new(false, []); }
        catch (JsonException) { return new(false, []); }
    }

    public static string WriteHold(Hold h) => JsonSerializer.Serialize(h, Json);

    public static bool Holds(Hold h, int pid) => h.All || h.Windows.Contains(pid);

    /// <summary>The window opens by itself: Revit held a while, or a question is waiting that the user hasn't seen here.</summary>
    public static bool OpenNow(TimeSpan held, int openQuestions, int seenQuestions) =>
        held >= OpenAfterHeld || openQuestions > seenQuestions;

    /// <summary>What the window says about an entry once it is on disk.</summary>
    public static string Received(Entry e) => e.Kind == "answer"
        ? $"Answer to Q{e.Number} saved. It reaches the chat as soon as Revit is free."
        : "Message saved. It reaches the chat as soon as Revit is free.";
}
