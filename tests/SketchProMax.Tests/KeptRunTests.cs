using System.Text.Json;
using SketchProMax.Tools;

/// <summary>Kept code runs from its id with a few replacements, not typed out again (KeptRun, bug 170). No Revit here.</summary>
internal static class KeptRunTests
{
    private const string Kept =
        "var B = new HashSet<string>{\"7\",\"8\",\"9\",\"10\",\"11\"};\n" +
        "var decks = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Floors).WhereElementIsNotElementType()\n" +
        "  .Where(f => B.Contains(f.LookupParameter(\"Berth Number\")?.AsString() ?? \"\")).ToList();\n" +
        "double front = 3350 / 304.8, rear = 3550 / 304.8;\nreturn decks.Count;";

    private static (string, string, bool)? Lookup(string id) => id == "c7fa45fc" ? (Kept, "B7-11 decks: top falls to the front beam", true) : null;

    private static string? Step(string id) => id == "abc123#2"
        ? JsonSerializer.Serialize(new { description = "B7-11 decks slope", code = Kept, own_transactions = false })
        : id == "abc123#3" ? JsonSerializer.Serialize(new { view_id = 5, name = "x" }) : null;

    private static JsonElement J(string json) { using var d = JsonDocument.Parse(json); return d.RootElement.Clone(); }

