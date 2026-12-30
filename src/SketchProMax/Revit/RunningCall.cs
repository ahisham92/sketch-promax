using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace SketchProMax.Revit;

/// <summary>
/// The tool call running in Revit right now, kept in a small file per Revit process (logs\running-PID.json) for as long
/// as it runs. A Revit that closes by itself mid-call (a crash leaves no activity-log line, and the chat keeps no
/// arguments) leaves the file behind: the next start finds it (<see cref="Recover"/>) and the activity log says which
/// call Revit closed during, with its arguments (the code of run_revit_code, for one). Nested calls (the field test, a
/// recipe) name the innermost one. No Revit API: App switches it on and writes what <see cref="Recover"/> returns.
/// </summary>
internal static class RunningCall
{
    /// <summary>Longest arguments text kept, as the activity log keeps.</summary>
    public const int MaxArgs = 4000;

    /// <summary>On in the Sketch ProMax core (not TritoRevit's), set at start.</summary>
    public static volatile bool Enabled;

    /// <summary>This core's version, set at start.</summary>
    public static string Version = "";

    /// <summary>Tests point it at a folder of their own.</summary>
    internal static string? FolderOverride { get; set; }

    private static readonly object Gate = new();
    private static readonly Stack<Entry> Open = new();

    internal sealed class Entry
    {
        public string Time { get; set; } = "";
        public string Where { get; set; } = "";
        public string Tool { get; set; } = "";
        public string Model { get; set; } = "";
        public string Version { get; set; } = "";
        public string Arguments { get; set; } = "";
        /// <summary>The key of a code call's whole code (<see cref="CrashedCode.Key"/>), so the same code is known after a crash; "" for other calls.</summary>
        public string CodeKey { get; set; } = "";
        /// <summary>Revit's journal of this process, so the next start can read when Revit hit its own error (bug 173).</summary>
        public string Journal { get; set; } = "";
        /// <summary>Set once the call ended and nothing else is running: the file then keeps the last call, for a crash between calls.</summary>
        public string Ended { get; set; } = "";
        /// <summary>The call that ended last before this one started, and when ("" when none this session).</summary>
        public string LastTool { get; set; } = "";
        public string LastEnded { get; set; } = "";
    }

    /// <summary>This Revit's journal file (Application.RecordingJournalFilename), set at start; null or "" when unknown.</summary>
    public static string? Journal;

    /// <summary>The last call that ended (tool and time), named in the next call's file.</summary>
    private static (string Tool, string Time)? _last;

    private static string Folder => FolderOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SketchProMax", "logs");

    internal static string FileOf(int pid) => Path.Combine(Folder, $"running-{pid}.json");

    private static int Pid => Process.GetCurrentProcess().Id;

