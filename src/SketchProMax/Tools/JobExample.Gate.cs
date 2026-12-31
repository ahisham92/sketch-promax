using System.Text.Json;
using System.Text.RegularExpressions;

namespace SketchProMax.Tools;

/// <summary>
/// The part of JobExample (bug 207) the bridge needs: a job's first step, the gate that holds its calls to it, and the
/// same step for many items. Nothing else of Sketch ProMax here, so the connector builds it too.
/// </summary>
internal static partial class JobExample
{
    /// <summary>What a job does first: the call, why, and which calls count as having done it.</summary>
    public sealed record FirstStep(string Tool, string Arguments, string Why, IReadOnlyList<string> Counts)
    {
        public string Call => $"{Tool} {Arguments}";
        public string ToJson() => JsonSerializer.Serialize(new { tool = Tool, arguments = Arguments, why = Why, counts = Counts });
        public static FirstStep? FromJson(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using var d = JsonDocument.Parse(json!);
                var r = d.RootElement;
                return new FirstStep(r.GetProperty("tool").GetString() ?? "", r.GetProperty("arguments").GetString() ?? "{}", r.GetProperty("why").GetString() ?? "",
                    r.TryGetProperty("counts", out var c) && c.ValueKind == JsonValueKind.Array ? c.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList() : []);
            }
            catch (JsonException) { return null; }
        }
    }

    /// <summary>The argument with which a job says the example doesn't fit this call (kept, shown to its check).</summary>
    public const string NotLike = "not_like_example";

    /// <summary>At least this long, so it says why.</summary>
    public const int ReasonLength = 15;

    /// <summary>What the gate says about one of a job's calls before its first step is done.</summary>
    public enum Verdict { Run, RunAndDone, Refuse, RunSkipped }

    /// <summary>Calls that only look (or are about the job itself), never held.</summary>
    private static readonly HashSet<string> Free = new(StringComparer.Ordinal)
    {
        "list_learned_tools", "worked_code", "chat_jobs", "wait_for_job", "cancel_job", "memory_note", "chat_questions", "ask_user", "recall_chats",
        "get_activity_log", "list_revit_models", "use_revit_model", "auto_sync", "self_test_status", "report_bug", "get_model_context",
        "list_views_and_sheets", "sheet_readback", "element_readback", "views_showing", "find_in_views", "capture_view_image", "save_model",
    };

    /// <summary>
    /// A call of a job whose first step is <paramref name="step"/> and not done yet: run it (a look, or a change tool the
    /// step doesn't concern), run it and count the step as done (the step's own call), run it because the job said why
    /// the example doesn't fit (<see cref="NotLike"/>), or refuse it with the step to take.
    /// </summary>
    public static Verdict Gate(FirstStep step, string tool, IDictionary<string, JsonElement>? arguments, bool changes, out string? reason)
    {
        reason = null;
        if (Counts(step, tool, arguments)) return Verdict.RunAndDone;
        if (arguments is not null && arguments.TryGetValue(NotLike, out var why) && why.ValueKind == JsonValueKind.String && (why.GetString() ?? "").Trim().Length >= ReasonLength)
        {
            reason = why.GetString()!.Trim();
            return Verdict.RunSkipped;
        }
        if (Free.Contains(tool)) return Verdict.Run;
        var code = tool is "run_revit_code" or "run_revit_query_code" or "run_learned_tool";
        if (!code && !changes) return Verdict.Run;
        return Verdict.Refuse;
    }

    public static bool Counts(FirstStep step, string tool, IDictionary<string, JsonElement>? arguments)
    {
        foreach (var c in step.Counts)
        {
            if (c == tool) return true;
            if (c.StartsWith("run_learned_tool:", StringComparison.Ordinal) && tool == "run_learned_tool" && arguments is not null
                && arguments.TryGetValue("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString() == c.Substring("run_learned_tool:".Length)) return true;
            if (c.StartsWith("from:", StringComparison.Ordinal) && arguments is not null && arguments.TryGetValue("from", out var f) && f.ValueKind == JsonValueKind.String
                && (f.GetString() ?? "").StartsWith(c.Substring(5), StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>The refusal: not run, the step to take, and how to say it doesn't fit.</summary>
    public static string Refusal(FirstStep step, string tool) =>
        $"Not run: this job's first step is the finished example ({step.Why}). Call:\n{step.Call}\n" +
        "It does in one call what would otherwise take many. When its answer leaves something, fix only that." +
        $"\nIf the example really doesn't fit, send this {tool} call again with \"{NotLike}\": \"<why it doesn't fit>\" " +
        "(at least a sentence; it is kept and shown to this job's check).";

    /// <summary>The first-step line a new job's task starts with.</summary>
    public static string TaskLine(FirstStep step) =>
        $"\n\nFIRST STEP (Sketch ProMax holds code and changes until it is done): {step.Why}.\n{step.Call}\n";

    /// <summary>The arguments without <see cref="NotLike"/>, as the tool expects them.</summary>
    public static IDictionary<string, JsonElement>? Without(IDictionary<string, JsonElement>? arguments) =>
        arguments is null || !arguments.ContainsKey(NotLike) ? arguments : arguments.Where(kv => kv.Key != NotLike).ToDictionary(kv => kv.Key, kv => kv.Value);

    // ---- The same step on many items: one trial, then all of them in one call -------------------------------------------

    /// <summary>How alike (5-token shingles, numbers and texts left out) two pieces of code must be to be the same step.</summary>
    public const double SameStep = 0.7;

    /// <summary>The same code run this often by a job is enough: the next one is refused with the call for all the rest.</summary>
    public const int Trials = 2;

    /// <summary>The token shingles of a piece of code, numbers and quoted texts left out (they are what differs per item).</summary>
    public static HashSet<string> Shingles(string code)
    {
        var c = Regex.Replace(code ?? "", "\"[^\"\n]*\"", "S");
        c = Regex.Replace(c, @"\b\d+(\.\d+)?\b", "N");
        var t = Regex.Matches(c, @"[A-Za-z_]+|[^\sA-Za-z_]").Cast<Match>().Select(m => m.Value).ToList();
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i + 5 <= t.Count; i++) set.Add(string.Join(" ", t.GetRange(i, 5)));
        return set;
    }

    public static double Alike(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        var inter = a.Count(b.Contains);
        return (double)inter / (a.Count + b.Count - inter);
    }

    /// <summary>
    /// One job's working code, step by step (bug 207): each step is the first code that worked and how often code 70% or
    /// more like it worked since. Kept by job key, so a handover keeps it.
    /// </summary>
    public sealed class Steps
    {
        private readonly List<(HashSet<string> Shingles, string FirstCode, int Runs)> _steps = [];

        /// <summary>The step a new piece of code repeats, with its first code and runs, or null.</summary>
        public (string FirstCode, int Runs)? Repeats(string code)
        {
            if ((code ?? "").Trim().Length < MinCode) return null; // a few lines: quicker typed again (and not kept by id)
            var s = Shingles(code!);
            lock (_steps)
                foreach (var st in _steps)
                    if (Alike(s, st.Shingles) >= SameStep) return (st.FirstCode, st.Runs);
            return null;
        }

        /// <summary>Code that worked: counted to its step, or a new step.</summary>
        public void Worked(string code)
        {
            if ((code ?? "").Trim().Length < MinCode) return;
            var s = Shingles(code!);
            lock (_steps)
            {
                for (var i = 0; i < _steps.Count; i++)
                    if (Alike(s, _steps[i].Shingles) >= SameStep) { _steps[i] = (_steps[i].Shingles, _steps[i].FirstCode, _steps[i].Runs + 1); return; }
                _steps.Add((s, code!, 1));
            }
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Steps> ByJob = new(StringComparer.Ordinal);

    public static Steps StepsOf(string job) => ByJob.GetOrAdd(job, _ => new Steps());

    /// <summary>The refusal of a third retype: the same step, run once per item, now for all the rest in one call.</summary>
    public static string SameStepRefusal(string tool, string firstId, int runs) =>
        $"Not run: this is the same code this job already ran {runs} times with only numbers, ids or names changed (first as {firstId}). " +
        $"Don't type it again: send all the remaining items in ONE {tool} call: from=\"{firstId}\" and each=[[{{\"old\": …, \"new\": …}}, …], [ … ], …] " +
        "(one list of replacements per item; it runs them one after another and stops at the first that fails, answering what each did). " +
        $"If this code really is a different step, send it again with \"{NotLike}\": \"<what is different>\".";

    /// <summary>The id KeptRun gives exactly this code ("r" and seven hex digits), worked out the same way.</summary>
    public static string IdOf(string code)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(code ?? ""));
        return "r" + string.Concat(hash.Take(4).Select(b => b.ToString("x2"))).Substring(0, 7);
    }

    /// <summary>Code shorter than this is quicker to type again (and KeptRun doesn't keep it).</summary>
    public const int MinCode = 300;
}
