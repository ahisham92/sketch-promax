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
        string Read(string path) => File.ReadAllText(Path.Combine(src, path)).Replace("\r\n", "\n");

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

        // Bug 163: the 30 Dec WE job never got the WE CAD the user had attached, searched the PC and asked for its path,
        // the chat passed that on, and the user's answer then waited on a new plan card.
        var t0 = new DateTime(2026, 12, 30, 9, 44, 0, DateTimeKind.Utc);
        var chat = new Conversation { Id = "c1", Key = mine };
        chat.Items.Add(new ChatItem { Kind = "user", Text = "Sheets are in another model; also add the WE pipes for 4 to 6 the same way", Files = [@"C:\Users\someone\Downloads\Berth 4 to 7.dwg"], Time = t0 });
        chat.Items.Add(new ChatItem { Kind = "assistant", Text = "Started 3 jobs", Files = [@"C:\x\not the user's.pdf"], Time = t0.AddMinutes(1) });
        chat.Items.Add(new ChatItem { Kind = "user", Text = "This is the WE CAD", Files = [@"C:\Users\someone\Downloads\Berth 4 to 7.dwg"], Time = t0.AddHours(1) });
        var sent = ChatRecall.SentFiles([chat]);
        check("files (bug 163): a job is told the files the user attached, once each, with what they came with, and never to ask for one",
            sent.Contains(@"C:\Users\someone\Downloads\Berth 4 to 7.dwg") && sent.Contains("This is the WE CAD") && !sent.Contains("not the user's")
            && sent.IndexOf("Berth 4 to 7.dwg", StringComparison.Ordinal) == sent.LastIndexOf("Berth 4 to 7.dwg", StringComparison.Ordinal)
            && sent.Contains("never ask for a file listed here") && ChatRecall.SentFiles([new Conversation()]) == "", sent);
        check("files (bug 163): new jobs and checks get the chat's files, and a new chat gets the files of the model's earlier chats",
            pane.Contains("if (ChatRecall.SentFiles([_conv]) is { Length: > 0 } sent) message = message with { Text = message.Text + \"\\n\\n\" + sent };")
            && Read("src/SketchProMax/Chat/ChatRecall.cs").Contains("SentFiles(chats.Where(c => c.Id != currentId), \"Files the user sent in this model's earlier chats\")"), "");
        check("files (bug 163): a job tries the next source instead of stopping at not found, the chat puts files in tasks and answers what it can, a check counts an excuse as not done",
            cli.Contains("never stop at \"not found\" (bug 163)") && cli.Contains("never \"what is the path\"") && cli.Contains("Every file the user attached goes in the task")
            && cli.Contains("answer the job yourself with\n          action=message") && Read("src/SketchProMax/Chat/JobChecks.cs").Contains("should have used (bug 163)"), "");
        var asked = new List<UserAsk> { new() { Number = 1, Text = "Which file is the WE CAD?", Asked = t0.AddMinutes(90) } };
        var at = t0.AddMinutes(95);
        check("files (bug 163): an answer to the chat's own open question runs at once, with no new plan card; new work is still briefed",
            PromptBriefs.AnswersOpenQuestions("This is the WE CAD yes follow for these items berths 7 to 14", asked, at)
            && !PromptBriefs.AnswersOpenQuestions("This is the WE CAD", asked, t0.AddHours(6))
            && !PromptBriefs.AnswersOpenQuestions("This is the WE CAD", [new() { Text = "x", Asked = t0.AddMinutes(90), Answer = "done" }], at)
            && !PromptBriefs.AnswersOpenQuestions(string.Join(" ", Enumerable.Repeat("word", 70)), asked, at)
            && Read("src/SketchProMax/Chat/ChatPane.Brief.cs").Contains("if (PromptBriefs.AnswersOpenQuestions(text, _conv.Questions, DateTime.UtcNow)) return false;"), "");

        // Bug 162: plan cards waited 40 and 90 minutes for a press while the user was away or Revit wasn't responding.
        var plain = new PromptBrief { Request = "r", Prompt = "Do it" };
        var withQ = new PromptBrief { Request = "r", Prompt = "Do it {q1}", Questions = [new() { Id = "q1", Text = "Which?", Options = ["a", "b"], Recommended = 1 }] };
        check("plan card (bug 162): a brief runs by itself after a minute (two with questions, with the picked answers); an old card reopened never does",
            PromptBriefs.AutoRunAt(t0, plain, t0) == t0.AddSeconds(60) && PromptBriefs.AutoRunAt(t0, withQ, t0) == t0.AddSeconds(120)
            && PromptBriefs.AutoRunAt(t0, plain, t0.AddMinutes(30)) == t0.AddSeconds(60) && PromptBriefs.AutoRunAt(t0, plain, t0.AddHours(13)) is null && PromptBriefs.AutoRunAt(t0, new PromptBrief(), t0) is null
            && PromptBriefs.CountdownLine(t0.AddSeconds(60), t0.AddSeconds(15), plain) == "Runs by itself in 45 s. Hold or Edit to keep it waiting."
            && PromptBriefs.CountdownLine(t0.AddSeconds(120), t0, withQ).Contains("with the picked answers") && PromptBriefs.CountdownLine(t0, t0.AddSeconds(5), plain) == "Running it now…", "");
        var briefCs = Read("src/SketchProMax/Chat/ChatPane.Brief.cs");
        check("plan card (bug 162): the card counts down, Hold or Edit stops it, and it waits for a busy chat instead of being lost",
            briefCs.Contains("PromptBriefs.AutoRunAt(item.Time, brief, DateTime.UtcNow)") && briefCs.Contains("Pill(\"Hold\"")
            && briefCs.Contains("if (_turn is not null || _setup != Setup.Ready || _stopped) return;") && briefCs.Contains("Choose(item, brief, BriefChoice.RunBrief, null, Render);")
            && cli.Contains("A question to the user holds only the part it is") && cli.Contains("follow the format instead of asking"), "");

        // Bug 165: two Revit windows (locals of one central) held one chat; the one that hadn't seen the newer messages could save over them.
        var a = new Conversation { Id = "c2", Key = mine };
        a.Items.Add(new ChatItem { Kind = "user", Text = "first", Time = t0 });
        a.Items.Add(new ChatItem { Kind = "assistant", Text = "answer here", Time = t0.AddMinutes(1) });
        var b = new Conversation { Id = "c2", Key = mine };
        b.Items.Add(new ChatItem { Kind = "user", Text = "first", Time = t0 });
        b.Items.Add(new ChatItem { Kind = "user", Text = "This is the WE CAD", Files = ["C:\\x\\we.dwg"], Time = t0.AddSeconds(30) });
        b.Questions.Add(new UserAsk { Number = 1, Text = "Which file?" });
        var merged = ChatStore.MergeNewer(a, b);
        check("two windows (bug 165): saving one window's copy of a chat keeps the messages and questions the other window saved, in time order, once each",
            merged == 2 && a.Items.Count == 3 && a.Items[1].Text == "This is the WE CAD" && a.Items[2].Text == "answer here" && a.Questions.Count == 1
            && ChatStore.MergeNewer(a, b) == 0 && a.Items.Count == 3, string.Join(" | ", a.Items.Select(x => x.Text)));
        var store = Read("src/SketchProMax/Chat/ChatStore.cs");
        check("two windows (bug 165): a chat file another window saved since this copy read it is merged before it is written, and before old messages are trimmed",
            store.Contains("File.GetLastWriteTimeUtc(conversation.File) > conversation.SavedStamp && Read(conversation.File) is { } theirs")
            && store.IndexOf("MergeNewer(conversation, theirs);", StringComparison.Ordinal) < store.IndexOf("if (conversation.Items.Count > MaxItems)", StringComparison.Ordinal)
            && store.Contains("conversation.SavedStamp = File.GetLastWriteTimeUtc(file);") && store.Contains("conv.SavedStamp = File.GetLastWriteTimeUtc(file);"), "");

        // Bug 167: answered or settled questions kept coming back (the other window still showed them; a message that settled them left them open).
        var mineQ = new Conversation { Id = "c3" };
        mineQ.Questions.Add(new UserAsk { Number = 1, Text = "Chamber tops?", Asked = t0 });
        mineQ.Questions.Add(new UserAsk { Number = 2, Text = "Other?", Asked = t0 });
        var theirsQ = new Conversation { Id = "c3" };
        theirsQ.Questions.Add(new UserAsk { Number = 1, Text = "Chamber tops?", Asked = t0, Answer = "Exactly as drawn", AnsweredAt = t0.AddMinutes(5), Sent = true });
        theirsQ.Questions.Add(new UserAsk { Number = 2, Text = "A new question", Asked = t0.AddMinutes(9), Answer = "x" });
        check("questions (bug 167): a question the other Revit window answered is answered here too and isn't sent again; another question under the same number is left alone",
            ChatStore.MergeAnswers(mineQ, theirsQ) == 1 && !mineQ.Questions[0].Open && mineQ.Questions[0].Answer == "Exactly as drawn" && mineQ.Questions[0].Sent
            && mineQ.Questions[1].Open && ChatStore.MergeAnswers(mineQ, theirsQ) == 0, "");
        var openQ = new List<UserAsk> { new() { Number = 3, Text = "Fill REV?", Asked = t0 }, new() { Number = 4, Text = "Done one", Asked = t0, Answer = "yes" } };
        var note = AskRules.OpenQuestionsNote("Carry on without waiting for my answers; leave REV as it is", openQ);
        check("questions (bug 167): the user's own message carries the open questions, so the chat closes the ones it settles; an answer itself doesn't",
            note.Contains("Q3: Fill REV?") && !note.Contains("Q4") && note.Contains("chat_questions action=close")
            && AskRules.OpenQuestionsNote("Answered Q3: yes", openQ) == "" && AskRules.OpenQuestionsNote("hello", []) == ""
            && Read("src/SketchProMax/Chat/ChatPane.cs").Contains("AskRules.OpenQuestionsNote(text, jobs.Questions.Open())")
            && Read("src/SketchProMax/Chat/ChatPane.Autopilot.cs").Contains("try { PickUpOtherWindow();")
            && Read("src/SketchProMax/Chat/ChatPane.Questions.cs").Contains("PickUpOtherWindow(); // what the other Revit window answered"), note);
        var stale = new Conversation { Id = "c4" };
        stale.Jobs.Add(new ChatJob { Number = 1, Key = "k1", Title = "old copy" });
        var holder = new Conversation { Id = "c4" };
        holder.Jobs.Add(new ChatJob { Number = 1, Key = "k1", Title = "done" });
        holder.Jobs.Add(new ChatJob { Number = 4, Key = "k4", Title = "B4-6 ladders" });
        var keep = new Conversation { Id = "c4" };
        keep.Jobs.Add(new ChatJob { Number = 1, Key = "k1", Title = "mine" });
        ChatStore.MergeNewer(stale, holder, jobsHeldByThem: true);
        ChatStore.MergeNewer(keep, holder, jobsHeldByThem: false);
        check("two windows (bug 167): a window that doesn't hold the chat writes the holder's jobs, never its older copy; the holder keeps its own, plus jobs only the other copy has (bug 189)",
            stale.Jobs.Count == 2 && stale.Jobs[1].Title == "B4-6 ladders" && stale.Jobs[0].Title == "done" && keep.Jobs.Count == 2 && keep.Jobs[0].Title == "mine" && keep.Jobs[1].Title == "B4-6 ladders"
            && Read("src/SketchProMax/Chat/ChatStore.cs").Contains("MergeNewer(conversation, theirs, jobsHeldByThem: ChatLease.HeldElsewhere(conversation.File));"), "");
    }

    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "SketchProMax"))) dir = Path.GetDirectoryName(dir);
        return dir ?? ".";
    }
}
