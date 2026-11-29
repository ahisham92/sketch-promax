using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SketchProMax.Revit;

/// <summary>
/// Code that closed Revit (bug 139, 29 Nov 2026: one run_revit_query_code read every text parameter of every element and
/// type and every cell of every schedule of a large model in one go; Revit closed within a minute with no error, so the
/// 90 s stop never came into play, and the chat was never told). Three guards, none of which touches a Revit command:
/// <list type="bullet">
/// <item>the next start remembers the code of a code call Revit closed during (<see cref="Remember"/>, from
/// <see cref="RunningCall.Recover()"/>), and the same code sent again is refused (<see cref="Refusal"/>);</item>
/// <item>the next answer to the chat says that Revit closed during that call, once (<see cref="TakeNote"/>);</item>
/// <item>code that reads the parameters of every element or type with no filter, or every cell of every schedule, is held
/// once with how to split it (<see cref="WholeModelScan"/>); the same code sent again runs.</item>
/// </list>
/// No Revit API, so the tests run it.
/// </summary>
internal static class CrashedCode
{
    /// <summary>Tests point it at a folder of their own.</summary>
    internal static string? FolderOverride { get; set; }

    private static string Folder => FolderOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SketchProMax", "logs");

    private static string FilePath => Path.Combine(Folder, "crashed-code.json");

    private static readonly object Gate = new();
    private static readonly List<string> Notes = new();
    private static readonly HashSet<string> Warned = new(StringComparer.Ordinal);

    internal sealed class Crash
    {
        public string Key { get; set; } = "";
        public string Tool { get; set; } = "";
        public string Time { get; set; } = "";
        public string Model { get; set; } = "";
    }

    /// <summary>The tools whose "code" argument is C# run in Revit.</summary>
    internal static bool IsCodeTool(string tool) => tool is "run_revit_code" or "run_revit_query_code";

