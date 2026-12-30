using SketchProMax.Tools;

/// <summary>A berth missing what the other berths of the model have, in the model and on its sheets (bug 182). Made-up harbour.</summary>
internal static class BerthCompletenessTests
{
    private static BerthCompleteness.Berth B(int n, double length, params (string Kind, int Count)[] counts) =>
        new(n, counts.ToDictionary(c => c.Kind, c => c.Count, StringComparer.Ordinal), length);

    public static void Run(Action<string, bool, string> check)
    {
        const string blinding = "Floors: Floor: Blinding 75", sand = "Floors: Floor: Stabilised sand 300", ring = "Specialty Equipment: Ring: Harbour ring";
        var berths = new List<BerthCompleteness.Berth>
        {
            B(1, 200, ("Structural Foundation: Pile: P1", 120), (ring, 1)),
            B(2, 100, ("Structural Foundation: Pile: P1", 60), (sand, 2)),
            B(3, 200, ("Structural Foundation: Pile: P1", 118), (blinding, 36), (sand, 14)),
            B(4, 200, ("Structural Foundation: Pile: P1", 121), (blinding, 33), (sand, 15)),
            B(5, 100, ("Structural Foundation: Pile: P1", 59), (blinding, 18), (sand, 7)),
            B(6, 200, ("Structural Foundation: Pile: P1", 119), (blinding, 40), (sand, 16)),
        };
        var gaps = BerthCompleteness.Compare(berths, [1, 2]);
        check("completeness (bug 182): a berth with none of a type the other berths all have is listed, with how many its length calls for",
            gaps.Any(g => g.Berth == 1 && g.Kind == blinding && g.Have == 0 && g.Expected is >= 33 and <= 40 && g.Problem.StartsWith("missing"))
            && gaps.Any(g => g.Berth == 2 && g.Kind == blinding && g.Have == 0 && g.Expected is >= 16 and <= 20), string.Join(" | ", gaps.Select(g => $"{g.Berth} {g.Kind} {g.Have}/{g.Expected}")));
        check("completeness (bug 182): far too few for the length is listed; a half-length berth with half the piles is not; a type only one other berth has is not",
            gaps.Any(g => g.Berth == 2 && g.Kind == sand && g.Have == 2 && g.Problem.StartsWith("far too few"))
            && !gaps.Any(g => g.Kind.StartsWith("Structural Foundation")) && !gaps.Any(g => g.Kind == ring) && gaps.All(g => g.Berth is 1 or 2), "");
        check("completeness (bug 182): only the berths checked are listed, and the whole model when none is named",
            BerthCompleteness.Compare(berths, [3]).Count == 0 && BerthCompleteness.Compare(berths, []).Any(g => g.Berth == 1), "");
        check("completeness (bug 182): the berth number from the parameter's text",
            BerthCompleteness.NumberOf("4") == 4 && BerthCompleteness.NumberOf("04") == 4 && BerthCompleteness.NumberOf("Berth 12") == 12 && BerthCompleteness.NumberOf("") == 0 && BerthCompleteness.NumberOf("none") == 0, "");

        // Spacing and offset along a quay that runs at an angle: tie-downs every 6 m, 1.5 m in from the edge.
        static List<(double X, double Y)> Line(double step, double off, int n, double angle = 0.6)
        {
            double ux = Math.Cos(angle), uy = Math.Sin(angle), mm = 1 / 304.8;
            return Enumerable.Range(0, n).Select(i => (X: i * step * mm * ux - off * mm * uy, Y: i * step * mm * uy + off * mm * ux)).ToList();
        }
        List<(double X, double Y)> Quay(int n, double length) => Line(length * 1000 / (n - 1), 0, n).Concat(Line(length * 1000 / (n - 1), 30000, n)).ToList();
        var quay = Quay(41, 240);
        var six = BerthCompleteness.Layout(quay, Line(6000, 1500, 30));
        check("layout (bug 182): spacing and offset from the nearer edge come out in mm, whatever the quay's direction",
            six is { } l && Math.Abs(l.SpacingMm - 6000) < 5 && Math.Abs(l.OffsetMm - 1500) < 5, six.ToString() ?? "");
        const string tie = "Generic Models: Tie down: TD1";
        BerthCompleteness.Berth L(int n, double spacing, double offset) =>
            new(n, new() { [tie] = 30 }, 240, new() { [tie] = BerthCompleteness.Layout(quay, Line(spacing, offset, 30))!.Value });
        var laid = new List<BerthCompleteness.Berth> { L(1, 9000, 1500), L(2, 6000, 2500), L(3, 6000, 1500), L(4, 6100, 1450), L(5, 5950, 1520) };
        var placed = BerthCompleteness.Compare(laid, [1, 2, 3]);
        check("layout (bug 182): items spaced or set back differently from the other berths are listed; within the slack they are not",
            placed.Any(g => g.Berth == 1 && g.Kind == tie + " (spacing)" && g.Have == 9000 && Math.Abs(g.Expected - 6000) < 100)
            && placed.Any(g => g.Berth == 2 && g.Kind == tie + " (offset across the quay)") && !placed.Any(g => g.Berth == 3)
            && !placed.Any(g => g.Berth == 1 && g.Kind.EndsWith("(offset across the quay)")), string.Join(" | ", placed.Select(g => $"{g.Berth} {g.Kind} {g.Have}/{g.Expected}")));

        // Sheets: the same series compared between berths, a missing view or tag type by its sheet.
        var sheets = new List<BerthCompleteness.Berth>
        {
            B(1, 0, ("101|view: BERTH n PILES PLAN - PART 1", 1), ("101|tag: Pile Tag: Mark", 0)),
            B(3, 0, ("101|view: BERTH n PILES PLAN - PART 1", 1), ("101|tag: Pile Tag: Mark", 48), ("101|dimension: Linear: 2.5 mm", 12), ("301|view: BERTH n CROSS SECTION", 1)),
            B(4, 0, ("101|view: BERTH n PILES PLAN - PART 1", 1), ("101|tag: Pile Tag: Mark", 52), ("101|dimension: Linear: 2.5 mm", 14), ("301|view: BERTH n CROSS SECTION", 1)),
        };
        var numbers = new Dictionary<(int Berth, int Series), string> { [(1, 101)] = "HB-01-SC-101", [(3, 101)] = "HB-03-SC-101", [(4, 101)] = "HB-04-SC-101" };
        var lines = SheetContentMath.Issues([], BerthCompleteness.Compare(sheets, [1], 1), numbers);
        check("sheets (bug 182): a tag type and dimensions the same sheet of the other berths has are listed on the berth's sheet, under their checks; a sheet the berth lacks is left to the format check",
            lines.Any(i => i.Sheet == "HB-01-SC-101" && i.Check == "Tags" && i.Problem.Contains("Pile Tag: Mark"))
            && lines.Any(i => i.Sheet == "HB-01-SC-101" && i.Check == "Dimensions") && !lines.Any(i => i.Problem.Contains("301")), string.Join(" | ", lines.Select(i => i.Sheet + " " + i.Check + " " + i.Problem)));
        check("sheets (bug 182): names lose their berth, so the same view of two berths has one name",
            SheetContentMath.General("Berth 4 Piles Plan - Part 1") == SheetContentMath.General("BERTH 12  PILES PLAN - PART 1") && SheetContentMath.CheckOf("spot level: Spot") == "Dimensions"
            && SheetContentMath.CheckOf("text note: 2.5") == "Notes" && SheetContentMath.CheckOf("schedule: X") == "Schedules", "");
        var model = SheetContentMath.Issues(gaps, [], numbers);
        check("completeness (bug 182): model gaps are the format check's lines for the berth, under Model, and go into the berth's job task",
            model.All(i => i.Check == "Model" && i.Sheet.StartsWith("Berth ")) && SubmissionPlan.BerthOf(model[0]) is 1 or 2
            && SubmissionPlan.GapsText(model, 1).Contains("Blinding 75") && SubmissionPlan.GapsText(model, 3) == ""
            && SubmissionPlan.StageOf("model")!.Checks.Contains("Model") && SubmissionPlan.Stages[0].Key == "model" && SubmissionPlan.StageOf("notes")!.Checks.Contains("Notes"), "");

        var root = BuildOnTests.Root();
        string Src(string p) => File.ReadAllText(Path.Combine(root, "src/SketchProMax/Tools", p));
        check("completeness (bug 182): the format check and prepare_submission compare berths at the start (plan) and at the end (status), from one kept read",
            Src("SubmissionFormatTool.cs").Contains("issues.AddRange(gaps);") && Src("SubmissionFormatTool.cs").Contains("CompleteInStep(")
            && Src("PrepareSubmissionTool.cs").Contains("SubmissionFormatTool.Complete(doc)?.Issues(run.Berths)") && Src("PrepareSubmissionTool.cs").Contains("issues.AddRange(contents.Issues(list))")
            && Src("SubmissionFormatTool.cs").Contains("BerthGaps.ReadAll(doc)") && Src("SubmissionFormatTool.cs").Contains("BerthGaps.InSteps("), "");
        check("completeness (bug 182): berth_gaps is one built-in tool, read-only, in short steps, building on the kept list (only what changed)",
            Src("BerthGapsTool.cs").Contains("ModifiesModel => false") && Src("BerthGapsTool.cs").Contains("ReadsInSteps = true")
            && Src("BerthGaps.cs").Contains("ChangeTracker.TakeFor(doc, Who)") && Src("BerthGaps.cs").Contains("IssueGate.StepBudgetMs")
            && Src("BerthGaps.cs").Contains("Revit.GiveWay.WaitAsync") && Src("BerthGaps.cs").Contains("GiveBackFor")
            && Src("ToolRegistry.cs").Contains("new BerthGapsTool()") && Src("PrepareSubmissionTool.cs").Contains("PlanInSteps("), "");

        // The kept list: counts, length and layout come from the items; an item removed or moved to another berth counts at once.
        var ledger = new BerthCompleteness.Ledger();
        long id = 1;
        foreach (var b in new[] { 1, 2, 3 })
            for (var i = 0; i < 20; i++)
            {
                var px = b * 2000 + i * (6000 / 304.8);
                ledger.Set(id++, new BerthCompleteness.Item(b, "Specialty Equipment: Tie-down: TD1", px, 5, true, true, px - 1, 4, px + 1, 6, true));
                if (b != 1) ledger.Set(id++, new BerthCompleteness.Item(b, blinding, px, 0, true, false, px - 10, -2, px + 10, 2, true));
            }
        var kept = ledger.Berths();
        check("completeness (bug 182): the kept list gives each berth's counts, length and the spacing of placed items",
            kept.Count == 3 && kept[0].Counts.GetValueOrDefault(blinding) == 0 && kept[1].Counts[blinding] == 20
            && kept[0].LengthM is > 110 and < 120 && kept[0].Layout!.TryGetValue("Specialty Equipment: Tie-down: TD1", out var td) && Math.Abs(td.SpacingMm - 6000) < 5,
            string.Join(" | ", kept.Select(k => $"{k.Number} {k.LengthM:0.0} {string.Join(",", k.Counts)}")));
        var firstBlinding = ledger.Items.First(p => p.Value.Kind == blinding).Key;
        ledger.Set(firstBlinding, null);
        ledger.Set(5000, new BerthCompleteness.Item(1, blinding, 2000, 0, true, false, 1990, -2, 2010, 2, true));
        var after = ledger.Berths();
        check("completeness (bug 182): an element removed or added changes the kept counts at once, with nothing read again",
            after[0].Counts[blinding] == 1 && after[1].Counts[blinding] == 19, "");
        ledger.SetNote(9001, new BerthCompleteness.Note(77, "tag: Pile Tag: PT"));
        ledger.SetNote(9002, new BerthCompleteness.Note(78, "tag: Pile Tag: PT"));
        ledger.SetNote(9003, new BerthCompleteness.Note(99, "text note: 2.5mm"));
        var kept2 = ledger.Sheets(new Dictionary<long, (int, int)> { [77] = (1, 301), [78] = (2, 301) }, [(1, 301, "view: BERTH n PLAN"), (2, 301, "view: BERTH n PLAN")]);
        check("completeness (bug 182): sheet contents are counted by the berth and series of the view or sheet that owns them; others are left out",
            kept2.Count == 2 && kept2[0].Counts["301|tag: Pile Tag: PT"] == 1 && kept2[0].Counts["301|view: BERTH n PLAN"] == 1
            && !kept2.SelectMany(b => b.Counts.Keys).Any(k => k.Contains("text note")), "");
    }
}
