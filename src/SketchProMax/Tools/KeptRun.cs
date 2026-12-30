using System.IO;
using System.Text;
using System.Text.Json;

namespace SketchProMax.Tools;

/// <summary>
/// Kept code run by its id, not typed out again (bug 170). The owner, 30 Dec 2026: "I see same things done many times yet
/// they take much time although their codes should be ready". That day the jobs made 361 code calls and wrote 463,000
/// characters of code; 173 of their 296 minutes were the AI writing, and only 16 calls were built on code kept from an
/// earlier day. Even a job that did find the kept code had to read it back (worked_code get) and then type all of it again
/// into run_revit_code, a few thousand characters a call. Now run_revit_code and run_revit_query_code take
/// from = a kept code's id (or a step of a job done before, "key#N") and replace = the few bits that differ (berth numbers,
/// ids, levels): Sketch ProMax puts the code together itself and runs it, so the job sends a hundred characters instead.
/// What runs is plain code as before: it is shown, held, kept and counted exactly like code written out.
/// </summary>
internal static class KeptRun
{
    /// <summary>The longest text that one replace may look for or put in.</summary>
    public const int MaxReplace = 4000;

    /// <summary>What a code call's arguments became: the code to run, or why there is none.</summary>
    public sealed record Expanded(string Code, string Description, bool? OwnTransactions, string From, int Replaced);

    /// <summary>
    /// The code of <paramref name="from"/> with <paramref name="replace"/> applied, or an error text. <paramref name="kept"/>
    /// gives a kept entry's code and description by id; <paramref name="step"/> a done job's step input (JSON) by "key#N".
    /// </summary>
    public static (Expanded? Run, string? Error) Expand(string from, JsonElement? replace, string? description,
        Func<string, (string Code, string Description, bool OwnTransactions)?> kept, Func<string, string?> step)
    {
        from = (from ?? "").Trim();
        if (from.Length == 0) return (null, "from is empty: give a kept code's id (from worked_code, or the id in a note) or a done job's step (key#N).");
        string code, what;
        bool? own = null;
        if (from.Contains('#'))
        {
            if (step(from) is not { Length: > 0 } input) return (null, $"No step '{from}' of a job done before. The ids are in the job's task; worked_code action=find finds kept code.");
            try
            {
                using var doc = JsonDocument.Parse(input);
                var root = doc.RootElement;
                code = root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
                what = root.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";
                if (root.TryGetProperty("own_transactions", out var o) && o.ValueKind is JsonValueKind.True or JsonValueKind.False) own = o.GetBoolean();
            }
            catch (JsonException) { code = what = ""; }
            if (code.Length == 0)
                return (null, $"Step '{from}' is not a code call (or its code was cut when it was kept), so it can't run from its id: worked_code action=get id={from} shows its input.");
        }
        else
        {
            if (kept(from) is not { } entry || entry.Code.Length == 0)
                return (null, $"No kept code with id '{from}'. worked_code action=find gives the ids.");
            (code, what, own) = (entry.Code, entry.Description, entry.OwnTransactions);
        }

        var pairs = Pairs(replace, out var bad);
        if (bad is not null) return (null, bad);
        var missing = new List<string>();
        foreach (var (old, @new) in pairs)
        {
            if (code.IndexOf(old, StringComparison.Ordinal) < 0) { missing.Add(old); continue; }
            code = code.Replace(old, @new);
        }
        if (missing.Count > 0)
            return (null, $"Nothing was run: {string.Join(", ", missing.Select(m => "'" + OneLine(m, 80) + "'"))} " +
                          $"{(missing.Count == 1 ? "is" : "are")} not in the code of {from} (replace looks for the exact text, case and spaces too). " +
                          $"worked_code action=get id={from} shows the code; send from and replace again with text taken from it.");
        var desc = string.IsNullOrWhiteSpace(description) ? what : description!.Trim();
        return (new Expanded(code, desc, own, from, pairs.Count), null);
    }

