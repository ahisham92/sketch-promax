using SketchProMax.Tools;
using static SketchProMax.Tools.ModelCopyMath;

/// <summary>Making a part of the model like a finished part (bug 209). Made-up harbour, lengths and ids.</summary>
internal static class ModelCopyTests
{
    public static void Run(Action<string, bool, string> check)
    {
        // The finished berth: four full joint blocks and a short end block along x; a tie-down station pair in each full
        // block, 15.20 m and 39.505 m from its start joint (24.305 m apart), each station with a front and a rear block.
        var sb = Chain(0, 0, 0, [54.60, 54.60, 56.00, 54.60, 32.00], 1);
        var si = new List<Item>();
        long id = 100;
        for (var b = 0; b < 4; b++)
            foreach (var u in new[] { 15.20, 39.505 })
                foreach (var v in new[] { 0.0, 30.0 })
                {
                    var (x, y) = sb[b].World(u, v);
                    si.Add(new Item(++id, "Floors|TIE", "TD 1450", x, y, sb[b].Top - 0.45, sb[b].Angle));
                }
        var sp = si.Select(i => Locate(sb, i)!).ToList();
        var rule = Learn(sb, sp);
        check("model copy (bug 209): the finished part's rule is read from its blocks: from the start joint, 15.10 m kept from joints",
            !rule.FromEnd && Math.Abs(rule.Clearance - 15.095) < 1e-6 && Math.Abs(rule.Usual - 54.60) < 1e-9, rule.Text);

        // The other berth: its own block lengths, the last block turned 5 degrees (the quay bends), stations at 25.69 m
        // pairs in blocks 2-4 and none in the first; its blocks come in any order and either way round.
        var tb0 = Chain(-400, 20, 0, [51.80, 54.60, 54.61, 54.60, 32.47], 50, turnLast: 5 * Math.PI / 180);
        var ti = new List<Item>();
        for (var b = 1; b < 4; b++)
            foreach (var u in new[] { 15.20, 15.20 + 25.69 })
                foreach (var v in new[] { 0.0, 30.0 })
                {
                    var (x, y) = tb0[b].World(u, v);
                    ti.Add(new Item(++id, "Floors|TIE", "TD 1450", x, y, tb0[b].Top - 0.45, tb0[b].Angle));
                }
        var shuffled = new List<Block> { Flip(tb0[3]), tb0[0], tb0[4], Flip(tb0[1]), tb0[2] };
        var (tb, _) = Order(shuffled, Order(sb).Way);
        check("model copy (bug 209): blocks come in order along the part, all pointing the same way",
            tb.Select(b => b.Id).SequenceEqual(tb0.Select(b => b.Id)) && tb.Zip(tb0, (a, b) => Math.Abs(a.X0 - b.X0) < 1e-6 && Math.Abs(a.Y0 - b.Y0) < 1e-6).All(x => x),
            string.Join(",", tb.Select(b => b.Id)));

        var (wants, cannot) = ByBlocks(sb, sp, tb, rule);
        var steps = Against(wants, ti, 2.0);
        var stations = wants.Select(w => Math.Round(w.X, 1) + "/" + w.Block).Distinct().Count();
        check("model copy (bug 209): tie-downs follow the other berth's own blocks: 8 stations, the first block gets its pair, the short block none",
            stations == 8 && cannot.Count == 0 && wants.All(w => w.Block < 4) && wants.Count(w => w.Block == 0) == 4, $"{stations} stations, {Count(steps)}; {string.Join(" | ", cannot)}");
        check("model copy (bug 209): what is right is kept, what is 1.385 m off is moved, what is missing is added, nothing twice",
            steps.Count(s => s.Act == Act.Keep) == 6 && steps.Count(s => s.Act == Act.Move) == 6 && steps.Count(s => s.Act == Act.Add) == 4
            && steps.Count(s => s.Act == Act.Extra) == 0 && steps.Where(s => s.Act == Act.Move).All(s => Math.Abs(s.Off - 1.385) < 1e-3),
            Count(steps));
        var turned = wants.Where(w => w.Block == 3).ToList();
        var pitch = Math.Sqrt(Math.Pow(turned[2].X - turned[0].X, 2) + Math.Pow(turned[2].Y - turned[0].Y, 2));
        check("model copy (bug 209): the 24.305 m pitch is kept along each block's own direction",
            Math.Abs(pitch - 24.305) < 1e-6 && Math.Abs(turned[0].Angle - tb[3].Angle) < 1e-9, $"{pitch:0.000} m");

        // Done once, the same check finds everything right: a second run changes nothing.
        var after = ti.Select(i => i).ToList();
        foreach (var s in steps)
        {
            if (s.Act == Act.Move) { after.RemoveAll(x => x.Id == s.Target!.Id); after.Add(s.Target! with { X = s.Want!.X, Y = s.Want.Y, Top = s.Want.Top, Angle = s.Want.Angle }); }
            if (s.Act == Act.Add) after.Add(new Item(++id, s.Want!.From.Category, s.Want.From.Type, s.Want.X, s.Want.Y, s.Want.Top, s.Want.Angle));
        }
        var again = Against(ByBlocks(sb, sp, tb, rule).Wants, after, 2.0);
        check("model copy (bug 209): after the run the comparison finds all 16 alike and nothing to do", again.All(s => s.Act == Act.Keep) && again.Count == 16, Count(again));

        // A block too short for the pattern from its start: the item that would come nearer a joint is listed, not placed.
        var tight = Chain(0, 0, 0, [44.0], 9);
        var (tw, tc) = ByBlocks(sb, sp, tight, rule, minClearance: 5.0);
        check("model copy (bug 209): an item the rule would put nearer a joint than the finished part keeps is listed, not guessed",
            tw.Count == 2 && tc.Count == 2 && tc[0].Contains("from a joint"), string.Join(" | ", tc));

        // Set from the end joint where the finished blocks keep the end distance the same.
        var eb = Chain(0, 0, 0, [50, 56, 53], 70);
        var ep = new List<Placed>();
        for (var b = 0; b < 3; b++) { var (x, y) = eb[b].World(eb[b].Length - 12, 0); ep.Add(Locate(eb, new Item(++id, "c", "t", x, y, 0, 0))!); }
        check("model copy (bug 209): a pattern kept from the end joint is set from the end", Learn(eb, ep).FromEnd, Learn(eb, ep).Text);

        // Fenders every 6 m from 3 m after the start and at least 5 m before the end: the count follows the length.
        var fb = Chain(0, 0, 0, [100, 100], 80);
        var fp = new List<Placed>();
        for (var c = 3.0; c <= 195.0001; c += 6) { var b = c < 100 ? 0 : 1; var (x, y) = fb[b].World(c - b * 100, -1); fp.Add(Locate(fb, new Item(++id, "f", "F1", x, y, 0, 0))!); }
        var (fw, fc, ft) = ByPitch(fb, fp, Chain(0, 50, 0, [80, 70], 90));
        check("model copy (bug 209): a steady pitch keeps its spacing and end distances, and the count follows the length",
            fw.Count == 24 && fc.Count == 0, $"{fw.Count}: {ft}");

        // Piles: only corrected (height against the block, type), nothing added.
        var pb = Chain(0, 0, 0, [54.6], 95);
        var piles = new List<Placed> { Locate(pb, new Item(++id, "p", "P DS03", 10, 2, pb[0].Top - 1.6, 0))!, Locate(pb, new Item(++id, "p", "P DS03", 30, 2, pb[0].Top - 1.6, 0))! };
        var tp = Chain(500, 0, 0, [54.6], 99);
        var theirs = new List<Placed> { Locate(tp, new Item(++id, "p", "P DS04", 510.1, 2, tp[0].Top - 1.2, 0))!, Locate(tp, new Item(++id, "p", "P DS03", 530, 2, tp[0].Top - 1.6, 0))! };
        var adj = Adjust(pb, piles, tp, theirs, Learn(pb, piles), 1.0);
        check("model copy (bug 209): adjust corrects height and type by place and adds nothing",
            adj.Count == 2 && adj[0].Act == Act.Move && Math.Abs(adj[0].Want!.Top - (tp[0].Top - 1.6)) < 1e-9 && adj[1].Act == Act.Keep, string.Join(" | ", adj.Select(a => a.Why)));

        check("model copy (bug 209): part values read alike as numbers or words", PartKey("03") == "3" && PartKey("Berth 3") == "3" && PartKey("Zone A") == "ZONE A", "");
    }

    private static List<Block> Chain(double x, double y, double angle, double[] lengths, long firstId, double turnLast = 0)
    {
        var list = new List<Block>();
        for (var i = 0; i < lengths.Length; i++)
        {
            var a = angle + (i == lengths.Length - 1 ? turnLast : 0);
            list.Add(new Block(firstId + i, x, y, a, lengths[i], 4.5, 5.0));
            x += Math.Cos(a) * (lengths[i] + 0.03); y += Math.Sin(a) * (lengths[i] + 0.03);
        }
        return list;
    }

    private static Block Flip(Block b)
    {
        var (ex, ey) = b.World(b.Length, 0);
        return b with { X0 = ex, Y0 = ey, Angle = Rigid2.Normalize(b.Angle + Math.PI) };
    }
}
