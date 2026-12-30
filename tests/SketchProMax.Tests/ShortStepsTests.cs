using SketchProMax.Revit;
using SketchProMax.Tools;

/// <summary>
/// Bug 186: in a port model the owner couldn't move around while jobs ran. Copies of a view with its detailing held Revit
/// 60-80 s each, an auto sync 37 s, link reloads 85 s, and job checks 11-21 s, all under their hand.
/// </summary>
internal static class ShortStepsTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var s = TimeSpan.FromSeconds;
        var m = TimeSpan.FromMinutes;

        check("short steps: a small detailing copy still goes in one go", !DetailingPartsMath.Needed(DetailingPartsMath.OneGoMost), "");
        check("short steps: a big one goes in parts", DetailingPartsMath.Needed(1362), "");
        check("short steps: a part is sized from the last part's speed",
            DetailingPartsMath.NextPart(40, s(4)) == 15 && DetailingPartsMath.NextPart(40, s(0.1)) == DetailingPartsMath.MaxPart
            && DetailingPartsMath.NextPart(10, s(60)) == DetailingPartsMath.MinPart && DetailingPartsMath.NextPart(0, s(1)) == DetailingPartsMath.FirstPart,
            $"{DetailingPartsMath.NextPart(40, s(4))}");
        var groups = DetailingPartsMath.Groups(6, [(4, 1), (5, 4)]);
        check("short steps: a dimension and the lines it measures stay in one part",
            groups.Count == 4 && groups[1].SequenceEqual([1, 4, 5]) && groups[0].SequenceEqual([0]), string.Join(" ", groups.Select(g => string.Join(",", g))));
        var queue = new Queue<List<int>>(groups);
        var first = DetailingPartsMath.TakePart(queue, 2);
        check("short steps: a part takes whole groups, at least one", first.SequenceEqual([0]) && DetailingPartsMath.TakePart(queue, 2).SequenceEqual([1, 4, 5]), "");

        check("short steps: auto sync waits while the user used Revit in the last minute", AutoSyncRule.WaitsForUser(true, m(10)), "");
        check("short steps: but never past 30 minutes of unsynced work", !AutoSyncRule.WaitsForUser(true, m(31)), "");
        check("short steps: with nobody at Revit it syncs", !AutoSyncRule.WaitsForUser(false, m(1)), "");
        var rule = new AutoSyncRule();
        rule.Changed("m", true, [1, 2, 3]);
        var oldest = rule.Oldest("m", DateTime.Now.AddMinutes(5));
        check("short steps: the oldest unsynced change is timed", oldest > m(4) && oldest < m(6), oldest.ToString());
        rule.Synced("m");
        check("short steps: a sync starts the clock again", rule.Oldest("m", DateTime.Now) == TimeSpan.Zero, "");

        check("short steps: a job's link reload and save wait for a quiet minute", GiveWayMath.Heavy("reload_links") && GiveWayMath.Heavy("save_model") && !GiveWayMath.Heavy("run_revit_code"), "");
        check("short steps: a quiet minute means a minute without input at that Revit",
            GiveWayMath.UsedWithin(true, s(50), GiveWayMath.QuietMinute) && !GiveWayMath.UsedWithin(true, s(70), GiveWayMath.QuietMinute)
            && !GiveWayMath.UsedWithin(false, s(1), GiveWayMath.QuietMinute), "");
        check("short steps: the heavy wait ends after 10 minutes", GiveWayMath.HeavyWaits(true, true, m(9)) && !GiveWayMath.HeavyWaits(true, true, m(11)) && !GiveWayMath.HeavyWaits(false, true, s(1)), "");

        check("short steps: a read of the model alone can be answered again", ReadReuseMath.Keepable("return new FilteredElementCollector(doc).OfClass(typeof(Floor)).GetElementCount();"), "");
        check("short steps: a read of the screen, selection or clock can't",
            !ReadReuseMath.Keepable("return uidoc.ActiveView.Name;") && !ReadReuseMath.Keepable("return DateTime.Now;") && !ReadReuseMath.Keepable(""), "");
        var reuse = new ReadReuseMath();
        var now = DateTime.UtcNow;
        var k1 = ReadReuseMath.Key("m", 7, "return 1;");
        reuse.Keep(k1, k1, "{\"result\":1}", now);
        check("short steps: the same read on the same model version is answered from the last run", reuse.Find(k1, now.AddMinutes(1)) == "{\"result\":1}", "");
        check("short steps: after a change it is read again", reuse.Find(ReadReuseMath.Key("m", 8, "return 1;"), now) is null, "");
        check("short steps: an answer is kept 30 minutes at most", reuse.Find(k1, now.AddMinutes(31)) is null, "");
        var k2 = ReadReuseMath.Key("m", 9, "return 2;");
        reuse.Keep(k2, ReadReuseMath.Key("m", 10, "return 2;"), "x", now);
        check("short steps: a read the model changed under is not kept", reuse.Find(k2, now) is null, "");
    }
}
