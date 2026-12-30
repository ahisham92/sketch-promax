using SketchProMax.Chat;
using SketchProMax.Tools;

/// <summary>
/// Bugs 154-156 (30 Dec 2026, the owner: "repetition of mistakes ... we're not building on things already asked before"):
/// jobs may ask and message their teammates; a new job finds the same model's earlier jobs (not another model's with the
/// same everyday words); a new chat's brief, jobs and checks start from what the model's earlier chats and done jobs
/// settled; a submission follows the built-in formats. Made-up names only. No Revit here.
/// </summary>
internal static class BuildOnEarlierTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var src = Root();
        string Read(string path) => File.ReadAllText(Path.Combine(src, path));

        // Bug 154: a job couldn't reach a teammate ("I have no way to reach other jobs") though its prompt said to ask one.
        var cli = Read("src/SketchProMax/Chat/ClaudeCli.cs");
        check("teamwork (bug 154): a job's Claude Code keeps chat_jobs (the connector lets a job only list, ask and message), only old transcripts are denied",
            cli.Contains("internal const string JobDenied = TranscriptRule;") && cli.Contains("\"--disallowedTools\", JobDenied,")
            && !cli.Contains("TranscriptRule, $\"mcp__{ServerName}__{SketchProMax.Tools.ChatJobsTool.ToolName}\"")
            && Read("src/SketchProMax/Tools/ChatJobsTool.cs").Contains("if (action is not (\"ask\" or \"message\"))"), "");

        // Bug 155: the 30 Dec jobs got another model's jobs that shared everyday words.
        var now = new DateTime(2026, 12, 30);
        const string mine = @"\\server\Projects\Harbour\Models\HB-STR.rvt";
        const string other = @"\\server\Projects\Bay\Models\BY-STR.rvt";
        var recipes = new List<JobRecipes.Recipe>
        {
            new() { Key = "a1", Title = "Elevation tags + approach & slab rebar", Task = "Tag the elevations of berth 3 slabs and the approach slab rebar on the sheets.", Model = other, Ended = now.AddDays(-3), Steps = 9, Passed = true },
            new() { Key = "a2", Title = "WE openings to sleeve table", Task = "Size the WE pipe openings and sleeves of berth 9 to the sleeve table.", Model = mine, Ended = now.AddDays(-60), Steps = 6 },
            new() { Key = "a3", Title = "TL sleeves + EL clouds: berth 2", Task = "Add the TL sleeves where the linked TL ducts cross the slabs of berth 2.", Model = other, Ended = now.AddDays(-5), Steps = 5 },
            new() { Key = "a4", Title = "Check: WE pipes and sleeves", Task = "Check the work of job 3 (WE pipes and sleeves) against what it was asked to do.", Model = mine, Ended = now.AddDays(-1), Steps = 3 },
            new() { Key = "a5", Title = "Sheet list for the issue", Task = "Make the drawing list of the issue sheets with revision dates.", Model = mine, Ended = now.AddDays(-2), Steps = 4 },
        };
        var best = JobRecipes.Best(recipes, "B4-6 WE pipes and sleeves", "Add the WE items for Berths 4, 5 and 6 from the linked WE model the same way as was done for Berths 7-14.", null, 3, mine, JobRecipes.Listed);
        check("done before (bug 155): a job finds the same model's earlier job of its kind first, by the words that matter, never a check",
            best.Count >= 1 && best[0].Recipe.Key == "a2" && best.All(b => b.Recipe.Key is not ("a4" or "a1" or "a5")), string.Join(", ", best.Select(b => $"{b.Recipe.Key} {b.Score:0.00}")));
        var noModel = JobRecipes.Best(recipes, "B4-6 WE pipes and sleeves", "Add the WE items for Berths 4, 5 and 6 from the linked WE model.", null, 3, null, JobRecipes.Listed);
        check("done before (bug 155): another model's job of the same kind is still found, after the same model's",
            noModel.Any(b => b.Recipe.Key == "a3") && best.Any(b => b.Recipe.Key == "a3") && best.FindIndex(b => b.Recipe.Key == "a3") > best.FindIndex(b => b.Recipe.Key == "a2"),
            string.Join(", ", noModel.Select(b => $"{b.Recipe.Key} {b.Score:0.00}")));
        check("done before (bug 155): a model's project is its file name without the user or detached part",
            JobRecipes.Project(@"\\server\x\HB-STR_detached.rvt") == "hb-str" && JobRecipes.Project("C:/a/HB-STR_jane.doe.rvt") == "hb-str" && JobRecipes.Project(mine) == "hb-str", JobRecipes.Project(@"\\server\x\HB-STR_detached.rvt"));
        var earlier = JobRecipes.Earlier(best.Select(b => b.Recipe), mine);
        check("done before (bug 155): the hint names the earlier jobs like this one with their date and model, and says to build on them",
            earlier.Contains("\"WE openings to sleeve table\"") && earlier.Contains("this model") && earlier.Contains("BY-STR") && earlier.Contains("build on them"), earlier);
        var old = new List<JobRecipes.Recipe> { new() { Key = "j1" }, new() { Key = "j2", Model = other }, new() { Key = "j3" } };
        var filled = JobRecipes.FillModels(old, new Dictionary<string, string> { ["j1"] = mine, ["j2"] = mine });
        check("done before (bug 155): done jobs kept before their model was get it from their chat once, and a known model stays",
            filled == 1 && old[0].Model == mine && old[1].Model == other && old[2].Model == "", filled.ToString());
        var recipesCs = Read("src/SketchProMax/Tools/JobRecipes.cs");
        check("done before (bug 155): a finished job and the backfill keep the chat's model, and each start fills the older ones once",
            recipesCs.Contains("job.Ended > DateTime.MinValue ? job.Ended : job.Created, conv.Key);") && recipesCs.Contains("try { FillModelsOnce(); } catch (Exception) { }"), "");

        // Bug 156: the new chat's brief asked where the sheets are, settled in the model's earlier chat, and re-studied 7-14.
        var done = JobRecipes.DoneOn(recipes, mine);
        check("earlier work (bug 156): the jobs done on this model are listed newest first, without checks or other models' jobs",
            done.Contains("Jobs already done on this model") && done.IndexOf("Sheet list for the issue", StringComparison.Ordinal) < done.IndexOf("WE openings to sleeve table", StringComparison.Ordinal)
            && !done.Contains("Check:") && !done.Contains("TL sleeves + EL clouds") && JobRecipes.DoneOn(recipes, @"C:\none.rvt") == "", done);
        const string settled = "What earlier chats about this model remembered (newest first):\n- Sheets are made in the HB-STR_100 model.";
        var plan = PromptBriefs.PlanMessage("prepare the submission for berths 4 to 6", [], [], "", "", false, ChatRecall.Join(settled, done));
        check("earlier work (bug 156): a new chat's brief is planned with what the model's earlier chats settled and its done jobs",
            plan.Contains("HB-STR_100") && plan.Contains("Jobs already done on this model") && plan.IndexOf("HB-STR_100", StringComparison.Ordinal) < plan.IndexOf("Make the brief", StringComparison.Ordinal), plan);
        check("earlier work (bug 156): the planner never asks what earlier chats answer, and a submission follows submission_format and match_drawing_format",
            PromptBriefs.PlannerInstructions.Contains("never ask what they already answer") && PromptBriefs.PlannerInstructions.Contains("submission_format (action=show, berth)")
            && PromptBriefs.PlannerInstructions.Contains("match_drawing_format") && PromptBriefs.PlannerInstructions.Contains("never ask what a submission includes"), "");
        var rules = JobReview.RulesForJob("", settled);
        check("earlier work (bug 156): a new chat's job starts with what the model's earlier chats agreed, even before this chat has a summary",
            rules.Contains("HB-STR_100") && JobReview.RulesForJob("", "") == "" && JobReview.RulesForJob("- Use 12 m bars.", settled).Contains("Use 12 m bars."), rules);
        var pane = Read("src/SketchProMax/Chat/ChatPane.Jobs.cs");
        check("earlier work (bug 156): jobs, their checks, the brief and the main chat all start from the model's earlier chats and done jobs",
            pane.Contains("JobReview.RulesForJob(_conv.Recall, ChatRecall.Earlier(_conv.Key, _conv.Id))") && pane.Contains("ChatRecall.Join(_conv.Recall, ChatRecall.Earlier(_conv.Key, _conv.Id))")
            && Read("src/SketchProMax/Chat/ChatPane.Brief.cs").Contains("ChatRecall.Earlier(key, id)") && cli.Contains("var block = ChatRecall.Earlier(key, ChatPane.CurrentChatId);")
            && cli.Contains("Build on what was done before (bug 156)") && cli.Contains("when submission_format (action=check) lists nothing"), "");
    }

    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "SketchProMax"))) dir = Path.GetDirectoryName(dir);
        return dir ?? ".";
    }
}
