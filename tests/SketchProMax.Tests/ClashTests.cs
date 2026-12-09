using SketchProMax.Tools;
using static SketchProMax.Tools.ClashMath;

/// <summary>
/// find_clashes without Revit (Tools/ClashMath): category groups, every run its own file names (bug 146), BCF parts that
/// hold every clash, the by-design pairs (pile in its own casing, through blinding, head in the slab, dredge floors),
/// the opening check for services, and the workbook. Made-up names only.
/// </summary>
internal static class ClashTests
{
    public static void Run(Action<string, bool, string> check)
    {
        check("clashes: groups open up, nothing given is all", Expand(["structure", "Pipes", "Ducts"]).SequenceEqual(Structure.Concat(Pipes).Append("Ducts"))
            && Expand([]).SequenceEqual([All]) && Expand(["Floors", "all"]).SequenceEqual([All]) && Expand(["Floors", "floors"]).Count == 1, string.Join("|", Expand(["structure", "Pipes"])));

        // Bug 146: a second run in the same minute wrote the first one's file name.
        var taken = new HashSet<string>();
        var when = new DateTime(2026, 1, 2, 9, 15, 30);
        var first = UniqueFile("C:\\out", Stem("Sample model", "Check 2", when), ".csv", taken.Contains); taken.Add(first);
        var second = UniqueFile("C:\\out", Stem("Sample model", "Check 2", when), ".csv", taken.Contains); taken.Add(second);
        var third = UniqueFile("C:\\out", Stem("Sample model", "Check 2", when), ".csv", taken.Contains);
        check("clashes: a run never takes another run's file name (bug 146)", first != second && second != third && second.EndsWith(" (2).csv") && third.EndsWith(" (3).csv"), second);
        check("clashes: file names carry the check and the second", Stem("Sample: model", "EL / TL", when) == "Sample- model - Clashes EL - TL 2026-01-02 091530", Stem("Sample: model", "EL / TL", when));

        var parts = Parts(1201, 500);
        check("clashes: BCF parts hold every clash", parts.Count == 3 && parts.Sum(p => p.Count) == 1201 && parts[2] == (1000, 201) && Parts(0, 500).Count == 0, string.Join("|", parts));

        Side S(string cat, string fam, string type, long typeId, string mark, double size, double z0, double z1, double at = 0) =>
            new(cat, fam, type, typeId, mark, "model", at - size / 2, at - size / 2, at + size / 2, at + size / 2, z0, z1);
        var rules = ByDesignRules.ToList();
        // A round concrete column inside a steel "Pipe-Column" casing, as piles are often placed: no "pile" in the names.
        var pile = S("Structural Columns", "Concrete Round", "1200mm", 1, "A-1", 1.2, -30, 0.1);
        var casing = S("Structural Columns", "Pipe-Column", "Tube 1212", 2, "A-1", 1.212, -12, 0);
        check("clashes: a pile in its own casing is by design", ByDesign(pile, casing, rules, 0.005) == PileCasing && ByDesign(casing, pile, rules, 0.005) == PileCasing, "");
        check("clashes: a pile in another pile's casing still clashes", ByDesign(pile, casing with { PairMark = "B-2", Family = "Steel Tube" }, rules, 0.005) is null
            && ByDesign(pile, pile with { }, rules, 0.005) is null, "");
        // Bug 147: a real casing is short (4 m tall, 1.6 m wide), so it was not taken for a pile and the pair was reported.
        var shortCasing = S("Structural Columns", "Pipe-Column", "Tube 1626", 8, "A-1", 1.637, 1.84, 5.84);
        var bigPile = S("Structural Columns", "Concrete Round", "1590mm", 9, "A-1", 1.621, -16.9, 5.9);
        var deckAbove = S("Floors", "Floor", "Deck 2000", 4, "", 20, 5.8, 7.8);
        check("clashes: a pile in its own short casing is by design, and the casing head in the deck too (bug 147)",
            ByDesign(bigPile, shortCasing, rules, 0.01) == PileCasing && ByDesign(shortCasing, bigPile, rules, 0.01) == PileCasing
            && ByDesign(shortCasing, deckAbove, rules, 0.005, 0.1) == PileEmbed
            && ByDesign(bigPile, shortCasing with { PairMark = "B-2", Family = "Steel Tube", Type = "T" }, rules, 0.01) is null, "");
        var blinding = S("Floors", "Floor", "Blinding 75", 3, "", 20, -0.075, 0);
        check("clashes: a pile through blinding is by design", ByDesign(pile, blinding, rules, 0.005) == PileBlinding && ByDesign(blinding, casing, rules, 0.005) == PileBlinding, "");
        var deck = S("Floors", "Floor", "Deck 2000", 4, "", 20, 0, 2);
        check("clashes: a pile head 100 mm into the deck is by design, one through it is not",
            ByDesign(pile, deck, rules, 0.005, 0.15) == PileEmbed && ByDesign(pile with { Z1 = 1.5 }, deck, rules, 0.005, 0.15) is null && ByDesign(pile, deck, rules, 0.005, 0) is null, "");
        var dredge = S("Floors", "Floor", "NEW DREDGING", 5, "", 50, -15, -14);
        check("clashes: a dredge level floor is not concrete", ByDesign(pile, dredge, rules, 0.005) == DredgeLevel, "");
        check("clashes: no rules, no by-design pairs", ByDesign(pile, casing, [], 0.005) is null && ByDesign(pile, blinding, [], 0.005) is null, "");
        check("clashes: a pile cap or a short column is not a pile", !IsPile(S("Structural Foundations", "Pile Cap", "2x2", 6, "", 2, -2, 0))
            && !IsPile(S("Structural Columns", "Concrete Square", "400", 7, "", 0.4, 0, 1)), "");

        check("clashes: a service through a slab counts only without an opening",
            OpeningResult(0, 0, 0.2, 0.05) == NoOpening && OpeningResult(0, 1, 0.2, 0.05) == VoidNotCutting
            && OpeningResult(1, 0, 0.2, 0.05) == OutsideOpening && OpeningResult(1, 0, 0.02, 0.05) == TightOpening, "");

        var item = new Item("Floors", "Floor: Deck 2000", "S1", "Deck", "3", "this model", 11);
        var pipe = new Item("Pipes", "Pipe Types: Default", "", "Deck", "", "Sample EL link", 22);
        var check1 = new Check("Structure", "this model (structure) against itself", [new Row("hard", item, item with { Id = 12 }, 120, 1, 2, 3)],
            [new Row("hard", item, item with { Category = "Structural Columns", Id = 13 }, 100, 1, 2, 3, PileEmbed)], "");
        var check2 = new Check("Services", "Sample EL link (all categories) against this model (structure)",
            [new Row("hard", pipe, item, 150, 1, 2, 3, "", NoOpening), new Row("hard", pipe, item with { Id = 14 }, 120, 1, 2, 3, "", NoOpening),
             new Row("hard", pipe with { Id = 23 }, item, 150, 1, 2, 3, "", OutsideOpening)], [], "");
        var book = Workbook([check1, check2], "Berth Number", "mm", "Sample");
        check("clashes: one sheet, a row per clash, a pipe through two slabs is one row",
            book.Count == 1 && book[0].Rows.Count == 3 && book[0].Columns.Contains("Berth Number") && book[0].Columns.Contains("Check") && book[0].Columns.Contains("Problem"),
            string.Join("|", book[0].Columns) + " rows " + book[0].Rows.Count);
        var pipeRow = book[0].Rows.First(r => (string)r.Cells[2]! == "No opening in the floor");
        check("clashes: the row lists every slab and the deepest overlap", ((string)pipeRow.Cells[4]!).Contains("id 11") && ((string)pipeRow.Cells[4]!).Contains("id 14")
            && ((string)pipeRow.Cells[3]!).Contains("in Sample EL link") && Convert.ToDouble(pipeRow.Cells[7]) == 150, string.Join("|", pipeRow.Cells));
        check("clashes: one check has no Check column", !Workbook([check1], "", "mm", "Sample")[0].Columns.Contains("Check"), "");
        using var ms = new MemoryStream();
        OfficeXlsx.Write(ms, "Sample", book, when);
        check("clashes: the workbook writes", ms.Length > 1000, ms.Length.ToString());
        check("clashes: the CSV keeps every column", Csv(check2, "Berth Number").Split('\n')[0].Contains("Berth Number A") && Csv(check2, "").Contains(NoOpening), "");
    }
}
