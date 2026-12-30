using System.IO;
using System.Text;

namespace SketchProMax.Chat;

/// <summary>
/// The files behind the Sketch ProMax window (<see cref="CompanionMath"/>), in %LOCALAPPDATA%\SketchProMax\companion,
/// shared by every Revit on this PC: a snapshot per chat (written by the pane on Revit's thread), an inbox per chat
/// (written by the window, flushed to disk before it says received), the ids the pane has taken, and the hold. Any thread;
/// never throws.
/// </summary>
internal static class Companion
{
    private static readonly object Gate = new();

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SketchProMax", "companion");

    /// <summary>For the tests: another folder.</summary>
    internal static string? FolderOverride;

    private static string Dir => FolderOverride ?? Folder;

    private static string Safe(string key)
    {
        var sb = new StringBuilder();
        foreach (var c in key) sb.Append(char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        return sb.Length == 0 ? "chat" : sb.ToString();
    }

    public static readonly int OwnPid = System.Diagnostics.Process.GetCurrentProcess().Id;

    // ---- Snapshots (the pane, on Revit's thread, when it is free) --------------------------------------------------

    private static string _lastWritten = "";

    public static void WriteSnapshot(CompanionMath.Snapshot s)
    {
        try
        {
            // Unchanged apart from its time: not written again more than every 10 s.
            var body = CompanionMath.Serialize(s with { At = default });
            lock (Gate)
            {
                if (body == _lastWritten && DateTime.UtcNow - _lastAt < TimeSpan.FromSeconds(10)) return;
                _lastWritten = body;
                _lastAt = DateTime.UtcNow;
            }
            Directory.CreateDirectory(Dir);
            var file = Path.Combine(Dir, "snapshot-" + Safe(s.ChatKey) + ".json");
            var temp = file + "." + OwnPid + ".tmp";
            File.WriteAllText(temp, CompanionMath.Serialize(s));
            if (File.Exists(file)) File.Replace(temp, file, null);
            else File.Move(temp, file);
        }
        catch (Exception) { /* the window shows the last one */ }
    }

    private static DateTime _lastAt;

    public static List<CompanionMath.Snapshot> Snapshots()
    {
        var list = new List<CompanionMath.Snapshot>();
        try
        {
            if (!Directory.Exists(Dir)) return list;
            foreach (var file in Directory.GetFiles(Dir, "snapshot-*.json"))
            {
                try
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromHours(12)) continue;
                    if (CompanionMath.ReadSnapshot(File.ReadAllText(file)) is { } s) list.Add(s);
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
        return list;
    }

    // ---- The inbox (the window writes, the chat's pane takes) -------------------------------------------------------

    /// <summary>Writes the entry to the chat's inbox and to disk (flushed). True once it is safe there.</summary>
    public static bool Append(string chatKey, CompanionMath.Entry e)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Dir);
                using var fs = new FileStream(Path.Combine(Dir, "inbox-" + Safe(chatKey) + ".jsonl"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                var bytes = Encoding.UTF8.GetBytes(CompanionMath.Line(e) + "\n");
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>The chat's entries not taken yet, oldest first.</summary>
    public static List<CompanionMath.Entry> Waiting(string chatKey)
    {
        try
        {
            var inbox = Path.Combine(Dir, "inbox-" + Safe(chatKey) + ".jsonl");
            if (!File.Exists(inbox)) return [];
            var all = CompanionMath.Parse(ReadShared(inbox));
            var takenFile = Path.Combine(Dir, "taken-" + Safe(chatKey) + ".txt");
            var taken = new HashSet<string>(File.Exists(takenFile) ? ReadShared(takenFile) : [], StringComparer.Ordinal);
            return CompanionMath.NotTaken(all, taken);
        }
        catch (Exception) { return []; }
    }

    /// <summary>The pane took this entry (its answer or message is in the chat now).</summary>
    public static void Taken(string chatKey, string id)
    {
        try
        {
            lock (Gate)
            {
                using var fs = new FileStream(Path.Combine(Dir, "taken-" + Safe(chatKey) + ".txt"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                var bytes = Encoding.UTF8.GetBytes(id + "\n");
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
        }
        catch (Exception) { }
    }

    private static List<string> ReadShared(string file)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line.Trim());
        return lines;
    }

    // ---- The hold (the window sets it; the bridge reads it before a job's step) ------------------------------------

    private static CompanionMath.Hold _hold = new(false, []);
    private static int _holdReadAt = Environment.TickCount - 10_000;

    private static string HoldFile => Path.Combine(Dir, "hold.json");

    /// <summary>The hold now (read from disk at most once a second, so every Revit sees the same).</summary>
    public static CompanionMath.Hold Hold
    {
        get
        {
            lock (Gate)
            {
                if (unchecked(Environment.TickCount - _holdReadAt) < 1000) return _hold;
                _holdReadAt = Environment.TickCount;
                try { _hold = CompanionMath.ReadHold(File.Exists(HoldFile) ? File.ReadAllText(HoldFile) : null); }
                catch (Exception) { /* the last one read */ }
                return _hold;
            }
        }
    }

    /// <summary>True while no job step may start in this Revit.</summary>
    public static bool HoldsHere => CompanionMath.Holds(Hold, OwnPid);

    /// <summary>Holds or frees all jobs (<paramref name="pid"/> null) or the jobs using one Revit. Saved before it returns.</summary>
    public static bool SetHold(int? pid, bool on)
    {
        try
        {
            lock (Gate)
            {
                var now = CompanionMath.ReadHold(File.Exists(HoldFile) ? File.ReadAllText(HoldFile) : null);
                var windows = new List<int>(now.Windows);
                var all = now.All;
                if (pid is null) { all = on; if (!on) windows.Clear(); }
                else if (on) { if (!windows.Contains(pid.Value)) windows.Add(pid.Value); }
                else windows.Remove(pid.Value);
                // A Revit that closed holds nothing.
                windows.RemoveAll(p => p != OwnPid && !Alive(p));
                _hold = new CompanionMath.Hold(all, windows);
                Directory.CreateDirectory(Dir);
                var temp = HoldFile + "." + OwnPid + ".tmp";
                using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write))
                {
                    var bytes = Encoding.UTF8.GetBytes(CompanionMath.WriteHold(_hold));
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }
                if (File.Exists(HoldFile)) File.Replace(temp, HoldFile, null);
                else File.Move(temp, HoldFile);
                _holdReadAt = Environment.TickCount;
            }
            Tools.ActivityLog.Note("window_hold", pid is null ? (on ? "all jobs held from the Sketch ProMax window" : "all jobs go on") : (on ? $"jobs using Revit {pid} held" : $"jobs using Revit {pid} go on"));
            return true;
        }
        catch (Exception) { return false; }
    }

    private static bool Alive(int pid)
    {
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); return !p.HasExited; }
        catch (Exception) { return false; }
    }
}
