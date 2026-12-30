namespace SketchProMax.Tools;

/// <summary>
/// Code calls stopped at the time limit (bug 184). A change keeps what it finished up to the loop step where it stopped
/// (one Undo step) and says what was done and what is left; the same code sent again unchanged is not run, because it
/// would stop at the same place again, and for a change it would do the finished part twice. The coordinator, 30 Dec
/// 2026: a tagging batch in a port model ran past 90 s, lost all its finished work and was run again, three times.
/// Revit-free, so the tests check it.
/// </summary>
internal static class TimedOutCode
{
    /// <summary>How long an exact copy of a stopped call is refused.</summary>
    public static readonly TimeSpan Remember = TimeSpan.FromMinutes(45);

    private sealed record Stop(DateTime At, int Seconds, bool Kept, int Refused);

    private static readonly Dictionary<string, Stop> Stopped = new(StringComparer.Ordinal);

    /// <summary>The code with its whitespace evened out, so a copy re-indented is the same code.</summary>
    public static string Key(string code) =>
        string.Join(" ", (code ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>A call stopped at the limit; <paramref name="kept"/>: what it changed so far was kept.</summary>
    public static void Note(string code, int seconds, bool kept, DateTime now)
    {
        lock (Stopped)
        {
            foreach (var old in Stopped.Where(p => now - p.Value.At > Remember).Select(p => p.Key).ToList()) Stopped.Remove(old);
            Stopped[Key(code)] = new Stop(now, seconds, kept, 0);
        }
    }

    /// <summary>
    /// Why this code is not run again (null: run it). A change whose finished part was kept is always refused while
    /// remembered; code that kept nothing is refused once, then runs if sent unchanged once more (Revit was only busy).
    /// </summary>
    public static string? Refusal(string code, DateTime now)
    {
        lock (Stopped)
        {
            if (!Stopped.TryGetValue(Key(code), out var stop)) return null;
            if (now - stop.At > Remember || now < stop.At) { Stopped.Remove(Key(code)); return null; }
            if (!stop.Kept && stop.Refused > 0) { Stopped.Remove(Key(code)); return null; }
            Stopped[Key(code)] = stop with { Refused = stop.Refused + 1 };
            var ago = Math.Max(1, (int)(now - stop.At).TotalMinutes);
            return stop.Kept
                ? $"Not run: this exact code stopped at the {stop.Seconds} s limit {ago} min ago, and what it had finished was kept in the model. " +
                  "Running it again would do that part twice and stop at the same place. Read its log for what was done, then send code for " +
                  "only what is left, in a smaller batch (or the same work through a smaller view: a dependent or part view instead of a whole-quay parent)."
                : $"Not run: this exact code stopped at the {stop.Seconds} s limit {ago} min ago and would stop at the same place again. " +
                  "Split it (fewer elements per call), filter what it collects, or work in a smaller view. If Revit was only busy then, send it unchanged once more and it runs.";
        }
    }

    /// <summary>The answer of a change stopped at the limit whose finished part was kept.</summary>
    public static object KeptAnswer(int seconds, string why, string log) => new
    {
        result = (object?)null,
        stoppedAtLimit = $"Stopped after {seconds} s at a loop step ({why.Split('.')[0].Trim()}). What it did up to there is KEPT in the model (one Undo step).",
        log = log.Length > 0 ? log : null,
        next = log.Length > 0
            ? "The log above says what was done. Send code for ONLY what is left, in a smaller batch; don't send this code again (it is refused: it would redo the finished part)."
            : "It logged nothing, so what was finished isn't listed: read the model for what this code made (for example the elements in the view) before sending the rest. Log each item as it is done next time.",
    };

    /// <summary>Whether an answer is a stopped call's (it is not noted as code that worked).</summary>
    public static bool IsStopped(string text) => text.Contains("\"stoppedAtLimit\":", StringComparison.Ordinal);
}
