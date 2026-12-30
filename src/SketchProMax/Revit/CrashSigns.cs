using W = SketchProMax.Revit.LifelineWatchMath;

namespace SketchProMax.Revit;

/// <summary>
/// The general guard in front of every chat job step (bug 176, 30 Dec 2026). Of the Revit closes recorded on the owner's
/// PC since October, three came with the disk Revit writes its temp files to full ("Insufficient disk space to create the
/// temporary files", 3 and 13 Nov, and a near miss on 21 Nov), and Revit goes on crashing at each step while it stays
/// full. Lifeline already shows a hint for that and for low memory and Windows' window-handle limit, but chat jobs carried
/// on regardless. Now a chat call is held, with nothing run, while one of those signs holds: a change or an export when the
/// disk has under 2 GB or memory under 1 GB free, or Revit is near its window-handle limit; any call at all once the disk is
/// under 500 MB. The job is told why, to save nothing more and wait, and Lifeline's hint tells the user what to free.
/// Reading the signs is plain Windows calls (no message to Revit's window) and is kept 20 s.
/// The rules are in <see cref="CrashSignsMath"/>, with no Revit, so the tests run them.
/// </summary>
internal static class CrashSigns
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(20);
    private static readonly object Gate = new();
    private static (string Path, DateTime At, W.Signs Signs)? _last;
    private static DateTime _lastLog = DateTime.MinValue;

    /// <summary>The guard for one chat call: reads the signs (kept 20 s) and logs a hold once a minute. Null to run it.</summary>
    public static string? Check(string tool, bool modifies, string? modelPath)
    {
        try
        {
            var signs = Read(modelPath ?? "");
            var held = CrashSignsMath.Hold(signs, tool, modifies);
            if (held is not null && DateTime.UtcNow - _lastLog > TimeSpan.FromMinutes(1))
            {
                _lastLog = DateTime.UtcNow;
                Tools.ActivityLog.Note("crash_signs_held", $"{tool}: {held}");
            }
            return held;
        }
        catch (Exception) { return null; }
    }

    private static W.Signs Read(string modelPath)
    {
        lock (Gate)
        {
            if (_last is { } kept && kept.Path == modelPath && DateTime.UtcNow - kept.At < KeepFor) return kept.Signs;
        }
        var signs = LifelineWatch.Read(modelPath);
        lock (Gate) _last = (modelPath, DateTime.UtcNow, signs);
        return signs;
    }
}
