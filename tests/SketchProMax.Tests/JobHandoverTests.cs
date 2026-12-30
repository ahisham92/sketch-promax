using System.Text.Json;
using SketchProMax.Chat;

/// <summary>A long job carries on in a fresh conversation with everything that matters (JobHandover, bug 174). No Revit here.</summary>
internal static class JobHandoverTests
{
    private static string User(string text) => JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = text } });
    private static string Meta(string text) => JsonSerializer.Serialize(new { type = "user", isMeta = true, message = new { role = "user", content = text } });
    private static string Note(string text) => JsonSerializer.Serialize(new { type = "assistant", message = new { role = "assistant", content = new object[] { new { type = "text", text } } } });
    private static string Use(string id, string name, object input) =>
        JsonSerializer.Serialize(new { type = "assistant", message = new { role = "assistant", content = new object[] { new { type = "tool_use", id, name = "mcp__sketch-promax__" + name, input } } } });
    private static string Answer(string id, string text, bool error = false) =>
        JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = id, content = text, is_error = error }, new { type = "text", text = "Tool loaded." } } } });

    private static bool Changes(string tool) => tool is "run_revit_code" or "place_family_instances";

    public static void Run(Action<string, bool, string> check)
    {
        var task = "Your job (number 2, \"Harbour Q2-3 ladders\"):\n\nIn Quays 2 and 3 only, give them ladders as in Quays 5-8. Never change Quay 9.";
        var lines = new List<string>
        {
            User(task),
            Meta("<system-reminder>context</system-reminder>"),
            Use("t1", "run_revit_query_code", new { description = "Read Quay 5-8 ladders", code = "return 1;" }),
            Answer("t1", "{\"result\":12,\"log\":\"5 ladders at 30 m\"}"),
            Use("t2", "worked_code", new { action = "get", id = "ab12cd34" }),
            Answer("t2", "{\"id\":\"ab12cd34\"}"),
            Use("t3", "run_revit_code", new { description = "Place Quay 2 ladders", from = "ab12cd34", replace = new[] { new { old = "\"5\"", @new = "\"2\"" } } }),
            Answer("t3", "{\"result\":\"placed 4\",\"log\":\"ids 9100201 9100202 9100203 9100204\",\"message_from_user\":\"[A message sent to you while you worked. Apply it now: it changes the work you are doing, so fix what you already did that it affects, then carry on:]\\nUse 25 m spacing on Quay 3\"}"),
            Use("t4", "run_revit_code", new { description = "Place Quay 3 ladders", code = "x" }),
            Answer("t4", "Revit refused: the host floor is in a group", error: true),
            Use("t5", "run_revit_code", new { description = "Retag Quay 2", code = "y" }),
            Answer("t5", "{\"status\":\"still running in Revit\",\"job\":17,\"tool\":\"run_revit_code\"}"),
            Use("t6", "wait_for_job", new { job_id = 17 }),
            Answer("t6", "Job 17 (run_revit_code) finished after 1 min:\n{\"result\":\"tagged 4\"}"),
            Use("t7", "TodoWrite", new { todos = new[] { new { content = "Quay 2 ladders", status = "completed" }, new { content = "Quay 3 ladders", status = "in_progress" } } }),
            Answer("t7", "ok"),
            Note("Quay 2 done; Quay 3 refused on the grouped floor, trying the floor outside the group next."),
            User("The main chat says: also add rings on Quay 3"),
            Use("t8", "place_family_instances", new { family = "Ring" }),
        };
        var seen = new Dictionary<string, (string, bool)> { ["t8"] = ("Placed 3 rings: 9100301 9100302 9100303", false) };
        var text = JobHandover.Build(lines, 2, "Harbour Q2-3 ladders", 40, Changes, seen);

        check("handover: starts with its mark and says not to redo done steps", text.StartsWith(JobHandover.Mark + "2 ") && text.Contains("Never redo a step listed as done"), "");
        check("handover: every message the job was sent, word for word (task, later message, message that came with a step)",
            text.Contains(task) && text.Contains("The main chat says: also add rings on Quay 3") && text.Contains("Use 25 m spacing on Quay 3"), text);
        check("handover: Claude Code's own additions are left out", !text.Contains("<system-reminder>") && !text.Contains("Tool loaded."), "");
        check("handover: changes listed with their results and element ids, the latest step's answer too",
            text.Contains("Place Quay 2 ladders") && text.Contains("9100204") && text.Contains("[from ab12cd34]") && text.Contains("9100303") && text.Contains("tagged 4"), "");
        check("handover: what Revit refused is listed as failed", text.Contains("== Failed") && text.Contains("host floor is in a group"), "");
        check("handover: saved code used is named with how to run it", text.Contains("from=\"ab12cd34\""), "");
        check("handover: a Revit job collected later isn't listed as still running", !text.Contains("Still running in Revit"), "");
        check("handover: the plan and the latest notes", text.Contains("[done] Quay 2 ladders") && text.Contains("[doing] Quay 3 ladders") && text.Contains("trying the floor outside the group"), "");

        // A Revit job not collected yet: listed, and Track says a handover must wait.
        var open = new HashSet<string>();
        JobHandover.Track(open, "run_revit_code", "{\"status\":\"still running in Revit\",\"job\":21,\"tool\":\"run_revit_code\"}");
        var waiting = open.Count == 1;
        JobHandover.Track(open, "wait_for_job", "Job 21 (run_revit_code) finished after 2 min:\nok");
        check("handover: a call still running in Revit holds the handover until its job finishes", waiting && open.Count == 0, "");
        var running = JobHandover.Build(lines.Take(12).ToList(), 2, "x", 40, Changes);
        check("handover: a Revit job left running is listed to collect first", running.Contains("Still running in Revit") && running.Contains("job 17"), "");

        // A call with no answer seen: it may have run, so check before doing it again.
        var unseen = JobHandover.Build(lines, 2, "x", 40, Changes);
        check("handover: a call sent with no answer seen says to check the model first", unseen.Contains("answer not seen") && unseen.Contains("place_family_instances"), "");

        // A second handover keeps the first whole and doesn't nest it as a message.
        var again = JobHandover.Build([User(text), User("The user says: Quay 3 ladders are fine at 25 m")], 2, "Harbour Q2-3 ladders", 40, Changes);
        check("handover: a second handover keeps the first's messages and work, and adds the new message",
            again.Contains(task) && again.Contains("9100204") && again.Contains("Quay 3 ladders are fine at 25 m") && again.Contains("Handed over from your earlier conversations")
            && again.IndexOf(JobHandover.Mark, 1, StringComparison.Ordinal) < 0, again);

        // Bug 181: a handover that grew twice over each time, until "Prompt is too long".
        string Blob(string t) => JsonSerializer.Serialize(new { type = "api-request-blob", message = new { role = "user", content = new object[] { new { type = "text", text = "<system-reminder>context</system-reminder>" }, new { type = "text", text = t } } } });
        var withBlob = JobHandover.Build([User(text), Blob(text), User("The user says: Quay 3 ladders are fine at 25 m")], 2, "Harbour Q2-3 ladders", 40, Changes);
        check("handover (bug 181): Claude Code's copy of a request (api-request-blob) is not taken for one more message, so a handover never carries itself twice",
            withBlob.Split(task).Length - 1 == 1 && withBlob.Length < again.Length + 200, withBlob.Length + " vs " + again.Length);
        var third = JobHandover.Build([User(again), User("next")], 2, "Harbour Q2-3 ladders", 40, Changes);
        var fourth = JobHandover.Build([User(third), User("next again")], 2, "Harbour Q2-3 ladders", 40, Changes);
        check("handover (bug 181): handing over again and again grows only by what is new: the messages and changes stay, earlier reads, plans and notes go",
            third.Contains(task) && third.Contains("9100204") && fourth.Contains(task) && fourth.Contains("next again") && fourth.Length - third.Length < 600
            && (fourth.Length - fourth.Replace("== What you read", "").Length) / "== What you read".Length <= 1, (third.Length, fourth.Length).ToString());
        var huge = JobHandover.Build([User(text.Replace("Never change Quay 9.", "Never change Quay 9." + new string('x', 500_000))), User("latest ask")], 2, "Harbour Q2-3 ladders", 40, Changes);
        check("handover (bug 181): never longer than the cap, and the newest message is kept", huge.Length <= JobHandover.MaxChars && huge.Contains("latest ask") && huge.EndsWith("isn't done."), huge.Length.ToString());
        check("handover (bug 181): by size too: 200,000 tokens past where the conversation began, from step 5",
            JobHandover.TooBig(380_000, 170_000) && !JobHandover.TooBig(300_000, 170_000) && !JobHandover.TooBig(0, 0) && JobHandover.MinSteps == 5, "");
        check("handover (bug 181): 'Prompt is too long' is known, other errors are not",
            JobHandover.IsTooLong("Prompt is too long · the request is ~1033271 tokens (limit 1000000)") && JobHandover.IsTooLong("Prompt is too long Send it a message to try again.") && !JobHandover.IsTooLong("Revit refused"), "");
        var pane = File.ReadAllText(Path.Combine(BuildOnTests.Root(), "src/SketchProMax/Chat/ChatPane.Jobs.cs"));
        check("handover (bug 181): the pane hands over by size and on 'Prompt is too long' (instead of a retry into the same conversation)",
            pane.Contains("JobHandover.TooBig(run.Context, run.FirstContext)") && pane.Contains("JobHandover.IsTooLong(message)") && pane.Contains("_ = TooLongAsync(run, end);")
            && pane.IndexOf("JobHandover.IsTooLong(message)", StringComparison.Ordinal) < pane.IndexOf("Autopilot.RetryMessage(job, autopilot)", StringComparison.Ordinal), "");
    }
}
