using System.IO;
using System.Text;
using System.Text.Json;

namespace SketchProMax.Tools;

/// <summary>
/// A job done before is replayed, not worked out again (bug 135). The owner, 22 Nov 2026: "if I gave the same tasks of today
/// tomorrow then we can get 100%", from all the history. Every job that ended done, in every chat on this PC, is remembered
/// with its title and task; its steps (the Revit tool and code calls that worked, in order) come from Claude Code's own
/// transcript of the job's session, read once and kept. A new job (or check) whose title and task read like one of them
/// starts with that job's steps: the code of each is one worked_code get away (id "recipe-key#N"), to run again with only
/// ids, levels and names changed. In %APPDATA%\SketchProMax\job-recipes; no Revit here (the tests compile it).
/// </summary>
internal static class JobRecipes
{
    public sealed class Recipe
    {
        public string Key { get; set; } = "";
        public string Title { get; set; } = "";
        public string Task { get; set; } = "";
        /// <summary>The job's Claude Code session, whose transcript holds its steps.</summary>
        public string Session { get; set; } = "";
        /// <summary>A teammate's check passed it (checks themselves and unchecked jobs: false).</summary>
        public bool Passed { get; set; }
        public DateTime Ended { get; set; }
        /// <summary>The model the job worked on (its chat's model key, a path), "" when not known (bug 155).</summary>
        public string Model { get; set; } = "";
        /// <summary>How many steps it has, once read (-1: not read yet).</summary>
        public int Steps { get; set; } = -1;
        /// <summary>From the owner's shared library (Sharing/Library): its steps are read from there.</summary>
        [System.Text.Json.Serialization.JsonIgnore] public bool Shared { get; set; }
    }

    /// <summary>One call of the job's that worked: the tool (bare name), what it said it did, and its whole input (JSON).</summary>
    public sealed record Step(string Tool, string What, string Input);

    /// <summary>
    /// How alike a new job must be to a done one (bug 155): the cosine of their words, each weighed by how rare it is among
    /// the done jobs (IDF), the title's words twice and the task's first sentence's half, plus <see cref="SameModel"/> or
    /// <see cref="SameProject"/>. From <see cref="Alike"/> the earlier job's steps are shown; from <see cref="Listed"/> it is
    /// named among the earlier jobs like this one. Before, the words of the whole task were counted alike (Dice), so jobs of
    /// another model with the same everyday words (berth, slab, level, view) won over the same model's job done in October.
    /// </summary>
    public const double Alike = 0.4;
    public const double Listed = 0.25;
    public const double SameModel = 0.1;
    public const double SameProject = 0.05;
    /// <summary>At least how many words a match shares with the new job.</summary>
    public const int MinShared = 2;
    /// <summary>Earlier jobs named in a hint.</summary>
    public const int ListedJobs = 3;

    /// <summary>Steps shown in a hint; the rest are fetched by id like the others.</summary>
    public const int ShownSteps = 40;

    /// <summary>Calls that are about the job, not the model: not steps.</summary>
    private static readonly HashSet<string> NotSteps = new(StringComparer.Ordinal)
    {
        "chat_jobs", "wait_for_job", "cancel_job", "memory_note", "update_progress_checklist", "chat_questions", "ask_user", "recall_chats",
        "worked_code", "list_learned_tools", "save_as_tool", "get_activity_log", "list_revit_models", "use_revit_model", "auto_sync",
        "self_test_status", "report_bug",
    };

    private static readonly object Gate = new();

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SketchProMax", "job-recipes");
    private static string IndexFile => Path.Combine(Folder, "index.json");
    private static string StepsFile(string key) => StepsFile(Folder, key);
    private static string StepsFile(string folder, string key) => Path.Combine(folder, "steps", Safe(key) + ".json");

    /// <summary>The owner's done jobs a licensed PC got with the shared library (Sharing/Library).</summary>
    public static string SharedFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SketchProMax", "library", "job-recipes");
    private static string Safe(string key) => new((key ?? "").Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());

