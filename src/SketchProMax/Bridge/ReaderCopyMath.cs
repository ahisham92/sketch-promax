using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace SketchProMax.Bridge;

/// <summary>
/// The reader copy (bug 195, 30 Dec 2026): a second, minimized Revit with a detached copy of a workshared model
/// (detached, so it never touches the central and can't sync or save over it), where jobs' reads of work that
/// isn't their own fresh change run, so the user's Revit is held only for changes. Off by default (Settings > Chat) until
/// tried. Pure: the add-in, the connector program and the tests compile this file.
/// </summary>
internal static class ReaderCopyMath
{
    /// <summary>Set for the reader Revit: the central model's path it opens a detached copy of.</summary>
    public const string SourceVar = "SKETCHPROMAX_READER_SOURCE";
    /// <summary>Set for the reader Revit: the user's Revit process; the reader closes itself when it's gone.</summary>
    public const string ParentVar = "SKETCHPROMAX_READER_PARENT";

    /// <summary>Memory kept free for the rest of the PC besides the copy.</summary>
    public const long ReserveMb = 6000;
    /// <summary>A copy holds about this share of the live window's memory (no undo history, no open views but one).</summary>
    public const double CopyShare = 0.7;
    public const long CopyAtLeastMb = 3000;
    /// <summary>After a reader that failed to open or closed by itself, the next try waits this long.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(30);
    /// <summary>Jobs count as working when a job step ran within this.</summary>
    public static readonly TimeSpan JobsRecent = TimeSpan.FromMinutes(10);

    public static long NeededMb(long liveMb) => Math.Max(CopyAtLeastMb, (long)(liveMb * CopyShare)) + ReserveMb;

    public static bool ShouldStart(bool on, bool workshared, bool jobsWorking, long freeMb, long liveMb, bool running, DateTime? lastTry, DateTime now) =>
        on && workshared && jobsWorking && !running && freeMb >= NeededMb(liveMb) && (lastTry is null || now - lastTry.Value >= RetryAfter);

    /// <summary>The reads a job may send to the copy (with from_copy=true): read-only tools whose answer is the model's.</summary>
    public static readonly HashSet<string> ReadTools = new(StringComparer.Ordinal)
    {
        "run_revit_query_code", "capture_view_image", "berth_gaps", "list_views_and_sheets", "query_elements", "get_element_parameters",
        "list_text_notes", "read_schedule", "views_showing",
    };

    public static bool Route(string tool, bool fromCopy, bool job) => job && fromCopy && ReadTools.Contains(tool);

    /// <summary>The copy shows the model as it was in central when it was opened: fresh while the user's window hasn't synchronized since.</summary>
    public static bool Fresh(DateTime openedUtc, DateTime? lastSyncUtc) => lastSyncUtc is null || openedUtc >= lastSyncUtc.Value;

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SketchProMax", "reader");

    public static string Key(string centralPath)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(centralPath.Trim().ToLowerInvariant()))).Replace("-", "").Substring(0, 16);
    }

    /// <summary>The file the user's window writes at each sync: UTC ticks.</summary>
    public static string SyncFile(string centralPath) => Path.Combine(Folder, Key(centralPath) + ".synced");

    public static DateTime? LastSync(string centralPath)
    {
        try
        {
            var f = SyncFile(centralPath);
            return File.Exists(f) && long.TryParse(File.ReadAllText(f).Trim(), out var ticks) ? new DateTime(ticks, DateTimeKind.Utc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static void NoteSync(string centralPath, DateTime utc)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(SyncFile(centralPath), utc.Ticks.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static string Note(DateTime openedLocal) =>
        $"From the reader copy of this model, as it was in central at {openedLocal:HH:mm} (the user's Revit wasn't held). " +
        "Changes made since the last sync, yours included, are not in it: read those live (without from_copy). Ids are the same as live.\n\n";

    public const string FellBack = "\n\n(Read live: the reader copy isn't open or is older than the last sync.)";
}
