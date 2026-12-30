using SketchProMax.Revit;
using W = SketchProMax.Revit.LifelineWatchMath;

/// <summary>Bug 175: a chat job step waits instead of closing Revit while the disk is full, memory is low or window handles are nearly used up.</summary>
internal static class CrashSignsTests
{
    public static void Run(Action<string, bool, string> check)
    {
        static W.Signs S(long disk = 50_000, long memory = 20_000, int handles = 2_000) => new(4_000, memory, 65_000, disk, "C:", handles);

        check("crash signs: a healthy PC holds nothing", CrashSignsMath.Hold(S(), "join_elements", modifies: true) is null && CrashSignsMath.Hold(S(), "list_views_and_sheets", false) is null, "");

        var full = CrashSignsMath.Hold(S(disk: 1_200), "join_elements", modifies: true) ?? "";
        check("crash signs: a change waits while the disk has under 2 GB free", full.StartsWith("Not run: drive C: has only 1.2 GB free") && full.Contains("Nothing was changed"), full);
        check("crash signs: an export waits too", CrashSignsMath.Hold(S(disk: 1_200), "export_pdf", modifies: false) is not null, "");
        check("crash signs: a small read still runs with under 2 GB", CrashSignsMath.Hold(S(disk: 1_200), "get_element_parameters", modifies: false) is null, "");

        var none = CrashSignsMath.Hold(S(disk: 300), "get_element_parameters", modifies: false) ?? "";
        check("crash signs: nothing runs once the disk has under 500 MB", none.Contains("300 MB free") && none.Contains("even to read"), none);

        var memory = CrashSignsMath.Hold(S(memory: 700), "run_revit_code", modifies: true) ?? "";
        check("crash signs: a change waits while memory is low", memory.Contains("0.7 GB of memory left"), memory);
        var handles = CrashSignsMath.Hold(S(handles: 9_100), "create_sheets", modifies: true) ?? "";
        check("crash signs: a change waits when Revit is near its window-handle limit", handles.Contains("9,100") || handles.Contains("9100"), handles);
        check("crash signs: an unknown reading holds nothing", CrashSignsMath.Hold(S(disk: -1, memory: -1), "join_elements", true) is null, "");

    }
}