    /// <summary>
    /// The calls that worked in one session's transcript, in order: Sketch ProMax tools only (any name ending in the bare
    /// tool name after "__"), none of <see cref="NotSteps"/>, none that came back as an error.
    /// </summary>
    public static List<Step> FromTranscript(IEnumerable<string> lines)
    {
        var open = new Dictionary<string, (string Tool, string What, string Input)>(StringComparer.Ordinal);
        var steps = new List<Step>();
        foreach (var raw in lines)
        {
            if (raw.IndexOf("tool_", StringComparison.Ordinal) < 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (!doc.RootElement.TryGetProperty("message", out var message) || !message.TryGetProperty("content", out var content) ||
                    content.ValueKind != JsonValueKind.Array) continue;
                foreach (var part in content.EnumerateArray())
                {
                    var type = part.TryGetProperty("type", out var ty) ? ty.GetString() : null;
                    if (type == "tool_use" && part.TryGetProperty("name", out var n) && part.TryGetProperty("id", out var id) && part.TryGetProperty("input", out var input))
                    {
                        var name = n.GetString() ?? "";
                        if (!name.Contains("sketch-promax", StringComparison.OrdinalIgnoreCase)) continue;
                        var bare = name.Substring(name.LastIndexOf("__", StringComparison.Ordinal) is var at and >= 0 ? at + 2 : 0);
                        if (NotSteps.Contains(bare) || id.GetString() is not { Length: > 0 } key) continue;
                        var what = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String
                            ? d.GetString() ?? "" : "";
                        open[key] = (bare, what, input.GetRawText());
                    }
                    else if (type == "tool_result" && part.TryGetProperty("tool_use_id", out var use) && use.GetString() is { } key && open.TryGetValue(key, out var call))
                    {
                        open.Remove(key);
                        if (part.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True) continue;
                        if (ResultSaysError(part)) continue;
                        steps.Add(new Step(call.Tool, call.What, call.Input.Length > WorkedCode.MaxCode ? call.Input.Substring(0, WorkedCode.MaxCode) : call.Input));
                    }
                }
            }
            catch (JsonException) { /* a line that isn't one message */ }
        }
        return steps;
    }

    // A tool's answer that is an error in its text (some connectors don't set is_error).
    private static bool ResultSaysError(JsonElement part)
    {
        if (!part.TryGetProperty("content", out var c)) return false;
        var text = c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" :
            c.ValueKind == JsonValueKind.Array ? string.Concat(c.EnumerateArray().Select(x => x.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : "")) : "";
        return text.StartsWith("Not run yet", StringComparison.Ordinal) || text.StartsWith("The code did not compile", StringComparison.Ordinal);
    }

    /// <summary>A check of another job (its title starts "Check:"): not an earlier job to replay.</summary>
    internal static bool IsCheck(Recipe r) => r.Title.StartsWith("Check:", StringComparison.OrdinalIgnoreCase);

    /// <summary>A task's first sentence (what it is), without what follows (how, and the details).</summary>
    internal static string FirstSentence(string task)
    {
        var t = task ?? "";
        for (var i = 0; i < t.Length - 1; i++)
            if (t[i] is '.' or '!' or '?' or '\n' && char.IsWhiteSpace(t[i + 1]) && i > 10) return t.Substring(0, i);
        return t;
    }

