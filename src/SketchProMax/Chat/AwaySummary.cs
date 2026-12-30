using System.Globalization;
using System.IO;
using System.Text;

namespace SketchProMax.Chat;

/// <summary>
/// "While you were away" (30 Dec 2026): when the user comes back to the PC after a quiet stretch (no keyboard or mouse for
/// <see cref="GoneAfter"/>), the chat shows one short card of what happened meanwhile: the jobs that finished, those that
/// ended with a problem or were paused, which are still working, and the Revit pop-ups Sketch ProMax answered for them.
/// It works whether or not Away mode was on; Away mode's own list (skipped steps, closed windows) is folded in. Pop-ups are
/// taken from the activity log lines of kind <see cref="PopupKind"/> (Tools.ActivityLog.Note), so whatever answers a
/// pop-up only has to log it. No Revit or WPF here (the tests compile it).
/// </summary>
internal static class AwaySummary
{
    /// <summary>The activity log kind of an answered pop-up (Revit.UnattendedDialogs and the jobs' own pop-up answers).</summary>
    public const string PopupKind = "popup_answered";

    /// <summary>The activity log kind of a pop-up that could not be answered and was left for the user.</summary>
    public const string PopupLeftKind = "popup_left";

    /// <summary>No keyboard or mouse for this long: the user is away. Using the PC again after it shows the card.</summary>
    public static readonly TimeSpan GoneAfter = TimeSpan.FromMinutes(15);

    /// <summary>Lines shown per group before "and N more" (Ahmed's rule: short text, 24 Oct 2026).</summary>
    public const int MaxLines = 5;

    /// <summary>The card's chat item name (ChatItem.Name) so the pane draws it as a card.</summary>
    public const string ItemName = "away-summary";

    private static readonly object Gate = new();
    private static readonly List<(DateTime At, string Line)> Popups = [];
    private static DateTime _left;
    private static bool _gone;

    /// <summary>The file pop-ups are kept in (set by the chat at start), so an update while away keeps them; null: memory only.</summary>
    public static string? StoreFile { get; set; }

    /// <summary>Raised (any thread) when the user comes back, with when they left (UTC).</summary>
    public static event Action<DateTime>? Back;

    private const string LeftMark = "[left] ";

