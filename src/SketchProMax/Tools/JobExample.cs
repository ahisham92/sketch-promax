using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SketchProMax.Tools;

/// <summary>
/// Every new job starts from the closest finished example, and Sketch ProMax holds it to that (bug 207, 31 Dec 2026). The
/// owner: "fix its code not for just the berth things but any new job to follow to make it easier and do it instead of
/// taking so so long". Overnight on 30-31 Dec, 1,018 job code calls (1.16 million characters of code) went on two
/// port models: 398 of them read a finished berth's sheet to redo one thing of it on another berth, and 190 were code
/// 70% or more the same as code that had already worked. Jobs were told of the finished examples in their task and
/// ignored it (a kept-code id was used 0 times in 1,162 calls). So the example is now the job's first step: before it,
/// the job's code and changes are refused with the ready call; a job that finds the example doesn't fit says why in
/// one argument, which is kept and shown to its check. A check job's first step is the same call with check_only, so
/// it checks against the example once, with one list. No Revit here (the tests compile it).
/// </summary>
internal static class JobExample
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

    public const string FromBerth = "copy_sheet_from_berth", Like = "copy_sheet_like";

    /// <summary>The argument with which a job says the example doesn't fit this call (kept, shown to its check).</summary>
    public const string NotLike = "not_like_example";

    /// <summary>At least this long, so it says why.</summary>
    public const int ReasonLength = 15;

    private static readonly Regex SheetWords = new(@"\b(sheets?|drawings?|views?|plans?|elevations?|sections?|tags?|tagging|dimensions?|dims?|annotat\w*|titles?|layouts?|legends?|details?|spots?|grid heads?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LikeBerth = new(@"\b(?:like|as (?:on |in |for )?|same as|match(?:es|ing)?|from|copy(?:ing)? of|based on|against|vs\.?|versus|compared (?:with|to))\s+(?:the\s+)?(?:finished\s+|done\s+)?(?:B|Berth\s*)0?(\d{1,2})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BerthSheet = new(@"\b(\d{2})-([A-Z]{2})-(\d{3})\b", RegexOptions.CultureInvariant);
    private static readonly Regex SheetNumber = new(@"(?<![A-Za-z0-9-])[A-Z0-9]{1,8}(?:[-_.][A-Z0-9]{1,8}){1,4}(?![A-Za-z0-9-])", RegexOptions.CultureInvariant);
    private static readonly Regex LikeWord = new(@"\b(?:like|as (?:on |in |for )?|same as|match(?:es|ing)?|copy(?:ing)? of|based on|against|vs\.?|versus|compared (?:with|to))\s+(?:the\s+)?(?:finished\s+|done\s+)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Part = new(@"\b(ZONE|LEVEL|BLOCK|BUILDING|PHASE|AREA|PART|WING|TOWER|FLOOR|SECTOR|PLOT|UNIT|STAGE)\s+([A-Z0-9]{1,4})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The first step of a job titled <paramref name="title"/> with <paramref name="task"/>, or null when nothing
    /// finished is close: sheet work like a finished berth (copy_sheet_from_berth), like a finished sheet or zone,
    /// level, building (copy_sheet_like), then a saved tool that does this kind of work, then an earlier job's steps.
    /// <paramref name="check"/>: for a check job, only the copy (with check_only) counts as its one check.
    /// </summary>
    public static FirstStep? For(string title, string task, IEnumerable<WorkedCode.ReadyTool>? tools, (JobRecipes.Recipe Recipe, JobRecipes.Step Step)? done, bool check = false)
    {
        var text = (title ?? "") + "\n" + (task ?? "");
        if (Copy(title ?? "", text, check) is { } copy) return copy;
        if (check) return null;
        var about = (title ?? "") + " " + FirstSentence(task ?? "");
        if (tools is not null && WorkedCode.RankTools(tools, about).FirstOrDefault(f => f.Shared >= 3 && f.InName >= 2) is { Tool: not null } t)
            return new FirstStep(t.Tool.Name, "{" + string.Join(", ", (t.Tool.Inputs ?? "").Split(',').Select(i => i.Trim()).Where(i => i.Length > 0).Select(i => $"\"{i.Split(' ')[0]}\": …")) + "}",
                $"the saved tool {t.Tool.Name} does this kind of work ({OneLine(t.Tool.Summary, 140)}, used {t.Tool.Uses}x)", [t.Tool.Name, "run_learned_tool:" + t.Tool.Name]);
        if (done is { } d)
        {
            var id = $"{d.Recipe.Key}#1";
            var isCode = d.Step.Tool is "run_revit_code" or "run_revit_query_code";
            return new FirstStep(d.Step.Tool, isCode ? JsonSerializer.Serialize(new { from = id }) : d.Step.Input,
                $"the job \"{OneLine(d.Recipe.Title, 90)}\" ({d.Recipe.Ended:yyyy-MM-dd}) did this; its first step again (then its next steps by id {d.Recipe.Key}#2 and on)",
                isCode ? ["from:" + d.Recipe.Key + "#"] : [d.Step.Tool, "from:" + d.Recipe.Key + "#"]);
        }
        return null;
    }

    private static readonly Regex SourceAfter = new(@"\b(?:(?:B|Berth\s*)0?(\d{1,2})|(\d{2})-[A-Z]{2}-\d{3})\b[^.\n]{0,50}?\b(?:are|is|as)\s+(?:the\s+)?(?:read-only\s+)?(?:source|reference|example|template)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SourceBefore = new(@"\b(?:source|reference)(?:\s+berth)?\s*(?:=|:|is)\s*(?:the\s+)?(?:B|Berth\s*)0?(\d{1,2})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TheWay = new(@"\b(?:the way|as)\s+(?:B|Berth\s*)0?(\d{1,2})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SheetEnd = new(@"\b([A-Z]{2})-(\d{3})(?:\s*(?:\.\.|to|–)\s*(?:[A-Z]{2}-)?(\d{3}))?\b", RegexOptions.CultureInvariant);

    /// <summary>
    /// Sheet work named after a finished one in the job's words, as the copy call to start from. Only when its title (or
    /// its task's first sentence) is about drawings: a model comparison that mentions views is not sheet work. Of the ways
    /// the finished one is named ("like B7", "the way Berth 3 shows", "07-SC-101 to 103 as the source", "like 00-SC-201",
    /// "like Zone A"), the first in the job's words counts.
    /// </summary>
    private static FirstStep? Copy(string title, string text, bool check)
    {
        var task = text.Length > title.Length ? text.Substring(title.Length) : "";
        // Only the ask itself: what a task says after it (how it is checked, facts, notes) names finished things in passing.
        var end = Regex.Match(task, @"\n\s*(Done when|Facts|Notes?|Rules?|Context)\b", RegexOptions.IgnoreCase);
        task = end.Success ? task.Substring(0, end.Index) : task;
        if (task.Length > 1200) task = task.Substring(0, 1200);
        text = title + "\n" + task;
        if (!SheetWords.IsMatch(title) && !SheetEnd.IsMatch(title) && !SheetWords.IsMatch(FirstSentence(task.Trim()))) return null;
        const string only = ", \"check_only\": true"; // a list of what differs first, for a job and for its check
        var then = check ? " (your one check)" : "; then run it without check_only to make them alike in one go";
        var anchors = new List<(int At, string Kind, Match M)>();
        void Add(Regex r, string kind) { foreach (Match m in r.Matches(text)) anchors.Add((m.Index, kind, m)); }
        Add(LikeBerth, "berth"); Add(TheWay, "berth"); Add(SourceAfter, "source"); Add(SourceBefore, "berth");
        foreach (Match m in LikeWord.Matches(text))
        {
            var at = m.Index + m.Length;
            if (BerthSheet.Match(text, at) is { Success: true } bs && bs.Index == at) anchors.Add((m.Index, bs.Groups[1].Value == "00" ? "sheet" : "berthsheet", bs));
            else if (SheetNumber.Match(text, at) is { Success: true } sn && sn.Index == at && sn.Value.Any(char.IsDigit)) anchors.Add((m.Index, "sheet", sn));
            else if (Part.Match(text, at) is { Success: true } pm && pm.Index == at) anchors.Add((m.Index, "part", pm));
        }
        foreach (var (_, kind, m) in anchors.OrderBy(x => x.At))
        {
            switch (kind)
            {
                case "berth" or "berthsheet" or "source":
                {
                    var from = kind == "berth" ? Num(m.Groups[1].Value) : kind == "berthsheet" ? Num(m.Groups[1].Value) : Num(m.Groups[1].Value.Length > 0 ? m.Groups[1].Value : m.Groups[2].Value);
                    if (from <= 0) continue;
                    var named = JobRecipes.BerthsOf(title)?.Where(b => b != from).ToList();
                    var targets = named is { Count: > 0 } ? named
                        : (JobRecipes.BerthsOf(text.Replace(m.Value, " ")) ?? []).Where(b => b != from)
                            .Concat(BerthSheet.Matches(text).Cast<Match>().Select(x => Num(x.Groups[1].Value)).Where(b => b > 0 && b != from)).Distinct().OrderBy(b => b).ToList();
                    if (targets.Count == 0) continue;
                    var sheets = Ends(title);
                    if (sheets.Count == 0)
                        sheets = BerthSheet.Matches(text).Cast<Match>().Where(x => Num(x.Groups[1].Value) is var b && (b == from || targets.Contains(b)) && !Excepted(text, x.Index))
                            .Select(x => $"{x.Groups[2].Value}-{x.Groups[3].Value}").Distinct().ToList();
                    var args = $"{{\"source_berth\": {from}, \"source_sheets\": {JsonSerializer.Serialize(sheets.Count > 0 ? sheets : ["all"])}, \"target_berths\": {JsonSerializer.Serialize(targets)}{only}}}";
                    return new FirstStep(FromBerth, args,
                        $"the work is berth {string.Join(",", targets)}'s sheets like finished berth {from}: this lists every difference at once{then}", [FromBerth, Like]);
                }
                case "sheet":
                {
                    var src = m.Value;
                    var shape = Shape(src);
                    var inTitle = SheetNumber.Matches(title).Cast<Match>().Select(x => x.Value).Where(v => v != src && Shape(v) == shape).Distinct().ToList();
                    var targets = inTitle.Count > 0 ? inTitle
                        : SheetNumber.Matches(text).Cast<Match>().Where(x => !Excepted(text, x.Index)).Select(x => x.Value).Where(v => v != src && Shape(v) == shape).Distinct().ToList();
                    if (targets.Count == 0) continue;
                    return new FirstStep(Like,
                        $"{{\"source_sheets\": {JsonSerializer.Serialize(targets.Select(_ => src))}, \"target_sheets\": {JsonSerializer.Serialize(targets)}{only}}}",
                        $"the work is sheet{(targets.Count > 1 ? "s" : "")} {string.Join(", ", targets)} like finished sheet {src}: this lists every difference at once{then}", [Like, FromBerth]);
                }
                case "part":
                {
                    var word = m.Groups[1].Value.ToUpperInvariant();
                    var fromName = $"{word} {m.Groups[2].Value.ToUpperInvariant()}";
                    var others = Part.Matches(text).Cast<Match>().Where(x => x.Groups[1].Value.Equals(word, StringComparison.OrdinalIgnoreCase) && !x.Groups[2].Value.Equals(m.Groups[2].Value, StringComparison.OrdinalIgnoreCase))
                        .Select(x => $"{word} {x.Groups[2].Value.ToUpperInvariant()}").Distinct().ToList();
                    if (others.Count != 1) continue;
                    return new FirstStep(Like,
                        $"{{\"swap\": [{{\"from\": {JsonSerializer.Serialize(fromName)}, \"to\": {JsonSerializer.Serialize(others[0])}}}]{only}}}",
                        $"the work is {others[0]}'s sheets like finished {fromName}: this lists every difference at once{then}", [Like, FromBerth]);
                }
            }
        }
        return null;
    }

    /// <summary>A sheet named only to be left out ("except 01-SC-112", "not 02-SC-113", "leave … untouched").</summary>
    private static bool Excepted(string text, int at)
    {
        var before = text.Substring(Math.Max(0, at - 40), Math.Min(40, at));
        return Regex.IsMatch(before, @"\b(except|not|NOT|leave|other than|without|apart from|but)\b[^.;\n]*$", RegexOptions.IgnoreCase);
    }

    private static int Num(string s) => int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;

    /// <summary>The sheet number ends a title names: "SC-101..103" is SC-101, SC-102 and SC-103.</summary>
    private static List<string> Ends(string title)
    {
        var list = new List<string>();
        foreach (Match m in SheetEnd.Matches(title ?? ""))
        {
            var a = Num(m.Groups[2].Value);
            var b = m.Groups[3].Success ? Num(m.Groups[3].Value) : a;
            for (var n = a; n <= b && n - a < 20; n++) list.Add($"{m.Groups[1].Value}-{n:000}");
        }
        // "SC-100, 301, 401": the bare numbers after one with letters.
        foreach (Match m in Regex.Matches(title ?? "", @"\b([A-Z]{2})-\d{3}((?:\s*,\s*\d{3})+)"))
            foreach (Match n in Regex.Matches(m.Groups[2].Value, @"\d{3}")) list.Add($"{m.Groups[1].Value}-{n.Value}");
        return list.Distinct().ToList();
    }

    /// <summary>A sheet number's shape: letters as A, digits as 9 ("00-SC-201": "99-AA-999"), so only alike numbers pair.</summary>
    private static string Shape(string number) => new((number ?? "").Select(c => char.IsDigit(c) ? '9' : char.IsLetter(c) ? 'A' : c).ToArray());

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
            if ((code ?? "").Trim().Length < KeptRun.Ran.MinCode) return null; // a few lines: quicker typed again (and not kept by id)
            var s = Shingles(code!);
            lock (_steps)
                foreach (var st in _steps)
                    if (Alike(s, st.Shingles) >= SameStep) return (st.FirstCode, st.Runs);
            return null;
        }

        /// <summary>Code that worked: counted to its step, or a new step.</summary>
        public void Worked(string code)
        {
            if ((code ?? "").Trim().Length < KeptRun.Ran.MinCode) return;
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

    private static string FirstSentence(string text)
    {
        var t = (text ?? "").Trim();
        var i = t.IndexOfAny(['.', '\n']);
        return i > 0 ? t.Substring(0, i) : t;
    }

    private static string OneLine(string s, int max)
    {
        var t = Regex.Replace(s ?? "", @"\s+", " ").Trim();
        return t.Length <= max ? t : t.Substring(0, max - 1) + "…";
    }
}
