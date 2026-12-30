using System.Globalization;
using W = SketchProMax.Revit.LifelineWatchMath;

namespace SketchProMax.Revit;

/// <summary>The rules of <see cref="CrashSigns"/> (bug 176): which signs hold which chat calls, and what the job is told. No Revit.</summary>
internal static class CrashSignsMath
{
    /// <summary>Below this, nothing from a chat job runs: even a read can need Revit's temp files.</summary>
    public const long NoCallsDiskMb = 512;

    /// <summary>
    /// Why a chat call must wait, or null to run it. <paramref name="modifies"/>: the tool changes the model or writes
    /// files (exports, saves). Pure.
    /// </summary>
    internal static string? Hold(W.Signs s, string tool, bool modifies)
    {
        string? why = null;
        if (s.FreeDiskMb >= 0 && s.FreeDiskMb < NoCallsDiskMb)
            why = $"drive {s.Disk} has only {s.FreeDiskMb:N0} MB free, and Revit needs room there for its temp files even to read";
        else if (!modifies && !Writes(tool)) return null;
        else if (s.FreeDiskMb >= 0 && s.FreeDiskMb < W.LowDiskMb)
            why = $"drive {s.Disk} has only {Gb(s.FreeDiskMb)} free; Revit closed three times before when that disk filled up during a change, a save or an export";
        else if (s.FreeMemoryMb >= 0 && s.FreeMemoryMb < W.LowMemoryMb)
            why = $"the PC has only {Gb(s.FreeMemoryMb)} of memory left (Revit uses {Gb(Math.Max(0, s.RevitMemoryMb))})";
        else if (s.Handles >= W.HandleWarn)
            why = $"Revit uses {s.Handles:N0} of the {W.HandleLimit:N0} window handles Windows allows, and closes when it runs out";
        if (why is null) return null;
        return $"Not run: {why}, so {tool} could close Revit now. Nothing was changed. Don't retry this or another change, save or export " +
               "until it's fixed: tell the user in one line what to free (delete files on that drive, close other programs or views, or " +
               "save, close and reopen Revit), and carry on only with small reads. Calls run again by themselves once it is fixed.";
    }

    /// <summary>Tools that write files without changing the model.</summary>
    internal static bool Writes(string tool) => tool.StartsWith("export_", StringComparison.Ordinal) || tool is "save_model" or "auto_sync" or "make_document" or "issue_drawings";

    private static string Gb(long mb) => (mb / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " GB";
}