    /// <summary>
    /// The replace pairs: [{"old":"…","new":"…"}, …], or {"old text":"new text", …}. Empty when none (the kept code runs
    /// as it is). <paramref name="bad"/> says what is wrong with them.
    /// </summary>
    internal static List<(string Old, string New)> Pairs(JsonElement? replace, out string? bad)
    {
        bad = null;
        var list = new List<(string, string)>();
        if (replace is not { } r || r.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return list;
        var value = r;
        // A client that sent the list as JSON text.
        if (r.ValueKind == JsonValueKind.String)
        {
            var text = r.GetString() ?? "";
            if (text.Trim().Length == 0) return list;
            try { using var parsed = JsonDocument.Parse(text); value = parsed.RootElement.Clone(); }
            catch (JsonException) { bad = "replace must be a list of {\"old\":…,\"new\":…} pairs."; return list; }
        }
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in value.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String) list.Add((p.Name, p.Value.GetString() ?? ""));
                else { bad = $"replace: the new text for '{OneLine(p.Name, 60)}' must be text."; return list; }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("old", out var o) || o.ValueKind != JsonValueKind.String)
                { bad = "replace must be a list of {\"old\":…,\"new\":…} pairs, each old being text."; return list; }
                var n = item.TryGetProperty("new", out var nv) && nv.ValueKind == JsonValueKind.String ? nv.GetString() ?? "" : "";
                list.Add((o.GetString() ?? "", n));
            }
        }
        else { bad = "replace must be a list of {\"old\":…,\"new\":…} pairs."; return list; }
        foreach (var (o, n) in list)
        {
            if (o.Length == 0) { bad = "replace: an old text is empty."; return list; }
            if (o.Length > MaxReplace || n.Length > MaxReplace)
            { bad = $"replace changes up to {MaxReplace} characters at a time; for bigger changes write the code out."; return list; }
        }
        return list;
    }

    /// <summary>
    /// A code call's arguments with from/replace turned into code, for every caller; the same arguments when the call
    /// already has code or no from. <paramref name="error"/>: nothing to run, and why.
    /// </summary>
    public static IDictionary<string, JsonElement>? Arguments(string tool, IDictionary<string, JsonElement>? arguments, out string? error,
        Func<string, (string Code, string Description, bool OwnTransactions)?> kept, Func<string, string?> step)
    {
        error = null;
        if (tool is not ("run_revit_code" or "run_revit_query_code") || arguments is null) return arguments;
        if (!arguments.TryGetValue("from", out var f) || f.ValueKind != JsonValueKind.String || (f.GetString() ?? "").Trim().Length == 0) return arguments;
        if (arguments.TryGetValue("code", out var c) && c.ValueKind == JsonValueKind.String && (c.GetString() ?? "").Trim().Length > 0) return arguments;
        string? desc = arguments.TryGetValue("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        JsonElement? replace = arguments.TryGetValue("replace", out var r) ? r : null;
        var (run, why) = Expand(f.GetString()!, replace, desc, kept, step);
        if (run is null) { error = why; return arguments; }
        var copy = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var pair in arguments) if (pair.Key is not ("from" or "replace")) copy[pair.Key] = pair.Value;
        copy["code"] = Json(run.Code);
        copy["description"] = Json(run.Description);
        if (run.OwnTransactions is { } own && !arguments.ContainsKey("own_transactions")) copy["own_transactions"] = Json(own);
        return copy;
    }

    /// <summary>The live library: a kept entry's code by id, a done job's step input by key#N.</summary>
    public static (string Code, string Description, bool OwnTransactions)? Kept(string id)
    {
        try
        {
            if (Ran.Find(Ran.Folder, id) is { } ran) return ran;
            var e = WorkedCode.Load().FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            return e is null ? null : (WorkedCode.CodeOf(e), e.Description, e.OwnTransactions);
        }
        catch (Exception) { return null; }
    }

    public static string? Step(string id)
    {
        try { return JobRecipes.StepById(id)?.Input; }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Code that just worked, by an id of its exact text (bug 178). On 30 Dec 2026 jobs typed out again, for the next berth,
    /// view or sheet, code they or another job had run minutes before (38 calls, 107,000 characters), because nothing gave
    /// them an id for it: the library keeps code by its shape and folds a run into an older entry, so its id can hold other
    /// code later. This id always gives back this exact code, so from=… with replace runs what the job meant and nothing else.
    /// One small file each, for both Revit windows, kept a week.
    /// </summary>
    internal static class Ran
    {
        /// <summary>Code shorter than this is quicker to type again than to name.</summary>
        public const int MinCode = 300;

        public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SketchProMax", "worked-code", "ran");

        /// <summary>The id of exactly this code: "r" and seven hex digits, never a library id (those have eight).</summary>
        public static string IdOf(string code)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(code ?? ""));
            return "r" + string.Concat(hash.Take(4).Select(b => b.ToString("x2"))).Substring(0, 7);
        }

        /// <summary>Keeps code that worked under its own id; the id, or null when it is too short to be worth naming.</summary>
        public static string? Note(string folder, string code, string description, bool ownTransactions, DateTime nowUtc)
        {
            code ??= "";
            if (code.Trim().Length < MinCode) return null;
            var id = IdOf(code);
            try
            {
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, id + ".json");
                if (!File.Exists(path))
                    File.WriteAllText(path, JsonSerializer.Serialize(new Saved(code, description ?? "", ownTransactions)));
                else File.SetLastWriteTimeUtc(path, nowUtc);
                if (nowUtc.Minute % 10 == 0) Prune(folder, nowUtc);
            }
            catch (Exception) { return null; } // not kept: the job just isn't told an id
            return id;
        }

        public static (string Code, string Description, bool OwnTransactions)? Find(string folder, string id)
        {
            id = (id ?? "").Trim();
            if (id.Length != 8 || id[0] != 'r') return null;
            try
            {
                var path = Path.Combine(folder, id.ToLowerInvariant() + ".json");
                if (!File.Exists(path)) return null;
                var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(path));
                return saved is { Code.Length: > 0 } ? (saved.Code, saved.Description, saved.OwnTransactions) : null;
            }
            catch (Exception) { return null; }
        }

        private static void Prune(string folder, DateTime nowUtc)
        {
            foreach (var f in Directory.EnumerateFiles(folder, "r*.json"))
                try { if (nowUtc - File.GetLastWriteTimeUtc(f) > TimeSpan.FromDays(7)) File.Delete(f); }
                catch (Exception) { /* next time */ }
        }

        /// <summary>The line a code result ends with: how to run the same code for the next berth, view or sheet by its id.</summary>
        public static string Line(string id) =>
            $"Ran as {id}. For this same step on another berth, view or sheet, don't type the code again: send from=\"{id}\" " +
            "with replace=[{\"old\":…,\"new\":…}] for only what differs (ids, berth numbers, names).";

        private sealed record Saved(string Code, string Description, bool OwnTransactions);
    }

    /// <summary>The line that tells a job how to run kept code without typing it again.</summary>
    public static string HowTo(string id) =>
        $"Run it without typing it again: run_revit_code (or run_revit_query_code) with from=\"{id}\" and replace=[{{\"old\":\"…\",\"new\":\"…\"}}] " +
        "for only what differs (berth numbers, ids, levels, names, sizes); no replace runs it as it is.";

    private static JsonElement Json<T>(T value)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(value));
        return doc.RootElement.Clone();
    }

    private static string OneLine(string s, int max)
    {
        var t = (s ?? "").Replace('\r', ' ').Replace('\n', ' ');
        return t.Length <= max ? t : t.Substring(0, max) + "…";
    }
}
