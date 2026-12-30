using SketchProMax.Tools;

/// <summary>Bug 193: a berth's sheets, views and annotation counts from the kept list.</summary>
internal static class BerthInventoryTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var views = new[]
        {
            new BerthInventoryMath.Placed(2, "02-SC-101", "PILES PLAN 1", 10, "B2 PART 1 PILES PLAN", "FloorPlan"),
            new BerthInventoryMath.Placed(2, "02-SC-101", "PILES PLAN 1", 11, "B2 PILES LEGEND", "Legend"),
            new BerthInventoryMath.Placed(3, "03-SC-101", "PILES PLAN 1", 20, "B3 PART 1 PILES PLAN", "FloorPlan"),
        };
        var notes = new (long, string)[] { (10, "tag: Pile Tag: 2.5"), (10, "tag: Pile Tag: 2.5"), (10, "dimension: Linear: 2.5"), (20, "tag: Pile Tag: 2.5"), (99, "tag: x") };
        var two = BerthInventoryMath.Sheets(views, notes, [2]);
        check("inventory: only the asked berths, each sheet with its views", two.Count == 1 && two[0].Sheet == "02-SC-101" && two[0].Views.Count == 2, two.Count.ToString());
        var plan = two[0].Views.First(v => v.Id == 10);
        check("inventory: a view's annotations by type, most first", plan.Annotations == 3 && plan.ByType.First().Key == "tag: Pile Tag: 2.5" && plan.ByType["tag: Pile Tag: 2.5"] == 2, plan.Annotations.ToString());
        check("inventory: a view with none says 0", two[0].Views.First(v => v.Id == 11).Annotations == 0, "");
        check("inventory: berths in order", BerthInventoryMath.Sheets(views, notes, [3, 2]).Select(s => s.Berth).SequenceEqual([2, 3]), "");
    }
}