    /// <summary>A pop-up was answered, or with <paramref name="left"/> left for the user (any thread). Kept for a day, the newest 200.</summary>
    public static void Popup(string line, DateTime now, bool left = false)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (Gate)
        {
            Popups.Add((now, (left ? LeftMark : "") + JobBoard.OneLine(line, 240)));
            Popups.RemoveAll(p => now - p.At > TimeSpan.FromDays(1));
            if (Popups.Count > 200) Popups.RemoveRange(0, Popups.Count - 200);
            Write();
        }
    }

    /// <summary>The pop-ups answered since <paramref name="since"/>, oldest first.</summary>
    public static List<string> PopupsSince(DateTime since)
    {
        lock (Gate) return Popups.Where(p => p.At >= since && !p.Line.StartsWith(LeftMark, StringComparison.Ordinal)).Select(p => p.Line).ToList();
    }

    /// <summary>The pop-ups left for the user since <paramref name="since"/>, oldest first.</summary>
    public static List<string> LeftSince(DateTime since)
    {
        lock (Gate) return Popups.Where(p => p.At >= since && p.Line.StartsWith(LeftMark, StringComparison.Ordinal)).Select(p => p.Line.Substring(LeftMark.Length)).ToList();
    }

    /// <summary>
    /// Every second (the freeze watch), with how long since the keyboard or mouse was used (zero: couldn't be read, counts
    /// as someone there). True when the user came back now; <see cref="Back"/> is raised with when they left.
    /// </summary>
    public static bool Watch(TimeSpan sinceInput, DateTime now)
    {
        DateTime left;
        lock (Gate)
        {
            if (sinceInput >= GoneAfter)
            {
                var from = now - sinceInput;
                if (!_gone || from < _left) _left = from;
                _gone = true;
                return false;
            }
            if (!_gone || sinceInput >= TimeSpan.FromSeconds(5)) return false;
            _gone = false;
            left = _left;
        }
        try { Back?.Invoke(left); } catch (Exception) { /* the card is best effort */ }
        return true;
    }

    /// <summary>
    /// The card's text for the time from <paramref name="since"/> to <paramref name="now"/> (UTC; <paramref name="local"/>
    /// turns times into the user's clock), or null when nothing happened. <paramref name="jobs"/>: the jobs of the chats
    /// working in this Revit; <paramref name="popups"/>: the pop-ups answered meanwhile; <paramref name="other"/>: Away
    /// mode's list (Away.Take), "" when none. First line: the heading; then one line per group.
    /// </summary>
    public static string? Build(IEnumerable<ChatJob> jobs, IReadOnlyList<string> popups, string other, DateTime since, DateTime now, Func<DateTime, DateTime>? local = null,
        IReadOnlyList<string>? leftForYou = null)
    {
        leftForYou ??= [];
        local ??= t => t.ToLocalTime();
        // Checks and reviews are part of the job they check: only the work itself is listed.
        var all = jobs.Where(j => j.ReviewOf == 0 && j.GoalCheck == 0).ToList();
        var ended = all.Where(j => j.Ended >= since && j.Ended <= now).OrderBy(j => j.Ended).ToList();
        var done = ended.Where(j => j.State == JobBoard.Done).ToList();
        var failed = ended.Where(j => j.State == JobBoard.Failed).ToList();
        var paused = ended.Where(j => j.State == JobBoard.Stopped && (j.OverBudget || j.Paused)).ToList();
        var working = all.Where(j => j.Open).OrderBy(j => j.Number).ToList();
        var others = Others(other, popups.Concat(leftForYou).ToList());
        if (done.Count + failed.Count + paused.Count + popups.Count + leftForYou.Count + others.Count == 0) return null;

        var sb = new StringBuilder($"While you were away ({local(since).ToString("HH:mm", CultureInfo.InvariantCulture)} to {local(now).ToString("HH:mm", CultureInfo.InvariantCulture)})");
        Group(sb, "Finished", done, j => JobLine(j, j.Summary));
        Group(sb, "Ended with a problem", failed, j => JobLine(j, j.Summary));
        Group(sb, "Paused", paused, j => JobLine(j, j.OverBudget ? "paused at its budget" : "paused"));
        if (working.Count > 0)
            sb.Append($"\nStill working: {string.Join(", ", working.Take(MaxLines).Select(j => $"job {j.Number}{Who(j)}"))}{More(working.Count)}");
        if (popups.Count > 0)
        {
            sb.Append($"\nPop-ups answered ({popups.Count}):");
            foreach (var p in popups.Take(MaxLines)) sb.Append("\n- ").Append(p.TrimEnd('.')).Append('.');
            if (popups.Count > MaxLines) sb.Append($"\n- and {popups.Count - MaxLines} more (get_activity_log has them all).");
        }
        if (leftForYou.Count > 0)
        {
            sb.Append($"\nPop-ups left for you ({leftForYou.Count}):");
            foreach (var p in leftForYou.Take(MaxLines)) sb.Append("\n- ").Append(p.TrimEnd('.')).Append('.');
            if (leftForYou.Count > MaxLines) sb.Append($"\n- and {leftForYou.Count - MaxLines} more (get_activity_log has them all).");
        }
        if (others.Count > 0)
        {
            sb.Append("\nAlso:");
            foreach (var o in others.Take(MaxLines)) sb.Append("\n- ").Append(o).Append('.');
            if (others.Count > MaxLines) sb.Append($"\n- and {others.Count - MaxLines} more.");
        }
        return sb.ToString();
    }

    private static void Group(StringBuilder sb, string heading, List<ChatJob> jobs, Func<ChatJob, string> line)
    {
        if (jobs.Count == 0) return;
        sb.Append($"\n{heading} ({jobs.Count}):");
        foreach (var j in jobs.Take(MaxLines)) sb.Append("\n- ").Append(line(j));
        if (jobs.Count > MaxLines) sb.Append($"\n- and {jobs.Count - MaxLines} more (the jobs list has them all).");
    }

    private static string JobLine(ChatJob j, string what)
    {
        var said = FirstSentence(what);
        return $"Job {j.Number}{Who(j)} \"{JobBoard.OneLine(j.Title, 60)}\"" + (said.Length > 0 ? ": " + said : "");
    }

    private static string Who(ChatJob j) => j.Worker >= 0 && JobBoard.WorkerName(j.Worker) is { Length: > 0 } name ? $" ({name})" : "";

    private static string More(int count) => count > MaxLines ? $" and {count - MaxLines} more" : "";

    /// <summary>The first sentence of a job's report, one line, at most 140 characters.</summary>
    internal static string FirstSentence(string text)
    {
        var line = JobBoard.OneLine((text ?? "").Replace("**", "").Replace("`", ""), 400);
        var cut = -1;
        for (var k = 0; k < line.Length - 1; k++)
            if (line[k] is '.' or '!' or '?' && line[k + 1] == ' ' && k >= 20) { cut = k + 1; break; }
        if (cut > 0) line = line.Substring(0, cut);
        return JobBoard.OneLine(line, 140).TrimEnd('.');
    }

    /// <summary>Away mode's list without the pop-ups already listed (both record them while Away is on).</summary>
    private static List<string> Others(string other, IReadOnlyList<string> popups)
    {
        var text = (other ?? "").Trim();
        const string head = "While you were away:";
        if (text.StartsWith(head, StringComparison.Ordinal)) text = text.Substring(head.Length);
        var said = new HashSet<string>(popups.Select(p => p.Trim().TrimEnd('.')), StringComparer.Ordinal);
        return text.Split(new[] { ". " }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim().TrimEnd('.'))
            .Where(s => s.Length > 0 && !said.Contains(s) && !popups.Any(p => p.Contains(s)) && !SamePopup(s, popups))
            .ToList();
    }

    /// <summary>Away mode's "Revit asked "X": answered ..." when a pop-up line already quotes the same "X".</summary>
    private static bool SamePopup(string line, IReadOnlyList<string> popups)
    {
        var open = line.IndexOf('"');
        var close = open >= 0 ? line.IndexOf('"', open + 1) : -1;
        if (open < 0 || close <= open + 1) return false;
        var asked = line.Substring(open, close - open + 1);
        return popups.Any(p => p.Contains(asked));
    }

    /// <summary>Reads the pop-ups back after an update or a restart.</summary>
    public static void Restore()
    {
        try
        {
            if (StoreFile is not { } file || !File.Exists(file)) return;
            var now = DateTime.UtcNow;
            lock (Gate)
            {
                Popups.Clear();
                foreach (var row in File.ReadAllLines(file))
                {
                    var tab = row.IndexOf('\t');
                    if (tab <= 0 || !DateTime.TryParse(row.Substring(0, tab), CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) || now - at > TimeSpan.FromDays(1)) continue;
                    Popups.Add((at, row.Substring(tab + 1)));
                }
            }
        }
        catch (Exception) { /* none kept */ }
    }

    private static void Write()
    {
        try
        {
            if (StoreFile is not { } file) return;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllLines(file, Popups.Select(p => p.At.ToString("o", CultureInfo.InvariantCulture) + "\t" + p.Line.Replace('\t', ' ').Replace('\n', ' ')));
        }
        catch (Exception) { /* kept in memory */ }
    }

    /// <summary>For the tests: forgets the pop-ups and that the user was gone.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            Popups.Clear();
            _gone = false;
            _left = default;
        }
    }
}
