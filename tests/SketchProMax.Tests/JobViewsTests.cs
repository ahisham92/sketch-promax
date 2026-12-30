using SketchProMax.Revit;

/// <summary>Bug 191: a job step leaves no view open and says what it changed.</summary>
internal static class JobViewsTests
{
    public static void Run(Action<string, bool, string> check)
    {
        check("views: only the views the step opened are closed, never the one the user is on",
            JobViewsMath.ToClose([1, 2], [1, 2, 3, 4], 4).SequenceEqual([3L]), "");
        check("views: nothing opened, nothing closed", JobViewsMath.ToClose([1, 2], [1, 2], 2).Count == 0, "");
        check("views: the step moved the user's view: it goes back", JobViewsMath.GoBack(2, 3, [1, 2, 3]) == 2, "");
        check("views: not back to a view that is no longer open, nor when unchanged", JobViewsMath.GoBack(2, 3, [1, 3]) is null && JobViewsMath.GoBack(2, 2, [2]) is null, "");
        var text = JobViewsMath.Summary([(10, "Dimensions"), (11, "Dimensions"), (12, "Structural Column Tags")], 1);
        check("views: a change says what it changed, by category, with ids", text.Contains("changed 3 elements (Dimensions 2, Structural Column Tags 1) and deleted 1") && text.Contains("Ids: 10, 11, 12"), text);
        check("views: nothing changed, nothing said", JobViewsMath.Summary([], 0) == "", "");
        var now = DateTime.UtcNow;
        check("views: many tabs with jobs working: a hint, at most once an hour",
            JobViewsMath.Hint(12, true, null, now) && !JobViewsMath.Hint(12, true, now.AddMinutes(-30), now) && JobViewsMath.Hint(20, true, now.AddMinutes(-61), now)
            && !JobViewsMath.Hint(11, true, null, now) && !JobViewsMath.Hint(30, false, null, now), "");
    }
}