    public static void Run(Action<string, bool, string> check)
    {
        var replace = J("[{\"old\":\"\\\"7\\\",\\\"8\\\",\\\"9\\\",\\\"10\\\",\\\"11\\\"\",\"new\":\"\\\"4\\\",\\\"5\\\",\\\"6\\\"\"}]");
        var (run, error) = KeptRun.Expand("c7fa45fc", replace, "B4-6 decks: top falls to the front beam", Lookup, Step);
        check("kept run: the kept code with only the berths changed, its own_transactions kept, the new description",
            run is not null && error is null && run.Code.Contains("{\"4\",\"5\",\"6\"}") && !run.Code.Contains("\"11\"") && run.Code.Contains("3550 / 304.8")
            && run.OwnTransactions == true && run.Description.StartsWith("B4-6") && run.Replaced == 1, error ?? "");

        var (asIs, _) = KeptRun.Expand("c7fa45fc", null, null, Lookup, Step);
        check("kept run: no replace runs it as it is, with its kept description", asIs is not null && asIs.Code == Kept && asIs.Description.StartsWith("B7-11"), "");

        var (none, missing) = KeptRun.Expand("c7fa45fc", J("{\"BuiltInCategory.OST_Walls\":\"x\"}"), null, Lookup, Step);
        check("kept run: an old text that isn't in the code runs nothing and says to read the code first",
            none is null && missing is not null && missing.Contains("OST_Walls") && missing.Contains("worked_code action=get id=c7fa45fc"), missing ?? "");

        var (step, _) = KeptRun.Expand("abc123#2", J("{\"3550\":\"3600\"}"), null, Lookup, Step);
        check("kept run: a code step of a job done before runs from key#N", step is not null && step.Code.Contains("3600 / 304.8") && step.OwnTransactions == false, "");

        var (notCode, why) = KeptRun.Expand("abc123#3", null, null, Lookup, Step);
        check("kept run: a step that isn't a code call says so", notCode is null && why is not null && why.Contains("not a code call"), why ?? "");

        var (unknown, unknownWhy) = KeptRun.Expand("zzz", null, null, Lookup, Step);
        check("kept run: an unknown id runs nothing", unknown is null && unknownWhy is not null && unknownWhy.Contains("No kept code"), "");

        var (_, badPairs) = KeptRun.Expand("c7fa45fc", J("[{\"new\":\"x\"}]"), null, Lookup, Step);
        check("kept run: a replace pair with no old text is refused", badPairs is not null && badPairs.Contains("replace"), badPairs ?? "");

        var sent = new Dictionary<string, JsonElement> { ["from"] = J("\"c7fa45fc\""), ["replace"] = J("\"[{\\\"old\\\":\\\"3350\\\",\\\"new\\\":\\\"3300\\\"}]\""), ["description"] = J("\"B4-6 decks\"") };
        var args = KeptRun.Arguments("run_revit_code", sent, out var argError, Lookup, Step);
        check("kept run: the call's arguments get code in place of from/replace (replace sent as JSON text works too)",
            argError is null && args is not null && !args.ContainsKey("from") && !args.ContainsKey("replace") && args["code"].GetString()!.Contains("3300 / 304.8")
            && args["description"].GetString() == "B4-6 decks" && args["own_transactions"].GetBoolean(), argError ?? "");

        var written = new Dictionary<string, JsonElement> { ["from"] = J("\"c7fa45fc\""), ["code"] = J("\"return 1;\""), ["description"] = J("\"x\"") };
        check("kept run: code written out wins over from, and other tools are left alone",
            ReferenceEquals(KeptRun.Arguments("run_revit_code", written, out _, Lookup, Step), written)
            && ReferenceEquals(KeptRun.Arguments("tag_elements_in_view", sent, out _, Lookup, Step), sent), "");

        // Berth to berth (bug 172): the earlier berths' code steps come as ready calls with the berths swapped.
        check("berths: read from a job title in its usual forms",
            string.Join(",", JobRecipes.BerthsOf("B4-6 structure to 7-14 pattern")!) == "4,5,6"
            && string.Join(",", JobRecipes.BerthsOf("B7-11 decks: top falls to front beam")!) == "7,8,9,10,11"
            && string.Join(",", JobRecipes.BerthsOf("Berths 9 and 10 pile heads")!) == "9,10"
            && string.Join(",", JobRecipes.BerthsOf("B9&10 tidy voids")!) == "9,10"
            && string.Join(",", JobRecipes.BerthsOf("Berth 2 issue_check fixes")!) == "2"
            && JobRecipes.BerthsOf("Working plan clouds review") is null, "");
        var swapped = JobRecipes.SwapBerths(Kept, new SortedSet<int> { 7, 8, 9, 10, 11 }, new SortedSet<int> { 4, 5, 6 });
        check("berths: the code's set of the earlier berths becomes the new berths, and nothing else",
            swapped.Count == 1 && swapped[0].Old == "{\"7\",\"8\",\"9\",\"10\",\"11\"}" && swapped[0].New == "{\"4\",\"5\",\"6\"}"
            && JobRecipes.SwapBerths(Kept, new SortedSet<int> { 1, 2 }, new SortedSet<int> { 3 }).Count == 0, string.Join(" ", swapped));
        var recipe = new JobRecipes.Recipe { Key = "k9", Title = "B7-11 decks slope", Task = "Slope the decks.", Ended = new DateTime(2026, 10, 30), Passed = true };
        var steps = new List<JobRecipes.Step>
        {
            new("run_revit_query_code", "Read the decks", JsonSerializer.Serialize(new { description = "Read the decks", code = Kept })),
            new("tag_elements_in_view", "Tag", "{\"view_id\":5}"),
        };
        var ready = JobRecipes.Hint(recipe, steps, "B4-6 decks slope", "Slope the Berth 4-6 decks.");
        check("berths: a job for other berths gets each code step of the earlier job as a ready call with the berths swapped",
            ready.Contains("ready for berths 4,5,6: run_revit_query_code from=\"k9#1\" replace=[{\"old\":\"{\\\"7\\\",\\\"8\\\",\\\"9\\\",\\\"10\\\",\\\"11\\\"}\",\"new\":\"{\\\"4\\\",\\\"5\\\",\\\"6\\\"}\"}]")
            && !ready.Contains("k9#2\" replace") && ready.Contains("send it as it is"), ready);
        check("berths: the same berths, or no new title, give no ready lines",
            !JobRecipes.Hint(recipe, steps, "B7-11 decks slope again", "").Contains("ready for") && !JobRecipes.Hint(recipe, steps).Contains("ready for"), "");

        var jobs = File.ReadAllText(Path.Combine(BuildOnTests.Root(), "src/SketchProMax/Bridge/Jobs.cs"));
        var server = File.ReadAllText(Path.Combine(BuildOnTests.Root(), "src/SketchProMax/Bridge/BridgeServer.cs"));
        check("wait_for_job (bug 172): with no job named it waits for the caller's own call, and says when that result was given already",
            jobs.Contains("public static Job? FindFor(string? owner)") && jobs.Contains("nothing of yours is running")
            && server.Contains("job.Owner = fromChat ? jobKey : null;") && server.Contains("WaitForJobTool.AnswerAsync(new ToolArgs(args), ct, fromChat ? jobKey : null)")
            && server.Contains("job.Delivered = true;"), "");

        check("kept run: the how-to line names the id and from/replace", KeptRun.HowTo("c7fa45fc").Contains("from=\"c7fa45fc\"") && KeptRun.HowTo("x").Contains("replace="), "");

        // Code that worked gets an id of its exact text, to run again for the next berth, view or sheet (bug 178).
        var folder = Path.Combine(Path.GetTempPath(), "spm-ran-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        try
        {
            var now = new DateTime(2026, 12, 30, 12, 3, 0, DateTimeKind.Utc);
            var id = KeptRun.Ran.Note(folder, Kept, "B7-11 decks: top falls to the front beam", true, now);
            var again = KeptRun.Ran.Note(folder, Kept, "same code, other words", false, now);
            var other = KeptRun.Ran.Note(folder, Kept.Replace("3350", "3351"), "x", false, now);
            check("ran (bug 178): code that worked gets a short id of its exact text (r and 7 hex digits), the same id each time, another for other text; short code none",
                id is { Length: 8 } && id[0] == 'r' && again == id && other is not null && other != id && KeptRun.Ran.Note(folder, "return 1;", "tiny", false, now) is null, id + " " + other);
            var found = KeptRun.Ran.Find(folder, id!);
            check("ran (bug 178): its id gives back exactly that code with its description and own_transactions; a library id or an unknown one gives nothing here",
                found is { } f && f.Code == Kept && f.Description.StartsWith("B7-11") && f.OwnTransactions && KeptRun.Ran.Find(folder, "c7fa45fc") is null && KeptRun.Ran.Find(folder, "r0000000") is null, "");
            (string, string, bool)? Both(string x) => KeptRun.Ran.Find(folder, x) ?? Lookup(x);
            var (next, err) = KeptRun.Expand(id!, replace, "B4-6 decks: top falls to the front beam", Both, Step);
            check("ran (bug 178): from=<ran id> with replace runs that code with only what differs changed",
                next is not null && err is null && next.Code.Contains("{\"4\",\"5\",\"6\"}") && next.Code.Contains("3550 / 304.8") && next.OwnTransactions == true, err ?? "");
            var line = KeptRun.Ran.Line(id!);
            check("ran (bug 178): the line after a result names the id, from= and replace, for another berth, view or sheet",
                line.StartsWith("Ran as " + id) && line.Contains("from=\"" + id + "\"") && line.Contains("replace=") && line.Contains("another berth"), line);
            var code = File.ReadAllText(Path.Combine(BuildOnTests.Root(), "src/SketchProMax/Tools/CodeTools.cs"));
            var kept = File.ReadAllText(Path.Combine(BuildOnTests.Root(), "src/SketchProMax/Tools/KeptRun.cs"));
            check("ran (bug 178): a code call that worked ends with its ran id, and from= looks there first",
                code.Contains("KeptRun.Ran.Note(KeptRun.Ran.Folder, code, description") && kept.Contains("if (Ran.Find(Ran.Folder, id) is { } ran) return ran;"), "");
        }
        finally { try { Directory.Delete(folder, true); } catch (Exception) { } }

        // sheet_readback picks a berth's sheets with no code (bug 178).
        var noNumbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var two = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "02-SC-101" };
        check("sheet readback (bug 178): sheets by number, by number start (with a name filter), or by name; fields by name in any case, all when none asked",
            SheetPick.Matches("02-SC-101", "PILES PLAN", two, null, null) && !SheetPick.Matches("02-SC-102", "PILES PLAN", two, null, null)
            && SheetPick.Matches("02-SC-301", "SECTIONS", noNumbers, "02-sc-", null) && !SheetPick.Matches("03-SC-301", "SECTIONS", noNumbers, "02-SC-", null)
            && !SheetPick.Matches("02-SC-301", "SECTIONS", noNumbers, "02-SC-", "PLAN") && SheetPick.Matches("01-SC-100", "KEY PLAN", noNumbers, null, "key")
            && SheetPick.Wanted("Issue Date", ["issue date"]) && !SheetPick.Wanted("Drawn By", ["issue date"]) && SheetPick.Wanted("Drawn By", []), "");
        var registry = File.ReadAllText(Path.Combine(BuildOnTests.Root(), "src/SketchProMax/Tools/ToolRegistry.cs"));
        var self = File.ReadAllText(Path.Combine(BuildOnTests.Root(), "src/SketchProMax/Tools/SelfTest.cs"));
        var targets = File.ReadAllText(Path.Combine(BuildOnTests.Root(), "src/SketchProMax/Bridge/RevitTargets.cs"));
        check("sheet readback (bug 178): the tool is listed, has a self-test case, and a job's first query code is pointed to it",
            registry.Contains("new SheetReadbackTool(),") && self.Contains("new(\"sheet_readback\"") && targets.Contains("and sheet_readback"), "");
    }
}
