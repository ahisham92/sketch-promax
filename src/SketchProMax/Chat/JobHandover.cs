using System.Text;
using System.Text.Json;

namespace SketchProMax.Chat;

/// <summary>
/// A long chat job goes on in a fresh, short conversation (bug 174). On 30 Dec 2026 one job took 206 steps, and by the
/// end each step re-read a conversation of about 295,000 tokens; another averaged about 400,000 tokens a step. So every
/// step took 15 to 20 seconds even when Revit did nothing. After <see cref="DefaultSteps"/> steps (Settings > Chat), at
/// the end of a step with no call of the job's still running, the job's conversation is replaced by one message built
/// from its transcript: every message it was sent, word for word (the user's request, answers, limits and attached
/// files are in them), what it changed with the results (element ids), what failed or Revit refused, the saved code and
/// ready-made tools it used, the Revit calls still running, and its own latest notes. No Revit here (tests compile it).
/// </summary>
internal static class JobHandover
{
    public const int DefaultSteps = 40;
    public static readonly int[] Choices = [0, 20, 30, 40, 60, 80, 120];

    /// <summary>How a handover message starts, so the next handover knows it.</summary>
    public const string Mark = "[Handover of job ";
    private const string CarryOnLine = "Carry on now with the next step that isn't done.";

    /// <summary>The most characters of one change's result kept, and of one recent read's.</summary>
    private const int ChangeChars = 1000, ReadChars = 400, ErrorChars = 400;
    /// <summary>Reads whose results are kept (the latest); earlier ones are named only.</summary>
    private const int ReadsKept = 12;

    // ---- Bug 181 ------------------------------------------------------------------------------------------------------
    // 30 Dec 2026, a port model's job 11: each handover was about twice the one before (63,000, 137,000, 289,000, 589,000,
    // 1.19 million, 2.41 million characters), until the fresh conversation itself was "Prompt is too long" and the job
    // stopped after two retries. The transcripts of a newer Claude Code also hold "api-request-blob" lines, a copy of each
    // request, and the handover took that copy of its own first message for one more message, so it carried itself twice.

    /// <summary>A conversation this many tokens past where it began is handed over at the end of a step, whatever its steps.</summary>
    public const long GrowthTokens = 200_000;
    /// <summary>Not before this many steps, so a conversation that starts big is not handed over again at once.</summary>
    public const int MinSteps = 5;
    /// <summary>Handovers for "Prompt is too long" in a row, at most.</summary>
    public const int MaxTooLong = 2;
    /// <summary>The longest handover message, in characters (about 100,000 tokens); longer, the oldest parts are shortened.</summary>
    public const int MaxChars = 400_000;

    /// <summary>The conversation grew by <see cref="GrowthTokens"/> since its first request.</summary>
    public static bool TooBig(long tokens, long first) => tokens > 0 && tokens - Math.Max(0, first) >= GrowthTokens;

