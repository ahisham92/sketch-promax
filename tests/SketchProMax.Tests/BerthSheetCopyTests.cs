using SketchProMax.Tools;
using static SketchProMax.Tools.BerthSheetCopyMath;

/// <summary>Copying a finished berth's sheet to another berth (bug 206). Made-up harbour and sheet numbers.</summary>
internal static class BerthSheetCopyTests
{
    public static void Run(Action<string, bool, string> check)
    {
        check("berth copy (bug 206): berth names and sheet numbers swap, other numbers stay",
            SwapBerth("BERTH 7 - PART 2", 7, 6) == "BERTH 6 - PART 2" && SwapBerth("HX-07-SC-101", 7, 6) == "HX-06-SC-101"
            && SwapBerth("BERTH 17 PLAN", 7, 6) == "BERTH 17 PLAN" && SwapBerth("B7 FRAMING", 7, 6) == "B6 FRAMING"
            && SwapBerth("B70 SC-107", 7, 6) == "B70 SC-107" && SwapBerth("BERTH 07 PLAN", 7, 6) == "BERTH 6 PLAN",
            $"{SwapBerth("BERTH 7 - PART 2", 7, 6)} | {SwapBerth("HX-07-SC-101", 7, 6)} | {SwapBerth("BERTH 17 PLAN", 7, 6)} | {SwapBerth("B70 SC-107", 7, 6)}");
        check("berth copy (bug 206): the berth of a sheet number or a view name",
            BerthOf("HX-07-SC-101") == 7 && BerthOf("Berth 12 framing plan") == 12 && BerthOf("GENERAL NOTES") is null && BerthOf("HX-00-SC-201") is null, "");

        var src = new List<Placed> { new(1, "BERTH 7 - FRAMING PART 1", "1", "plan"), new(2, "SECTION A", "2", "section"), new(3, "PILE LEGEND", "", "legend") };
        var tgt = new List<Placed> { new(13, "PILE LEGEND", "", "legend"), new(12, "SECTION A-A", "2", "section"), new(11, "BERTH 6 - FRAMING PART 1", "1", "plan") };
        var pairs = Pair(src, tgt, 7, 6);
        check("berth copy (bug 206): views pair by the swapped name, then by detail number, and keep the source order",
            pairs.Count == 3 && pairs[0].Target?.ViewId == 11 && pairs[0].How == "name" && pairs[1].Target?.ViewId == 12 && pairs[1].How == "detail number"
            && pairs[2].Target?.ViewId == 13, string.Join(" | ", pairs.Select(p => $"{p.Source.ViewId}->{p.Target?.ViewId} {p.How}")));
        var lone = Pair([new(1, "X", "", "plan"), new(2, "Y", "", "plan")], [new(9, "Z", "", "plan")], 7, 6);
        check("berth copy (bug 206): two views of a kind with no name or number are not guessed", lone.All(p => p.Target is null), "");

        // A crop turned by 2.4 degrees and moved 300 m along: the crop-to-crop motion carries a point across.
        var turn = 2.4 * Math.PI / 180;
        var truth = new Rigid2(turn, 984.0, 12.5);
        var box = new List<(double X, double Y)> { (0, 0), (200, 0), (200, 60), (0, 60) };
        var moved = box.Select(truth.Apply).ToList();
        var motion = CropToCrop(CropFrame(box), CropFrame(moved, turn));
        var p = motion.Apply((37, 21)); var q = truth.Apply((37, 21));
        check("berth copy (bug 206): crop to crop finds a turned and moved view", Math.Abs(p.X - q.X) < 1e-6 && Math.Abs(p.Y - q.Y) < 1e-6, $"{p} vs {q}");
        var flipped = CropFrame(moved.Skip(2).Concat(moved.Take(2)).ToList(), turn);
        check("berth copy (bug 206): the side's half-turn ambiguity goes to the hint", Math.Abs(Rigid2.Normalize(flipped.Angle - turn)) < 1e-9, $"{flipped.Angle}");

        // Piles of one berth, the same piles of the other berth a bit off the crop's guess: the fit recovers the true motion.
        var rnd = new Random(7);
        var piles = Enumerable.Range(0, 40).Select(i => new Spot("pile", i % 3 == 0 ? "P900" : "P1200", i % 8 * 6.5 + rnd.NextDouble() * 0.3, i / 8 * 5.0)).ToList();
        var there = piles.Select(s => { var m = truth.Apply((s.X, s.Y)); return s with { X = m.X, Y = m.Y }; }).ToList();
        var mid = (there.Average(s => s.X), there.Average(s => s.Y));
        var guess = truth.Then(Rigid2.RotationAbout(mid, 0.004)).Then(new Rigid2(0, 0.6, -0.4));
        var (fit, n, rms) = Refine(guess, piles, there, 2.0);
        check("berth copy (bug 206): the fit on matched piles recovers the motion from a rough start",
            n == 40 && rms < 1e-6 && Math.Abs(fit.Angle - truth.Angle) < 1e-9 && Math.Abs(fit.Tx - truth.Tx) < 1e-6, $"{n} pairs, rms {rms}");
        var two = Refine(guess, piles.Take(2).ToList(), there.Take(2).ToList(), 2.0);
        check("berth copy (bug 206): with fewer than three pairs the start is kept", two.Motion == guess, "");
        check("berth copy (bug 206): the nearest of the same type wins over a slightly nearer one of another type",
            Nearest([new("pile", "P900", 1.0, 0), new("pile", "P1200", 1.1, 0)], new("pile", "P1200", 0, 0), (0.95, 0), 2.0) == 1, "");

        var source = new List<Note>
        {
            new("tag", "Pile tag", "101", "", 10, 10, 1, "Horizontal leader False"),
            new("tag", "Pile tag", "102", "", 20, 10, 2, "Horizontal leader False"),
            new("tag", "Pile tag", "103", "", 30, 10, 3, "Horizontal leader False"),
            new("dim", "Linear 2.5", "101,102", "", 15, 15, 4),
            new("text", "Note 2.5", "", "TYPICAL  BAY", 5, 40, 5),
        };
        var target = new List<Note>
        {
            new("tag", "Pile tag", "101", "", 10.02, 10, 11, "Horizontal leader False"),
            new("tag", "Pile tag", "102", "", 20, 10, 12, "Vertical leader False"),
            new("dim", "Linear 2.5", "101,102", "", 15, 19, 14),
            new("text", "Note 2.5", "", "typical bay", 5, 40, 15),
            new("text", "Note 2.5", "", "STRAY NOTE", 50, 50, 16),
        };
        var verdicts = Compare(source, target, 0.15);
        string V(long id) => verdicts.First(v => v.Source?.Id == id).Verdict.ToString();
        check("berth copy (bug 206): annotations compare as same, moved (also a tag turned the other way), missing and extra",
            V(1) == "Same" && V(2) == "Moved" && V(3) == "Missing" && V(4) == "Moved" && V(5) == "Same"
            && verdicts.Count(v => v.Verdict == Verdict.Extra) == 1 && verdicts.First(v => v.Verdict == Verdict.Extra).Target!.Id == 16,
            string.Join(" | ", verdicts.Select(v => $"{v.Source?.Id}/{v.Target?.Id} {v.Verdict}")));
        var left = Left(["missing pile tag", "missing pile tag", "extra note"], 1);
        check("berth copy (bug 206): what is left is grouped and capped", left.Count == 2 && left[0] == "missing pile tag (x2)" && left[1] == "and 1 more", string.Join(" | ", left));
    }
}
