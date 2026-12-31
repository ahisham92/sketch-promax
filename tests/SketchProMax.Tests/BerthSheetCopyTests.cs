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
        FirstRuns(check);
        var left = Left(["missing pile tag", "missing pile tag", "extra note"], 1);
        check("berth copy (bug 206): what is left is grouped and capped", left.Count == 2 && left[0] == "missing pile tag (x2)" && left[1] == "and 1 more", string.Join(" | ", left));
    }

    /// <summary>The faults of the first real runs (31 Dec 2026), made-up harbour.</summary>
    private static void FirstRuns(Action<string, bool, string> check)
    {
        check("sheet copy first runs: invisible and reference lines, hidden ones, ones outside the crop and our own earlier copies are not copied",
            !Copyable(new(new("line", "", "", "", 0, 0), "<Invisible lines>", false, true, false))
            && !Copyable(new(new("line", "", "", "", 0, 0), "Reference Line", false, true, false))
            && !Copyable(new(new("tag", "", "", "", 0, 0), "", true, true, false))
            && !Copyable(new(new("tag", "", "", "", 0, 0), "", false, false, false))
            && !Copyable(new(new("tag", "", "", "", 0, 0), "", false, true, true))
            && Copyable(new(new("line", "", "", "", 0, 0), "<Thin Lines>", false, true, false))
            && Shown(new(new("tag", "", "", "", 0, 0), "", false, true, true)), "");
        var crop = new List<(double X, double Y)> { (0, 0), (100, 0), (100, 40), (0, 40) };
        check("sheet copy first runs: inside a crop, with a margin beside it",
            Inside(crop, (50, 20)) && !Inside(crop, (150, 20)) && Inside(crop, (101, 20), 2) && !Inside(crop, (105, 20), 2) && Inside([], (9e9, 0)), "");

        // A shared parent plan holds berth B's view and berth C's view as dependent views. The collector of B's view gives
        // the whole parent's lines; earlier the copies made for C were copied again on the next run, doubling each time.
        var bCrop = new List<(double X, double Y)> { (0, 0), (100, 0), (100, 40), (0, 40) };
        var parent = new List<(long Id, double X, double Y, string Style, bool Ours)>();
        for (var i = 0; i < 6; i++) parent.Add((i + 1, 10 + i * 12, 20, "<Thin Lines>", false));
        parent.Add((7, 50, 25, "<Invisible lines>", false));
        parent.Add((8, 400, 20, "<Thin Lines>", false));          // another berth's own line, outside B's crop
        var cView = new List<Note>();                              // berth C's view, empty at first
        var made = new List<int>();
        long next = 100;
        for (var run = 0; run < 3; run++)
        {
            var src = parent.Where(l => Copyable(new(new("line", "", "", "", l.X, l.Y), l.Style, false, Inside(bCrop, (l.X, l.Y)), l.Ours)))
                .Select(l => new Note("line", l.Style, $"{Math.Round(l.X)}/{Math.Round(l.Y + 300)}", "", l.X, l.Y + 300, l.Id)).ToList();
            var v = Compare(src, cView, 0.15, 1.5);
            var missing = v.Where(x => x.Verdict == Verdict.Missing).ToList();
            made.Add(missing.Count);
            foreach (var (sNote, _, _, _) in missing)
            {
                // Made in C's dependent view: it lands in the shared parent (so B's collector sees it too) and in C's view.
                cView.Add(sNote! with { Id = ++next });
                parent.Add((next, sNote!.X, sNote.Y, sNote.Type, true));
            }
        }
        check("sheet copy first runs: a second and third run add nothing (no doubling through a shared parent view)",
            made[0] == 6 && made[1] == 0 && made[2] == 0, string.Join(", ", made));
        check("sheet copy first runs: a view that would get more than its example holds, or past the limit, is stopped",
            Runaway(64, 8, 150) && Runaway(200, 400, 150) && !Runaway(7, 30, 150), "");

        // A quay part on a bend: berth B's piles in a straight row, berth C's on an arc of 600 m radius. One rigid fit
        // leaves them far apart; the fit at a place, from the nearest piles, follows the curve.
        var from = new List<(double X, double Y)>(); var to = new List<(double X, double Y)>();
        const double r = 600 / 0.3048;
        for (var i = 0; i < 40; i++)
            for (var row = 0; row < 3; row++)
            {
                double u = i * 6 / 0.3048, w = row * 8 / 0.3048;
                from.Add((u, w));
                var a = u / r;
                to.Add((1000 + (r - w) * Math.Sin(a), 500 + r - (r - w) * Math.Cos(a)));
            }
        var whole = Rigid2.Fit(from, to);
        var at = (from[61].X + 1, from[61].Y + 2);
        var local = LocalFit(from, to, at)!.Value;
        var truthAt = to[61];
        var p = local.Motion.Apply(from[61]);
        var wholeOff = whole.Rms(from, to) * 304.8;
        var localOff = Math.Sqrt((p.X - truthAt.X) * (p.X - truthAt.X) + (p.Y - truthAt.Y) * (p.Y - truthAt.Y)) * 304.8;
        check("sheet copy first runs: on a curved part the fit follows the curve piece by piece",
            wholeOff > 150 && localOff < 50 && local.Rms * 304.8 < 100, $"whole {wholeOff:0} mm, piece {localOff:0.0} mm, near rms {local.Rms * 304.8:0.0} mm");
        check("sheet copy first runs: a view that fits worse than its limit, or on fewer than three elements, is not trusted",
            !Trusted(81, 433 / 304.8, 50 / 304.8) && !Trusted(2, 0, 50 / 304.8) && Trusted(53, 1.3 / 304.8, 50 / 304.8), "");
        check("sheet copy first runs: a viewport is moved only where it stays within the finished sheet's viewport",
            FitsWhere((0, 0, 10, 5), (0.05, 0, 10, 5), 0.1) && !FitsWhere((0, 0, 14, 5), (0, 0, 10, 5), 0.1), "");

        // Piles marked DS03 on the finished berth and DS04 on the other: their tags are the same tags, not missing and extra.
        var s1 = new List<Note> { new("tag", "Pile tag", "?", "P12 DS03", 10, 10, 1), new("tag", "Pile tag", "?", "P13 DS03", 20, 10, 2) };
        var t1 = new List<Note> { new("tag", "Pile tag", "9:55", "P12 DS04", 10.1, 10, 11), new("tag", "Pile tag", "9:56", "P14 DS04", 20, 10, 12) };
        var ds = Compare(s1, t1, 0.15, 1.5);
        check("sheet copy first runs: tags that differ only by design section pair by place",
            WithoutDesignSection("P12 DS03") == WithoutDesignSection("p12 ds-04") && ds.First(x => x.Source?.Id == 1).Verdict == Verdict.Same
            && ds.First(x => x.Source?.Id == 2).Verdict == Verdict.Missing && ds.Count(x => x.Verdict == Verdict.Extra) == 1,
            string.Join(" | ", ds.Select(x => $"{x.Source?.Id}/{x.Target?.Id} {x.Verdict}")));
    }
}