    /// <summary>The job ended because its request was too big for the model.</summary>
    public static bool IsTooLong(string message) =>
        message.IndexOf("Prompt is too long", StringComparison.OrdinalIgnoreCase) >= 0 || message.IndexOf("prompt_too_long", StringComparison.OrdinalIgnoreCase) >= 0
        || message.IndexOf("context window", StringComparison.OrdinalIgnoreCase) >= 0 && message.IndexOf("exceed", StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>Sections of an earlier handover that the new one says afresh, or that are out of date by now: dropped.</summary>
    private static readonly string[] Stale =
    [
        "== What you read", "== Failed or refused", "== Sent just before the move", "== The model you work on", "== Still running in Revit",
        "== Your plan as you last left it", "== Your latest notes", "== Saved code and ready-made tools used",
    ];

    /// <summary>An earlier handover's text with only what stays true: the messages and the changes made.</summary>
    internal static string Lasting(string earlier)
    {
        var lines = earlier.Split('\n');
        var sb = new StringBuilder();
        var skip = false;
        foreach (var line in lines)
        {
            if (line.StartsWith("== ", StringComparison.Ordinal) || line.StartsWith("======== ", StringComparison.Ordinal))
                skip = Stale.Any(x => line.StartsWith(x, StringComparison.Ordinal));
            if (!skip) sb.Append(line).Append('\n');
        }
        return sb.ToString().Trim();
    }

    internal sealed record Call(string Id, string Tool, string What, string Input)
    {
        public string Result = "";
        public bool? Failed;
    }

    /// <summary>
    /// The first message of the fresh conversation for job <paramref name="number"/> from its transcript
    /// <paramref name="lines"/>. <paramref name="changes"/> says which tools change the model. <paramref name="seen"/>: the
    /// latest steps' answers by call id, in case the transcript doesn't have them yet.
    /// </summary>
    public static string Build(IEnumerable<string> lines, int number, string title, int steps, Func<string, bool> changes,
        IReadOnlyDictionary<string, (string Text, bool Failed)>? seen = null)
    {
        var sent = new List<(string Label, string Text)>();
        var calls = new List<Call>();
        var byId = new Dictionary<string, Call>(StringComparer.Ordinal);
        var notes = new List<string>();
        foreach (var raw in lines)
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(raw); }
            catch (JsonException) { continue; }
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) continue;
                // Only the conversation itself: not Claude Code's copies of requests ("api-request-blob") or other records (bug 181).
                if (root.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() is not ("user" or "assistant")) continue;
                var role = message.TryGetProperty("role", out var r) ? r.GetString() : null;
                // Claude Code's own additions (context reminders, command output) aren't messages to the job.
                if (root.TryGetProperty("isMeta", out var meta) && meta.ValueKind == JsonValueKind.True) continue;
                if (!message.TryGetProperty("content", out var content)) continue;
                if (content.ValueKind == JsonValueKind.String)
                {
                    var text = content.GetString() ?? "";
                    if (role == "user" && Said(text)) sent.Add(("", text));
                    else if (role == "assistant" && text.Trim().Length > 0) notes.Add(text.Trim());
                    continue;
                }
                if (content.ValueKind != JsonValueKind.Array) continue;
                var userText = new StringBuilder();
                var answers = content.EnumerateArray().Any(x => x.TryGetProperty("type", out var xt) && xt.GetString() == "tool_result");
                foreach (var part in content.EnumerateArray())
                {
                    var type = part.TryGetProperty("type", out var t) ? t.GetString() : null;
                    if (type == "text" && part.TryGetProperty("text", out var tx))
                    {
                        // Text beside answers is Claude Code's ("Tool loaded."); the job's own messages come alone.
                        if (role == "user" && !answers && Said(tx.GetString())) userText.Append(userText.Length > 0 ? "\n\n" : "").Append(tx.GetString());
                        else if (role == "assistant" && (tx.GetString() ?? "").Trim().Length > 0) notes.Add(tx.GetString()!.Trim());
                    }
                    else if (type == "tool_use" && part.TryGetProperty("id", out var id) && part.TryGetProperty("name", out var n))
                    {
                        var name = n.GetString() ?? "";
                        var bare = name.Substring(name.LastIndexOf("__", StringComparison.Ordinal) is var at and >= 0 ? at + 2 : 0);
                        var input = part.TryGetProperty("input", out var inp) ? inp : default;
                        var what = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";
                        var call = new Call(id.GetString() ?? "", bare, what, input.ValueKind == JsonValueKind.Undefined ? "" : input.GetRawText());
                        calls.Add(call);
                        byId[call.Id] = call;
                    }
                    else if (type == "tool_result" && part.TryGetProperty("tool_use_id", out var use) && byId.TryGetValue(use.GetString() ?? "", out var done))
                    {
                        done.Result = ResultText(part);
                        done.Failed = part.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True || LooksFailed(done.Result);
                        if (Aside(done.Result) is { Length: > 0 } aside) sent.Add(($" (sent while you worked, with your {done.Tool} step)", aside));
                    }
                }
                if (role == "user" && userText.Length > 0) sent.Add(("", userText.ToString()));
            }
        }
        foreach (var pair in seen ?? new Dictionary<string, (string, bool)>())
        {
            if (!byId.TryGetValue(pair.Key, out var last) || last.Failed is not null) continue;
            var (lastResult, lastFailed) = pair.Value;
            (last.Result, last.Failed) = (lastResult ?? "", lastFailed || LooksFailed(lastResult ?? ""));
            if (Aside(last.Result) is { Length: > 0 } aside) sent.Add(($" (sent while you worked, with your {last.Tool} step)", aside));
        }

        // A call that went on as a Revit job gets the answer wait_for_job collected for it.
        var started = new Dictionary<string, Call>(StringComparer.Ordinal);
        foreach (var c in calls.Where(c => c.Failed is not null).ToList())
        {
            foreach (System.Text.RegularExpressions.Match m in Finished.Matches(c.Result))
                if (started.TryGetValue(m.Groups[1].Value, out var origin) && origin != c)
                    (origin.Result, origin.Failed) = (c.Result, c.Failed == true || m.Groups[2].Value != "finished");
            foreach (System.Text.RegularExpressions.Match m in StillRunning.Matches(c.Result))
                started[m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value] = c;
        }

        var sb = new StringBuilder();
        sb.Append(Mark).Append(number).Append(" \"").Append(title).Append("\"]\n")
          .Append($"Sketch ProMax moved this job to a fresh conversation after {steps} steps, so each step has less to read again. ")
          .Append("Nothing is lost: below is every message you were sent, word for word, and what you have done. Carry on from where you ")
          .Append("stopped. Never redo a step listed as done (it is in the model already), never ask again what a message below answers, and ")
          .Append("read the model only for what this doesn't say.\n");

        // The messages: the first is the task (with the user's words, rules and files); a handover's own first message
        // is kept whole, so what came before it carries on.
        // A conversation that began with a handover: that handover is kept whole (its messages and work), then the rest.
        if (sent.Count > 0 && sent[0].Text.TrimStart().StartsWith(Mark, StringComparison.Ordinal))
        {
            var earlier = sent[0].Text.Trim();
            var from = earlier.IndexOf("\n== ", StringComparison.Ordinal);
            var end = earlier.LastIndexOf(CarryOnLine, StringComparison.Ordinal);
            earlier = earlier.Substring(from < 0 ? 0 : from + 1, (end > from ? end : earlier.Length) - (from < 0 ? 0 : from + 1)).Trim();
            sb.Append("\n======== Handed over from your earlier conversations (all still true) ========\n").Append(Lasting(earlier)).Append('\n')
              .Append("\n======== Since then, in the last conversation ========\n");
            sent.RemoveAt(0);
        }
        // The same message twice (a copy of a request, a resend): once.
        sent = sent.Where((m, i) => sent.FindIndex(x => x.Text.Trim() == m.Text.Trim()) == i).ToList();
        sb.Append("\n== Every message you were sent, in order, word for word ==\n");
        if (sent.Count == 0) sb.Append("None since.\n");
        for (var i = 0; i < sent.Count; i++)
            sb.Append($"\n--- Message {i + 1}{sent[i].Label} ---\n").Append(sent[i].Text.Trim()).Append('\n');

        var ran = calls.Where(c => c.Failed is not null).ToList();
        var changed = ran.Where(c => c.Failed == false && changes(c.Tool) && !Quiet(c.Tool)).ToList();
        sb.Append("\n== Done in the last conversation: changes to the model (all finished) ==\n");
        if (changed.Count == 0) sb.Append("None.\n");
        foreach (var c in changed)
            sb.Append($"- {c.Tool}{(c.What.Length > 0 ? ": " + OneLine(c.What, 200) : "")}{Args(c)} -> {OneLine(c.Result, ChangeChars)}\n");

        var reads = ran.Where(c => c.Failed == false && !changes(c.Tool) && !Quiet(c.Tool)).ToList();
        if (reads.Count > 0)
        {
            sb.Append("\n== What you read (the latest with their answers; read again only if the model changed there since) ==\n");
            var cut = Math.Max(0, reads.Count - ReadsKept);
            if (cut > 0) sb.Append("Earlier: ").Append(string.Join("; ", reads.Take(cut).Select(c => c.Tool + (c.What.Length > 0 ? " (" + OneLine(c.What, 80) + ")" : "")))).Append('\n');
            foreach (var c in reads.Skip(cut))
                sb.Append($"- {c.Tool}{(c.What.Length > 0 ? ": " + OneLine(c.What, 160) : "")}{Args(c)} -> {OneLine(c.Result, ReadChars)}\n");
        }

        // The same call refused the same way is listed once; the latest 15.
        var failed = ran.Where(c => c.Failed == true && !Quiet(c.Tool)).GroupBy(c => c.Tool + "|" + c.What + "|" + OneLine(c.Result, 60)).Select(g => g.Last()).ToList();
        failed = failed.Skip(Math.Max(0, failed.Count - 15)).ToList();
        if (failed.Count > 0)
        {
            sb.Append("\n== Failed or refused (don't send these again the same way) ==\n");
            foreach (var c in failed)
                sb.Append($"- {c.Tool}{(c.What.Length > 0 ? ": " + OneLine(c.What, 160) : "")}{Args(c)} -> {OneLine(c.Result, ErrorChars)}\n");
        }

        // Sent just before the move, with no answer seen: it may have run.
        var unseen = calls.Where(c => c.Failed is null && !Quiet(c.Tool)).ToList();
        if (unseen.Count > 0)
        {
            sb.Append("\n== Sent just before the move, answer not seen (check in the model whether it happened before doing it again) ==\n");
            foreach (var c in unseen) sb.Append($"- {c.Tool}{(c.What.Length > 0 ? ": " + OneLine(c.What, 160) : "")}{Args(c)}\n");
        }

        var kept = Kept(calls);
        if (kept.Count > 0) sb.Append("\n== Saved code and ready-made tools used (use them again rather than writing new code) ==\n").Append(string.Join("\n", kept)).Append('\n');

        // The model it works on (use_revit_model picks it for its calls).
        if (ran.LastOrDefault(c => c.Tool == "use_revit_model" && c.Failed == false) is { } model)
            sb.Append("\n== The model you work on ==\n").Append(OneLine(model.Result, 300)).Append(" Pick it again with use_revit_model ").Append(OneLine(model.Input, 200)).Append(" before your first call.\n");

        var running = Running(ran);
        if (running.Count > 0)
            sb.Append("\n== Still running in Revit (collect each first with wait_for_job and its job_id) ==\n").Append(string.Join("\n", running)).Append('\n');

        // Its plan, as it last wrote it (TodoWrite / TaskCreate / TaskUpdate).
        if (Plan(calls) is { Length: > 0 } plan) sb.Append("\n== Your plan as you last left it ==\n").Append(plan).Append('\n');
        if (notes.Count > 0)
        {
            sb.Append("\n== Your latest notes ==\n");
            foreach (var n in notes.Skip(Math.Max(0, notes.Count - 3))) sb.Append("- ").Append(OneLine(n, 1500)).Append('\n');
        }
        sb.Append('\n').Append(CarryOnLine);
        return Fit(sb.ToString());
    }

    /// <summary>
    /// A handover no longer than <see cref="MaxChars"/>: past that, the earlier conversations' part is cut from its start
    /// (its oldest changes and messages), with a line that says so. The newest conversation's part stays whole.
    /// </summary>
    internal static string Fit(string text)
    {
        if (text.Length <= MaxChars) return text;
        const string from = "\n======== Handed over from your earlier conversations (all still true) ========\n";
        const string since = "\n======== Since then, in the last conversation ========\n";
        var a = text.IndexOf(from, StringComparison.Ordinal);
        var b = text.IndexOf(since, StringComparison.Ordinal);
        if (a >= 0 && b > a)
        {
            var older = text.Substring(a + from.Length, b - a - from.Length);
            var over = text.Length - MaxChars + 200;
            if (over < older.Length)
            {
                var cut = older.IndexOf('\n', over) is var nl and > 0 ? nl + 1 : over;
                return text.Substring(0, a + from.Length) + "(The oldest part was cut to keep this short; the model has it all.)\n" + older.Substring(cut) + text.Substring(b);
            }
            text = text.Substring(0, a) + text.Substring(b);
        }
        return text.Length <= MaxChars ? text : text.Substring(0, MaxChars - CarryOnLine.Length - 40) + "\n…(cut)\n\n" + CarryOnLine;
    }

    /// <summary>Calls that are about the job itself, not the model: not listed as reads or failures.</summary>
    private static bool Quiet(string tool) => tool is "wait_for_job" or "TodoWrite" or "TaskCreate" or "TaskUpdate" or "TaskList" or "TaskGet" or "ToolSearch"
        or "worked_code" or "list_learned_tools" or "memory_note" or "chat_questions" or "chat_jobs" or "use_revit_model" or "list_revit_models"
        or "cancel_job" or "ask_user";

    private static string Args(Call c)
    {
        if (c.Tool is "run_revit_code" or "run_revit_query_code")
        {
            // Code run from saved code says so; code written out is not copied (its result says what it did).
            try
            {
                using var doc = JsonDocument.Parse(c.Input);
                if (doc.RootElement.TryGetProperty("from", out var f) && f.ValueKind == JsonValueKind.String) return $" [from {f.GetString()}]";
            }
            catch (JsonException) { }
            return "";
        }
        var input = c.Input;
        return input.Length is > 2 and <= 300 ? " " + OneLine(input, 300) : "";
    }

    private static List<string> Kept(List<Call> calls)
    {
        var list = new List<string>();
        foreach (var c in calls)
        {
            try
            {
                using var doc = JsonDocument.Parse(c.Input.Length > 0 ? c.Input : "{}");
                var root = doc.RootElement;
                string? S(string k) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                if (c.Tool == "worked_code" && S("id") is { Length: > 0 } id) list.Add($"- kept code {id} (worked_code get id={id}; or run it with from=\"{id}\")");
                else if (c.Tool is "run_revit_code" or "run_revit_query_code" && S("from") is { Length: > 0 } from) list.Add($"- kept code {from}, run with from=\"{from}\"");
                else if (c.Tool == "save_as_tool" && S("name") is { Length: > 0 } saved) list.Add($"- ready-made tool {saved} (you saved it)");
                else if (c.Tool == "run_learned_tool" && S("name") is { Length: > 0 } learned) list.Add($"- ready-made tool {learned}");
            }
            catch (JsonException) { }
        }
        return list.Distinct(StringComparer.Ordinal).ToList();
    }

    private static readonly System.Text.RegularExpressions.Regex StillRunning = new(
        @"still running as job (\d+)|""status""\s*:\s*""still running in Revit""\s*,\s*""job""\s*:\s*(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly System.Text.RegularExpressions.Regex Finished = new(@"Job (\d+) \([^)]*\) (finished|failed|was)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// Keeps <paramref name="open"/>, the Revit jobs (their numbers) a job's calls left running, up to date with one
    /// call's answer: "still running" adds one, its "Job N (…) finished" takes it off. Used to hand over only when none is.
    /// </summary>
    public static void Track(ISet<string> open, string tool, string result)
    {
        foreach (System.Text.RegularExpressions.Match m in StillRunning.Matches(result))
            open.Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        foreach (System.Text.RegularExpressions.Match m in Finished.Matches(result)) open.Remove(m.Groups[1].Value);
        if (tool == "wait_for_job" && result.IndexOf("nothing of yours is running", StringComparison.OrdinalIgnoreCase) >= 0) open.Clear();
    }

    private static List<string> Running(IEnumerable<Call> ran)
    {
        var open = new HashSet<string>(StringComparer.Ordinal);
        var what = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in ran)
        {
            var before = open.ToList();
            Track(open, c.Tool, c.Result);
            foreach (var id in open.Except(before)) what[id] = $"- job {id}: {c.Tool}{(c.What.Length > 0 ? " (" + OneLine(c.What, 120) + ")" : "")}";
        }
        return open.Select(id => what.TryGetValue(id, out var w) ? w : "- job " + id).ToList();
    }

    private static string Plan(List<Call> calls)
    {
        // TodoWrite carries the whole list; TaskCreate/TaskUpdate one item at a time.
        var todo = calls.LastOrDefault(c => c.Tool == "TodoWrite");
        var items = new List<(string Id, string Text, string State)>();
        if (todo is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(todo.Input);
                if (doc.RootElement.TryGetProperty("todos", out var todos) && todos.ValueKind == JsonValueKind.Array)
                    foreach (var t in todos.EnumerateArray())
                        items.Add(("", t.TryGetProperty("content", out var ct) ? ct.GetString() ?? "" : "", t.TryGetProperty("status", out var st) ? st.GetString() ?? "" : ""));
            }
            catch (JsonException) { }
        }
        var tasks = new List<(string Id, string Text, string State)>();
        foreach (var c in calls.Where(c => c.Tool is "TaskCreate" or "TaskUpdate"))
        {
            try
            {
                using var doc = JsonDocument.Parse(c.Input);
                var root = doc.RootElement;
                string S(string k) => root.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                if (c.Tool == "TaskCreate")
                {
                    var id = System.Text.RegularExpressions.Regex.Match(c.Result, @"#?(\d+)").Groups[1].Value;
                    tasks.Add((id.Length > 0 ? id : (tasks.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), S("subject") is { Length: > 0 } s ? s : S("description"), "pending"));
                }
                else
                {
                    var id = S("taskId");
                    var at = tasks.FindIndex(t => t.Id == id);
                    if (at >= 0 && S("status") is { Length: > 0 } state) tasks[at] = (tasks[at].Id, tasks[at].Text, state);
                }
            }
            catch (JsonException) { }
        }
        var all = (tasks.Count > 0 ? tasks : items).Where(t => t.State != "deleted").GroupBy(t => t.Text).Select(g => g.FirstOrDefault(t => t.State != "pending") is { Text.Length: > 0 } moved ? moved : g.Last()).ToList();
        return string.Join("\n", all.Where(t => t.Text.Length > 0).Select(t => $"- [{(t.State is "completed" ? "done" : t.State is "in_progress" ? "doing" : "to do")}] {OneLine(t.Text, 200)}"));
    }

    private static bool Said(string? text) => text is { Length: > 0 } t && t.Trim().Length > 0
        && !t.TrimStart().StartsWith("<system-reminder>", StringComparison.Ordinal) && !t.TrimStart().StartsWith("<command-", StringComparison.Ordinal)
        && !t.TrimStart().StartsWith("<local-command", StringComparison.Ordinal);

    private const string AsideMark = "[A message sent to you while you worked";

    /// <summary>The user's or a teammate's messages that came with a step's answer (JobBoard.AsideBlock), whole.</summary>
    internal static string Aside(string result)
    {
        var at = result.IndexOf(AsideMark, StringComparison.Ordinal);
        if (at < 0) return "";
        try
        {
            using var doc = JsonDocument.Parse(result);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("message_from_user", out var note) && note.ValueKind == JsonValueKind.String)
                return note.GetString() ?? "";
        }
        catch (JsonException) { }
        return result.Substring(at);
    }

    private static string ResultText(JsonElement part)
    {
        if (!part.TryGetProperty("content", out var c)) return "";
        if (c.ValueKind == JsonValueKind.String) return c.GetString() ?? "";
        if (c.ValueKind != JsonValueKind.Array) return "";
        var sb = new StringBuilder();
        foreach (var x in c.EnumerateArray())
        {
            if (x.TryGetProperty("type", out var t) && t.GetString() == "image") { sb.Append("[a picture]"); continue; }
            if (x.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String) sb.Append(tx.GetString());
        }
        return sb.ToString();
    }

    private static bool LooksFailed(string text) =>
        text.StartsWith("Not run yet", StringComparison.Ordinal) || text.StartsWith("The code did not compile", StringComparison.Ordinal)
        || text.StartsWith("The code failed", StringComparison.Ordinal) || text.StartsWith("Revit refused", StringComparison.Ordinal)
        || text.StartsWith("Error", StringComparison.OrdinalIgnoreCase);

    private static string OneLine(string s, int max)
    {
        var t = System.Text.RegularExpressions.Regex.Replace(s ?? "", @"\s+", " ").Trim();
        return t.Length <= max ? t : t.Substring(0, max) + "…";
    }
}