    /// <summary>The same code always gives the same key, whatever its line endings and spacing.</summary>
    internal static string Key(string code)
    {
        var flat = Regex.Replace(code ?? "", @"\s+", " ").Trim();
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(flat));
        var sb = new StringBuilder(32);
        for (var i = 0; i < 16; i++) sb.Append(hash[i].ToString("x2"));
        return sb.ToString();
    }

    /// <summary>The code argument of a call, or "".</summary>
    internal static string CodeOf(IReadOnlyDictionary<string, JsonElement>? args) =>
        args is not null && args.TryGetValue("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";

    /// <summary>At the next start: a call Revit closed during. A code call's code is remembered; every call gives the chat a note.</summary>
    internal static void Remember(RunningCall.Entry entry)
    {
        lock (Gate)
        {
            var what = IsCodeTool(entry.Tool) ? $"{entry.Tool} (code the chat wrote)" : entry.Tool;
            Notes.Add($"Revit closed by itself while {what} was running" + (entry.Model.Length > 0 ? $" on '{entry.Model}'" : "") +
                      (entry.Time.Length > 0 ? $", started {entry.Time}" : "") + ". It was restarted since." +
                      (IsCodeTool(entry.Tool)
                          ? " That code will be refused if it is sent again: do the work in smaller filtered steps (one category or class, " +
                            "one view or a few schedules per call) or with a dedicated tool, and tell the user Revit closed during it."
                          : " Tell the user Revit closed during it before doing it again."));
            if (!IsCodeTool(entry.Tool) || entry.CodeKey.Length == 0) return;
            var list = Load();
            if (list.All(c => c.Key != entry.CodeKey))
                list.Add(new Crash { Key = entry.CodeKey, Tool = entry.Tool, Time = entry.Time, Model = entry.Model });
            if (list.Count > 200) list.RemoveRange(0, list.Count - 200);
            Save(list);
        }
    }

    /// <summary>What to add to the next answer to the chat, once: the calls Revit closed during. null: nothing.</summary>
    public static string? TakeNote()
    {
        lock (Gate)
        {
            if (Notes.Count == 0) return null;
            var text = string.Join("\n", Notes);
            Notes.Clear();
            return text;
        }
    }

    /// <summary>A code call whose very code closed Revit before: why it is refused. null: run it.</summary>
    public static string? Refusal(string tool, string code)
    {
        if (!IsCodeTool(tool) || code.Length == 0) return null;
        var key = Key(code);
        Crash? found;
        lock (Gate) found = Load().FirstOrDefault(c => c.Key == key);
        if (found is null) return null;
        return $"Not run: this exact code closed Revit when it ran on {found.Time}" + (found.Model.Length > 0 ? $" ('{found.Model}')" : "") +
               ". Don't send it again. Split the work into smaller filtered steps (one category or class with OfCategory/OfClass, " +
               "one view, or a few schedules per call), or use a tool with no code: find_in_views (text, tags and other annotation " +
               "in views and sheets) or element_readback (one element's parameters).";
    }

    // A collector of every element or every type with nothing that narrows it.
    private static readonly Regex AllElements = new(@"WhereElementIs(Not)?ElementType\s*\(\s*\)", RegexOptions.Compiled);
    private static readonly Regex Narrowed = new(@"\.OfCategory\s*\(|\.OfClass\s*\(|\.WherePasses\s*\(|FilteredElementCollector\s*\(\s*\w+\s*,", RegexOptions.Compiled);
    private static readonly Regex ReadsParameters = new(@"\.Parameters\b|\.GetOrderedParameters\s*\(|\.ParametersMap\b", RegexOptions.Compiled);
    private static readonly Regex AllSchedules = new(@"OfClass\s*\(\s*typeof\s*\(\s*ViewSchedule\s*\)\s*\)|OfType\s*<\s*ViewSchedule\s*>", RegexOptions.Compiled);
    private static readonly Regex Cells = new(@"\.GetCellText\s*\(", RegexOptions.Compiled);

    /// <summary>
    /// Code that reads every parameter of every element or type with no filter, or every cell of every schedule: held once
    /// with how to split it (bug 139). The same code sent again runs, so the chat is never stopped. null: run it.
    /// </summary>
    public static string? WholeModelScan(string tool, string code)
    {
        if (tool != "run_revit_query_code" && tool != "run_revit_code" || code.Length == 0) return null;
        var everyParameter = ReadsParameters.IsMatch(code) && UnfilteredCollector(code);
        var everyCell = AllSchedules.IsMatch(code) && Cells.IsMatch(code);
        if (!everyParameter && !everyCell) return null;
        var key = Key(code);
        lock (Gate)
        {
            if (Warned.Contains(key)) return null;
            if (Warned.Count > 2000) Warned.Clear();
            Warned.Add(key);
        }
        return "Not run yet: this code reads " +
               (everyParameter && everyCell ? "every parameter of every element and every cell of every schedule"
                   : everyParameter ? "every parameter of every element or type, with no filter" : "every cell of every schedule") +
               " in one call. On a large model that can close Revit with no error (it happened on 29 Nov 2026). Split it: one " +
               "category or class per call (OfCategory/OfClass), only the parameters you need (LookupParameter or get_Parameter), " +
               "and a few schedules per call. For text in views and sheets, find_in_views does it with no code. If it must run as " +
               "it is, send this same call again and it will run.";
    }

    /// <summary>A collector of every element or type whose own statement has no OfCategory, OfClass, WherePasses or view.</summary>
    internal static bool UnfilteredCollector(string code)
    {
        foreach (Match m in AllElements.Matches(code))
        {
            var start = code.LastIndexOf("FilteredElementCollector", m.Index, StringComparison.Ordinal);
            var end = code.IndexOf(';', m.Index);
            var statement = code.Substring(start < 0 ? 0 : start, (end < 0 ? code.Length : end) - (start < 0 ? 0 : start));
            if (!Narrowed.IsMatch(statement)) return true;
        }
        return false;
    }

    private static List<Crash> Load()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<List<Crash>>(File.ReadAllText(FilePath)) ?? new() : new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    private static void Save(List<Crash> list)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(list));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* only the refusal next time is lost */ }
    }

    /// <summary>For tests: forget the notes and the held scans (the file stays).</summary>
    internal static void ResetForTest()
    {
        lock (Gate) { Notes.Clear(); Warned.Clear(); }
    }
}