    /// <summary>A call starts (<paramref name="where"/>: chat, ribbon, field test, …). Pair it with <see cref="End"/> in a finally.</summary>
    public static void Begin(string where, string tool, string? model, IReadOnlyDictionary<string, JsonElement>? args)
    {
        if (!Enabled) return;
        string arguments;
        try { arguments = args is null ? "" : JsonSerializer.Serialize(args); }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException) { arguments = ""; }
        var entry = new Entry
        {
            Time = DateTime.Now.ToString("s"), Where = where, Tool = tool, Model = model ?? "", Version = Version,
            Arguments = arguments.Length > MaxArgs ? arguments.Substring(0, MaxArgs) + "…" : arguments,
            CodeKey = CrashedCode.IsCodeTool(tool) && CrashedCode.CodeOf(args) is { Length: > 0 } code ? CrashedCode.Key(code) : "",
            Journal = Journal ?? "",
        };
        lock (Gate)
        {
            if (_last is { } last) { entry.LastTool = last.Tool; entry.LastEnded = last.Time; }
            Open.Push(entry);
            Save(entry);
        }
    }

    /// <summary>The innermost call running now (its tool name, and where it came from), or null. Any thread.</summary>
    public static (string Tool, string Where)? Current
    {
        get
        {
            lock (Gate) return Open.Count > 0 ? (Open.Peek().Tool, Open.Peek().Where) : null;
        }
    }

    /// <summary>When the last call ended (Environment.TickCount), for work that waits while calls keep coming (bug 133).</summary>
    public static volatile int LastEnded = Environment.TickCount - 3_600_000;

    /// <summary>The call ended (any way): the one around it is the running call again, or none.</summary>
    public static void End()
    {
        LastEnded = Environment.TickCount;
        if (!Enabled) return;
        lock (Gate)
        {
            var ended = Open.Count > 0 ? Open.Pop() : null;
            var now = DateTime.Now.ToString("s");
            if (ended is not null) _last = (ended.Tool, now);
            if (Open.Count > 0) Save(Open.Peek());
            else if (ended is not null)
            {
                // Nothing runs now: the file keeps the call that just ended, marked ended, so a crash between calls can say
                // what ran last (bug 173). Clear removes it when Revit closes normally.
                ended.Ended = now;
                Save(ended);
            }
            else Delete(FileOf(Pid));
        }
    }

    /// <summary>This core stops (Revit closes, a version switch): nothing of it is running.</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            Open.Clear();
            _last = null;
            Delete(FileOf(Pid));
        }
    }

    /// <summary>
    /// The calls earlier Revit sessions closed during: the files of processes that are no longer a running Revit, each
    /// as one line for the activity log (their files are removed). Never this process's own.
    /// </summary>
    public static List<string> Recover() => Recover(Pid, IsRevitRunning, CrashedCode.Remember, ReadJournalTail);

    /// <summary>What <see cref="Recover"/> found, by process id: the field test's interrupted report names the call too.</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> Recovered = new();

    /// <summary>
    /// The files of Revit processes that are gone. A call still running is described and remembered (its code refused
    /// next time), unless Revit's journal shows that Revit hit its own error before the call started: then the call was
    /// only caught in the crash and is not blamed (bug 173: on 2026-12-30 Revit failed during its own worksharing refresh
    /// and a join check that started 10 s later was named as the cause). A file left after a call ended says something
    /// only when the journal shows a crash: nothing of Sketch ProMax was running, and which call ran last.
    /// </summary>
    internal static List<string> Recover(int self, Func<int, bool> alive, Action<Entry>? remember = null, Func<string, IReadOnlyList<string>>? journal = null)
    {
        var lines = new List<string>();
        string[] files;
        try { files = Directory.Exists(Folder) ? Directory.GetFiles(Folder, "running-*.json") : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return lines; }
        foreach (var file in files)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (!int.TryParse(name.Substring("running-".Length), out var pid) || pid == self || alive(pid)) continue;
            try
            {
                var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllText(file));
                if (entry is not null)
                {
                    var crash = entry.Journal.Length > 0 && journal is not null ? CrashIn(journal(entry.Journal)) : null;
                    var line = Describe(entry, crash);
                    if (line is not null)
                    {
                        lines.Add(line);
                        Recovered[pid] = line;
                    }
                    // The chat hears of it, and the same code is refused from now on (bug 139); not for a test's file, and
                    // not for a call that only started after Revit had already failed, or one that had ended.
                    if (entry.Ended.Length == 0 && !StartedAfter(entry, crash)) remember?.Invoke(entry);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            Delete(file);
        }
        return lines;
    }

    /// <summary>Revit's own error in a journal: when it happened (the journal's last time before it) and its code ("" when not given).</summary>
    internal sealed record Crash(DateTime At, string Code);

    private static readonly System.Text.RegularExpressions.Regex JournalStamp =
        new("^\\s*'[A-Z] (?<t>\\d{2}-\\w{3}-\\d{4} \\d{2}:\\d{2}:\\d{2})");
    private static readonly System.Text.RegularExpressions.Regex ExceptionCode = new("ExceptionCode=(?<c>0x[0-9A-Fa-f]+)");

    /// <summary>
    /// Revit's fatal error in the journal's lines, or null: the last ExceptionCode= line (written as Revit goes down), timed
    /// by the "Exception occurred" line just before it when there is one (that is when it happened; the code line comes
    /// seconds later), else the last "Exception occurred" line.
    /// </summary>
    internal static Crash? CrashIn(IReadOnlyList<string> lines)
    {
        int codeAt = -1, occurred = -1;
        for (var i = lines.Count - 1; i >= 0 && codeAt < 0; i--)
            if (lines[i].IndexOf("ExceptionCode=", StringComparison.Ordinal) >= 0) codeAt = i;
        var from = codeAt >= 0 ? codeAt : lines.Count - 1;
        for (var i = from; i >= 0 && i >= from - 400 && occurred < 0; i--)
            if (lines[i].IndexOf("Exception occurred", StringComparison.OrdinalIgnoreCase) >= 0) occurred = i;
        if (codeAt < 0 && occurred < 0) return null;
        var at = occurred >= 0 ? occurred : codeAt;
        for (var i = at; i >= 0; i--)
        {
            var m = JournalStamp.Match(lines[i]);
            if (m.Success && DateTime.TryParseExact(m.Groups["t"].Value, "dd-MMM-yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var t))
                return new Crash(t, codeAt >= 0 && ExceptionCode.Match(lines[codeAt]) is { Success: true } c ? c.Groups["c"].Value : "");
        }
        return null;
    }

    /// <summary>True when the call started clearly after Revit's own error (2 s, as journal times are to the second).</summary>
    internal static bool StartedAfter(Entry e, Crash? crash) =>
        crash is not null && DateTime.TryParse(e.Time, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var start)
        && start >= crash.At.AddSeconds(2);

    /// <summary>The activity log's line for a call Revit closed during (null: an ended call and no crash in the journal: nothing to say).</summary>
    internal static string? Describe(Entry e, Crash? crash = null)
    {
        var error = crash is null ? "" : $"Revit hit its own error{(crash.Code.Length > 0 ? " " + crash.Code : "")} at {crash.At:HH:mm:ss} (its journal)";
        var last = e.LastTool.Length > 0 ? $" The call before it, {e.LastTool}, ended at {Clock(e.LastEnded)}." : "";
        if (e.Ended.Length > 0)
            return crash is null ? null
                : $"Revit closed by itself: {error}, while nothing of Sketch ProMax was running" + (e.Model.Length > 0 ? $" on '{e.Model}'" : "") +
                  $". The last call, {e.Tool} (from {e.Where}), ended at {Clock(e.Ended)}" + (e.Version.Length > 0 ? $", Sketch ProMax {e.Version}." : ".");
        var where = (e.Where.Length > 0 ? $" (from {e.Where})" : "") + (e.Model.Length > 0 ? $" on '{e.Model}'" : "");
        var args = ". Its arguments: " + (e.Arguments.Length > 0 ? e.Arguments : "(none)");
        var version = e.Version.Length > 0 ? $", Sketch ProMax {e.Version}" : "";
        if (StartedAfter(e, crash))
            return $"Revit closed by itself: {error}, before {e.Tool}{where} started at {Clock(e.Time)}{version}, so {e.Tool} did not cause it " +
                   "(it was only caught in the crash and is not held back)." + last + args;
        return $"Revit closed by itself while {e.Tool} was running{where}, started {e.Time}{version}" +
               (crash is null ? "" : $". {error}") + "." + last + args.Substring(1);
    }

    private static string Clock(string time) =>
        DateTime.TryParse(time, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t) ? t.ToString("HH:mm:ss") : time;

    /// <summary>The journal's last 512 KB, as lines (the file of a closed Revit, so nothing else holds it). Never throws.</summary>
    internal static IReadOnlyList<string> ReadJournalTail(string file)
    {
        var lines = new List<string>();
        try
        {
            if (!File.Exists(file)) return lines;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = 512 * 1024;
            if (stream.Length > bytes) stream.Seek(-bytes, SeekOrigin.End);
            using var reader = new StreamReader(stream);
            if (stream.Position > 0) reader.ReadLine();
            while (reader.ReadLine() is { } line) lines.Add(line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return lines;
    }

    /// <summary>True when <paramref name="pid"/> is a running Revit (the field test's journal uses the same check).</summary>
    internal static bool IsRevitRunning(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && p.ProcessName.IndexOf("Revit", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    private static void Save(Entry entry)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FileOf(Pid), JsonSerializer.Serialize(entry));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* only the diagnosis after a crash is lost */ }
    }

    private static void Delete(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