    /// <summary>The words of a title and task, each weighed: title twice, the task's first sentence half, by <paramref name="idf"/>.</summary>
    internal static Dictionary<string, double> Weights(string title, string task, Func<string, double> idf)
    {
        var v = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var w in WorkedCode.Words(FirstSentence(task))) v[w] = 0.5 * idf(w);
        foreach (var w in WorkedCode.Words(title)) v[w] = (v.TryGetValue(w, out var had) ? had : 0) + 2 * idf(w);
        return v;
    }

    private static double Cosine(Dictionary<string, double> a, Dictionary<string, double> b, out int shared)
    {
        double dot = 0, na = 0, nb = 0;
        shared = 0;
        foreach (var pair in a)
        {
            na += pair.Value * pair.Value;
            if (b.TryGetValue(pair.Key, out var other)) { dot += pair.Value * other; shared++; }
        }
        foreach (var pair in b) nb += pair.Value * pair.Value;
        return dot <= 0 ? 0 : dot / Math.Sqrt(na * nb);
    }

    /// <summary>A model's project: its file name without the extension and the "_detached", "_user" or "-copy" part after it.</summary>
    internal static string Project(string model)
    {
        var name = Path.GetFileNameWithoutExtension((model ?? "").Replace('\\', '/').Split('/').LastOrDefault() ?? "").ToLowerInvariant();
        var cut = name.IndexOfAny(['_', ' ']);
        return cut > 0 ? name.Substring(0, cut) : name;
    }

    /// <summary>
    /// The done jobs that read like the new job's <paramref name="title"/> and <paramref name="task"/>, best first (a passed one
    /// before an unchecked one of equal likeness; one of the same model before one of another). Checks aren't candidates.
    /// </summary>
    public static List<(Recipe Recipe, double Score)> Best(IEnumerable<Recipe> recipes, string title, string task, string? exceptKey, int max = 2, string? model = null, double floor = Alike)
    {
        var pool = recipes.Where(r => r.Steps != 0 && !IsCheck(r) && !string.Equals(r.Key, exceptKey, StringComparison.Ordinal)).ToList();
        if (pool.Count == 0) return [];
        var docs = pool.Select(r => (r, Words: WorkedCode.Words(r.Title + " " + FirstSentence(r.Task)))).ToList();
        var df = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var d in docs) foreach (var w in d.Words) df[w] = (df.TryGetValue(w, out var n) ? n : 0) + 1;
        var count = docs.Count;
        double Idf(string w) => Math.Log((count + 1.0) / ((df.TryGetValue(w, out var n) ? n : 0) + 1.0)) + 0.1;
        var asked = Weights(title, task, Idf);
        if (asked.Count == 0) return [];
        var project = string.IsNullOrEmpty(model) ? "" : Project(model!);
        var found = new List<(Recipe, double)>();
        foreach (var (r, _) in docs)
        {
            var score = Cosine(asked, Weights(r.Title, r.Task, Idf), out var shared);
            if (shared < MinShared || score <= 0) continue;
            if (!string.IsNullOrEmpty(model) && r.Model.Length > 0)
                score += string.Equals(r.Model, model, StringComparison.OrdinalIgnoreCase) ? SameModel : project.Length > 0 && Project(r.Model) == project ? SameProject : 0;
            if (score < floor) continue;
            found.Add((r, score + (r.Passed ? 0.05 : 0)));
        }
        return found.OrderByDescending(f => f.Item2).ThenByDescending(f => f.Item1.Ended).Take(max).ToList();
    }

    /// <summary>The earlier jobs like this one, named (title, date, model) so the job reads what was decided there.</summary>
    public static string Earlier(IEnumerable<Recipe> alike, string? model)
    {
        var list = alike.ToList();
        if (list.Count == 0) return "";
        var sb = new StringBuilder("\n\nEarlier jobs like this one (build on them; recall_chats finds what was asked and decided there):\n");
        foreach (var r in list)
            sb.Append($"- \"{OneLine(r.Title, 120)}\" ({r.Ended:yyyy-MM-dd}{(r.Passed ? ", passed its check" : "")}" +
                      $"{(r.Model.Length == 0 ? "" : string.Equals(r.Model, model, StringComparison.OrdinalIgnoreCase) ? ", this model" : ", " + Path.GetFileNameWithoutExtension(r.Model))})\n");
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>What a new job's task ends with: the earlier job and its steps, each fetched by id.</summary>
    public static string Hint(Recipe r, List<Step> steps, string? title = null, string? task = null)
    {
        if (steps.Count == 0) return "";
        // Work done for other berths (bug 172): each code step is a ready call with the berths already swapped.
        var was = BerthsOf(r.Title) ?? BerthsOf(FirstSentence(r.Task));
        var now = title is null && task is null ? null : BerthsOf(title ?? "") ?? BerthsOf(FirstSentence(task ?? ""));
        var swap = was is not null && now is not null && !was.SetEquals(now);
        var ready = 0;
        var sb = new StringBuilder();
        sb.Append(r.Shared ? "\n\nThis kind of job was done before (the shared library)" : "\n\nThis kind of job was done before on this PC").Append(r.Passed ? " and passed its check" : "")
          .Append($": \"{OneLine(r.Title, 120)}\" ({r.Ended:yyyy-MM-dd}). Its calls that worked, in order:\n");
        for (var i = 0; i < steps.Count && i < ShownSteps; i++)
        {
            sb.Append($"{i + 1}. {steps[i].Tool}{(steps[i].What.Length > 0 ? ": " + OneLine(steps[i].What, 120) : "")} [id {r.Key}#{i + 1}]\n");
            if (swap && steps[i].Tool is ("run_revit_code" or "run_revit_query_code") && CodeOfInput(steps[i].Input) is { Length: > 0 } code
                && SwapBerths(code, was!, now!) is { Count: > 0 } pairs)
            {
                ready++;
                sb.Append($"   ready for berths {string.Join(",", now!)}: {steps[i].Tool} from=\"{r.Key}#{i + 1}\" replace=")
                  .Append(JsonSerializer.Serialize(pairs.Select(p => new { old = p.Old, @new = p.New }), PlainJson)).Append('\n');
            }
        }
        if (steps.Count > ShownSteps) sb.Append($"… and {steps.Count - ShownSteps} more (ids {r.Key}#{ShownSteps + 1} to #{steps.Count}).\n");
        if (ready > 0)
            sb.Append($"The {ready} \"ready\" line{(ready == 1 ? " is" : "s are")} the earlier berths' code with berths {string.Join(",", was!)} swapped for " +
                      $"{string.Join(",", now!)}: send it as it is (add a replace for anything else that differs, such as ids or levels).\n");
        sb.Append("Replay it rather than working it out again. A code step runs from its id without typing it again: run_revit_code (or " +
                  "run_revit_query_code) with from=\"" + r.Key + "#N\" and replace=[{\"old\":…,\"new\":…}] for only what differs (berth " +
                  "numbers, ids, levels, names, sizes); worked_code action=get with a step's id shows its exact input first when you need " +
                  "to see what to replace, and gives another tool's arguments. Read the model first where the earlier result may already " +
                  "be there, and skip steps that only looked around.");
        return sb.ToString();
    }

    // Quotes as \" (not \u0022), so a ready call reads as it is sent.
    private static readonly JsonSerializerOptions PlainJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly System.Text.RegularExpressions.Regex BerthText = new(
        @"\b(?:B|Berths?\s*)(\d{1,2})((?:\s*(?:-|\u2013|to|&|and|,|/)\s*B?\d{1,2})*)(?!\d)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex BerthSet = new(
        @"\{\s*""\d{1,2}""(?:\s*,\s*""\d{1,2}"")*\s*\}", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The berths a job's title names first ("B4-6", "Berths 7 to 11", "B9&amp;10", "Berth 2"), in order, or null.</summary>
    internal static SortedSet<int>? BerthsOf(string text)
    {
        var m = BerthText.Match(text ?? "");
        if (!m.Success) return null;
        var set = new SortedSet<int> { int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) };
        var last = set.Max;
        foreach (System.Text.RegularExpressions.Match part in System.Text.RegularExpressions.Regex.Matches(m.Groups[2].Value, @"(-|\u2013|to|&|and|,|/)\s*B?(\d{1,2})", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            var n = int.Parse(part.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (part.Groups[1].Value is "-" or "\u2013" || part.Groups[1].Value.Equals("to", StringComparison.OrdinalIgnoreCase))
            { if (n > last && n - last <= 20) for (var b = last + 1; b <= n; b++) set.Add(b); }
            else set.Add(n);
            last = n;
        }
        return set.Count is > 0 and <= 20 ? set : null;
    }

    /// <summary>
    /// The replacements that turn the code's sets of the earlier berths (a literal like {"7","8","9","10","11"}, as the
    /// code reads the Berth Number parameter) into the new ones: one pair per distinct literal, none when there is none.
    /// </summary>
    internal static List<(string Old, string New)> SwapBerths(string code, SortedSet<int> was, SortedSet<int> now)
    {
        var pairs = new List<(string, string)>();
        var fresh = "{" + string.Join(",", now.Select(n => "\"" + n.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\"")) + "}";
        foreach (System.Text.RegularExpressions.Match m in BerthSet.Matches(code ?? ""))
        {
            var nums = System.Text.RegularExpressions.Regex.Matches(m.Value, @"\d{1,2}").Cast<System.Text.RegularExpressions.Match>()
                .Select(x => int.Parse(x.Value, System.Globalization.CultureInfo.InvariantCulture)).ToList();
            if (!new SortedSet<int>(nums).SetEquals(was) || pairs.Any(p => p.Item1 == m.Value)) continue;
            pairs.Add((m.Value, fresh));
        }
        return pairs;
    }

    private static string CodeOfInput(string input)
    {
        try
        {
            using var doc = JsonDocument.Parse(input);
            return doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
        }
        catch (JsonException) { return ""; }
    }

    /// <summary>A step's whole input by its id ("key#N"), or null.</summary>
    public static Step? StepById(string id)
    {
        var hash = (id ?? "").LastIndexOf('#');
        if (hash <= 0 || !int.TryParse(id!.Substring(hash + 1), out var n) || n < 1) return null;
        var key = id.Substring(0, hash);
        var steps = ReadSteps(key) ?? ReadSteps(SharedFolder, key);
        return steps is not null && n <= steps.Count ? steps[n - 1] : null;
    }

    // ---- On this PC ------------------------------------------------------------------------------------------------

    /// <summary>Remembers a job that ended done (or its check's verdict). Never throws.</summary>
    public static void Remember(string key, string title, string task, string? session, bool passed, DateTime ended, string? model = null)
    {
        if (key.Length == 0 || string.IsNullOrEmpty(session)) return;
        try
        {
            lock (Gate)
            {
                // An index that can't be read now (another Revit writing it) is never written over with a short list.
                if (TryReadIndex(Folder) is not { } index) return;
                var r = index.FirstOrDefault(x => x.Key == key);
                if (r is null)
                {
                    index.Add(r = new Recipe { Key = key });
                    // Its steps may still be kept from before (a rebuilt index): used as they are, not read again.
                    if (ReadSteps(key) is { } kept) (r.Session, r.Steps) = (session!, kept.Count);
                }
                if (r.Session != session) r.Steps = -1; // a new session: read again
                (r.Title, r.Task, r.Session, r.Ended) = (title, task, session!, ended);
                r.Passed |= passed;
                if (!string.IsNullOrEmpty(model)) r.Model = model!;
                WriteIndex(index);
            }
        }
        catch (Exception) { /* remembering must not break a job */ }
    }

    /// <summary>The hint for a new job's title and task on <paramref name="model"/>, or "" (nothing alike, or any trouble).</summary>
    /// <summary>
    /// The closest done job to start from (its first step), when one is alike enough to replay (bug 207); null when none.
    /// </summary>
    public static (Recipe Recipe, Step Step)? FirstOf(string title, string task, string? exceptKey, string? model)
    {
        try
        {
            List<Recipe> index;
            lock (Gate) index = ReadIndex();
            foreach (var (r, score) in Best(WithShared(index, ReadIndex(SharedFolder)), title, task, exceptKey, 3, model, Alike))
            {
                var steps = r.Shared ? ReadSteps(SharedFolder, r.Key) ?? [] : StepsOf(r, index);
                if (steps.Count > 0) return (r, steps[0]);
            }
        }
        catch (Exception) { }
        return null;
    }

    public static string HintFor(string title, string task, string? exceptKey, string? model)
    {
        try
        {
            List<Recipe> index;
            lock (Gate) index = ReadIndex();
            var all = WithShared(index, ReadIndex(SharedFolder));
            var alike = Best(all, title, task, exceptKey, ListedJobs + 2, model, Listed);
            var sb = new StringBuilder();
            Recipe? replayed = null;
            foreach (var (r, score) in alike)
            {
                if (score < Alike) break;
                var steps = r.Shared ? ReadSteps(SharedFolder, r.Key) ?? [] : StepsOf(r, index);
                if (steps.Count == 0) continue;
                sb.Append(Hint(r, steps, title, task));
                replayed = r;
                break;
            }
            sb.Append(Earlier(alike.Select(a => a.Recipe).Where(r => r != replayed).Take(ListedJobs), model));
            return sb.ToString();
        }
        catch (Exception) { }
        return "";
    }

    /// <summary>Done jobs listed for a model, newest first.</summary>
    public const int DoneListed = 15;

    /// <summary>
    /// The jobs done on <paramref name="model"/> (bug 156), newest first, as a block a new chat, brief or job starts from:
    /// what was already done there, so "the same as we did for 7 to 14" builds on it instead of studying it again. "" none.
    /// </summary>
    public static string DoneOn(string model)
    {
        try
        {
            List<Recipe> index;
            lock (Gate) index = ReadIndex();
            return DoneOn(index, model);
        }
        catch (Exception) { return ""; }
    }

    internal static string DoneOn(IEnumerable<Recipe> index, string model)
    {
        if (string.IsNullOrEmpty(model)) return "";
        var done = index.Where(r => !IsCheck(r) && string.Equals(r.Model, model, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.Ended).Take(DoneListed).ToList();
        if (done.Count == 0) return "";
        var sb = new StringBuilder("Jobs already done on this model (newest first; their steps replay with worked_code, and recall_chats finds what was asked and decided):\n");
        foreach (var r in done)
            sb.Append($"- \"{OneLine(r.Title, 100)}\" ({r.Ended:yyyy-MM-dd}{(r.Passed ? ", passed its check" : "")}): {OneLine(FirstSentence(r.Task), 160)}\n");
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>A recipe's steps: kept ones, else read from its transcript once and kept.</summary>
    private static List<Step> StepsOf(Recipe r, List<Recipe> index)
    {
        if (r.Steps >= 0 && ReadSteps(r.Key) is { } kept) return kept;
        var steps = Chat.HistoryArchive.Find(r.Session) is { } lines ? FromTranscript(lines()) : [];
        lock (Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StepsFile(r.Key))!);
            File.WriteAllText(StepsFile(r.Key), JsonSerializer.Serialize(steps), new UTF8Encoding(false));
            r.Steps = steps.Count;
            // Bug 138 (25 Nov 2026): a read that failed here (the index being replaced by the other Revit window) came back
            // empty and was written back, wiping every done job. Now an unreadable index is left alone.
            if (TryReadIndex(Folder) is { } fresh && fresh.FirstOrDefault(x => x.Key == r.Key) is { } same)
            {
                same.Steps = steps.Count;
                WriteIndex(fresh);
            }
        }
        return steps;
    }

    /// <summary>This PC's done jobs, then the shared library's (with their steps read) whose key this PC doesn't have.</summary>
    internal static List<Recipe> WithShared(List<Recipe> mine, List<Recipe> shared)
    {
        var all = new List<Recipe>(mine);
        var have = new HashSet<string>(mine.Select(r => r.Key), StringComparer.Ordinal);
        foreach (var r in shared)
            if (r.Key.Length > 0 && r.Steps > 0 && have.Add(r.Key)) { r.Shared = true; all.Add(r); }
        return all;
    }

    /// <summary>
    /// The owner's PC, before the library is uploaded: every done job whose steps were never read has them read from its
    /// transcript now, so it travels with them. Never throws.
    /// </summary>
    public static void FillSteps()
    {
        try
        {
            List<Recipe> index;
            lock (Gate) index = ReadIndex();
            foreach (var r in index.Where(r => r.Steps < 0).ToList())
                try { StepsOf(r, index); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }
        catch (Exception) { }
    }

    private static List<Step>? ReadSteps(string key) => ReadSteps(Folder, key);

    private static List<Step>? ReadSteps(string folder, string key)
    {
        try
        {
            var file = StepsFile(folder, key);
            return File.Exists(file) ? JsonSerializer.Deserialize<List<Step>>(File.ReadAllText(file)) : null;
        }
        catch (Exception) { return null; }
    }

    private static List<Recipe> ReadIndex() => ReadIndex(Folder);

    private static List<Recipe> ReadIndex(string folder) => TryReadIndex(folder) ?? [];

    /// <summary>The index; empty when there is none yet, null when it is there but can't be read now (tried a few times).</summary>
    internal static List<Recipe>? TryReadIndex(string folder)
    {
        var file = Path.Combine(folder, "index.json");
        for (var attempt = 0; ; attempt++)
        {
            try { return File.Exists(file) ? JsonSerializer.Deserialize<List<Recipe>>(File.ReadAllText(file)) ?? [] : []; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 4) { System.Threading.Thread.Sleep(150); }
            catch (Exception) { return null; }
        }
    }

    private static void WriteIndex(List<Recipe> index)
    {
        Directory.CreateDirectory(Folder);
        var temp = IndexFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(index), new UTF8Encoding(false));
        if (File.Exists(IndexFile)) File.Replace(temp, IndexFile, null);
        else File.Move(temp, IndexFile);
    }

    private static string OneLine(string text, int max)
    {
        var t = System.Text.RegularExpressions.Regex.Replace(text ?? "", @"\s+", " ").Trim();
        return t.Length > max ? t.Substring(0, max) + "…" : t;
    }

    private static string ModelsMark => Path.Combine(Folder, "models filled.txt");

    /// <summary>
    /// Once per PC (bug 155): done jobs remembered before recipes kept their model get it from the chat they were in, so a
    /// new job finds the same model's earlier jobs first.
    /// </summary>
    internal static void FillModelsOnce()
    {
        if (File.Exists(ModelsMark)) return;
        var modelOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var conv in Chat.ChatStore.All())
            foreach (var job in conv.Jobs)
                if (job.Key.Length > 0 && !string.IsNullOrEmpty(conv.Key)) modelOf[job.Key] = conv.Key;
        var filled = 0;
        lock (Gate)
        {
            if (TryReadIndex(Folder) is not { } index) return;
            filled = FillModels(index, modelOf);
            if (filled > 0) WriteIndex(index);
        }
        Directory.CreateDirectory(Folder);
        File.WriteAllText(ModelsMark, $"{DateTime.UtcNow:s} gave {filled} done jobs their model");
    }

    /// <summary>Gives each recipe with no model the one <paramref name="modelOf"/> names for its key; how many it gave.</summary>
    internal static int FillModels(List<Recipe> index, IReadOnlyDictionary<string, string> modelOf)
    {
        var filled = 0;
        foreach (var r in index)
            if (r.Model.Length == 0 && modelOf.TryGetValue(r.Key, out var model)) { r.Model = model; filled++; }
        return filled;
    }

    private static string BackfillMark => Path.Combine(Folder, "from history.txt");

    /// <summary>
    /// Once per PC, off Revit's thread: every job that ended done in every saved chat is remembered (steps are read when a
    /// new job first needs them). <paramref name="jobsFolder"/> gives a chat's jobs folder (its sessions.json). Never throws.
    /// </summary>
    public static void BackfillOnce(Func<Chat.Conversation, string> jobsFolder) => System.Threading.Tasks.Task.Run(() =>
    {
        try { FillModelsOnce(); } catch (Exception) { }
        try
        {
            // Done once, unless the index is empty while steps are kept (bug 138 wiped it): then rebuilt from the chats again.
            if (File.Exists(BackfillMark) && !(ReadIndex().Count == 0 && Directory.Exists(Path.Combine(Folder, "steps")) &&
                Directory.EnumerateFiles(Path.Combine(Folder, "steps"), "*.json").Any())) return;
            var count = 0;
            foreach (var conv in Chat.ChatStore.All())
            {
                var folder = jobsFolder(conv);
                foreach (var job in conv.Jobs.Where(j => j.State == Chat.JobBoard.Done && j.GoalCheck == 0))
                {
                    var session = Chat.JobSessions.Get(folder, job.Key);
                    if (string.IsNullOrEmpty(session)) continue;
                    Remember(job.Key, job.Title, job.Task, session, job.PassedAt > DateTime.MinValue, job.Ended > DateTime.MinValue ? job.Ended : job.Created, conv.Key);
                    count++;
                }
            }
            Directory.CreateDirectory(Folder);
            File.WriteAllText(BackfillMark, $"{DateTime.UtcNow:s} remembered {count} done jobs from every chat");
        }
        catch (Exception) { /* tried again next start */ }
    });
}
