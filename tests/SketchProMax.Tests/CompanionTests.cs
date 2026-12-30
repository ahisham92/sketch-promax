using SketchProMax.Chat;

/// <summary>Bug 187: the Sketch ProMax window works while Revit is held; what the user does there is kept on disk first.</summary>
internal static class CompanionTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var s = TimeSpan.FromSeconds;
        check("window: opens once Revit has been held 5 s", CompanionMath.OpenNow(s(5), 0, 0) && !CompanionMath.OpenNow(s(4), 0, 0), "");
        check("window: opens for a new question, not one already seen", CompanionMath.OpenNow(s(0), 2, 1) && !CompanionMath.OpenNow(s(0), 1, 1), "");

        var e = new CompanionMath.Entry("a1", "answer", 6, "c) leave it", DateTime.UtcNow);
        var lines = new[] { CompanionMath.Line(e), "{\"Id\":\"b2\",\"Kind\":\"mes", CompanionMath.Line(e with { Id = "c3", Kind = "message", Number = 0, Text = "hi" }) };
        var parsed = CompanionMath.Parse(lines);
        check("window: a line cut short when Revit closed is skipped, the rest kept", parsed.Count == 2 && parsed[0].Number == 6 && parsed[1].Text == "hi", parsed.Count.ToString());
        check("window: an entry the chat took isn't taken twice", CompanionMath.NotTaken(parsed, new HashSet<string> { "a1" }).Single().Id == "c3", "");

        var older = new CompanionMath.Snapshot("k1", "Tin", ["N25-TIN-SB_a.user"], [], [], DateTime.UtcNow.AddMinutes(-1), 1);
        var newer = new CompanionMath.Snapshot("k2", "Apa", ["N25-APA-SB_a.user"], [], [], DateTime.UtcNow, 2);
        check("window: shows the chat working on its own model", CompanionMath.For([older, newer], "N25-TIN-SB_a.user")?.ChatKey == "k1", "");
        check("window: a local copy's user name and .rvt are ignored", CompanionMath.Same("N25-TIN-SB_a.user", "N25-TIN-SB.rvt") && !CompanionMath.Same("N25-APA-SB_1000_a.user", "N25-APA-SB"), CompanionMath.Bare("N25-APA-SB_1000_a.user"));
        check("window: with no chat of its own it shows the newest", CompanionMath.For([older, newer], "Other model")?.ChatKey == "k2", "");
        var back = CompanionMath.ReadSnapshot(CompanionMath.Serialize(newer with { Questions = [new(4, "Job 2", "Which?", ["a", "b"], 1)] }));
        check("window: a snapshot reads back whole", back?.Questions.Single().Options.Count == 2 && back.Questions[0].Recommended == 1, "");

        var hold = CompanionMath.ReadHold(CompanionMath.WriteHold(new CompanionMath.Hold(false, [42])));
        check("window: pausing one Revit holds only that one", CompanionMath.Holds(hold, 42) && !CompanionMath.Holds(hold, 7), "");
        check("window: pause all holds every Revit", CompanionMath.Holds(new CompanionMath.Hold(true, []), 7), "");
        check("window: no hold file or a broken one holds nothing", !CompanionMath.Holds(CompanionMath.ReadHold(null), 1) && !CompanionMath.Holds(CompanionMath.ReadHold("{x"), 1), "");
        check("window: says the answer is saved and when it reaches the chat", CompanionMath.Received(e).Contains("Q6 saved") && CompanionMath.Received(e).Contains("as soon as Revit is free"), "");
    }
}
