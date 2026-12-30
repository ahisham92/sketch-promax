using SketchProMax.Tools;

/// <summary>A code call stopped at the time limit keeps what it finished and isn't run again unchanged (bug 184).</summary>
internal static class TimedOutCodeTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var now = new DateTime(2026, 12, 30, 16, 0, 0, DateTimeKind.Utc);
        const string change = "foreach(var id in ids){ var t=IndependentTag.Create(doc, tagType, view.Id, new Reference(doc.GetElement(id)), false, TagOrientation.Horizontal, at); log.AppendLine(id+\" done\"); }";
        TimedOutCode.Note(change, 92, kept: true, now);
        var again = TimedOutCode.Refusal("  " + change.Replace(" ", "   ") + "\n", now.AddMinutes(3));
        check("time limit (bug 184): a change that kept its finished part is not run again unchanged (spacing aside), and says to send only what is left",
            again is not null && again.Contains("what it had finished was kept") && again.Contains("only what is left")
            && TimedOutCode.Refusal(change, now.AddMinutes(4)) is not null, again ?? "");
        check("time limit (bug 184): other code runs, and the stop is forgotten after a while",
            TimedOutCode.Refusal(change.Replace("ids", "rest"), now.AddMinutes(4)) is null && TimedOutCode.Refusal(change, now.Add(TimedOutCode.Remember).AddMinutes(1)) is null, "");
        const string query = "return new FilteredElementCollector(doc).ToElements().Count;";
        TimedOutCode.Note(query, 90, kept: false, now);
        check("time limit (bug 184): code that kept nothing is refused once, then runs if sent unchanged again (Revit was only busy)",
            TimedOutCode.Refusal(query, now.AddMinutes(1)) is { } q && q.Contains("send it unchanged once more") && TimedOutCode.Refusal(query, now.AddMinutes(2)) is null, "");
        var answer = System.Text.Json.JsonSerializer.Serialize(TimedOutCode.KeptAnswer(95, "OperationCanceledException: Stopped after 90 s so Revit doesn't stay frozen. More", "3674524 done\n3674549 done"));
        check("time limit (bug 184): the answer says what was kept, carries the log of what was done, and is known as a stopped call (not noted as worked code)",
            answer.Contains("is KEPT in the model") && answer.Contains("3674549 done") && answer.Contains("ONLY what is left") && TimedOutCode.IsStopped(answer)
            && !TimedOutCode.IsStopped("{\"result\":1}"), answer);

        var root = BuildOnTests.Root();
        string Src(string p) => File.ReadAllText(Path.Combine(root, "src/SketchProMax/Tools", p));
        var code = Src("CodeTools.cs");
        check("time limit (bug 184): a change stopped by the limit (not by a person) commits what it did; its own transactions stay; refusals come before the run",
            code.Contains("if (AtLimit(ex) && t.HasStarted() && !t.HasEnded())") && code.Contains("t.Commit() == TransactionStatus.Committed")
            && code.Contains("group.Assimilate() == TransactionStatus.Committed") && code.Contains("Bridge.Jobs.Running is { CancelRequested: false }")
            && code.Contains("TimedOutCode.Refusal(code, DateTime.UtcNow)") && code.Contains("if (TimedOutCode.IsStopped(result.Text)) return result;"), "");
        check("time limit (bug 184): tags in a parent plan are made through the part view that shows them",
            Src("DocumentationTools.cs").Contains("IndependentTag.Create(doc, through.For(at).Id") && Src("DocumentationTools.cs").Contains("GetDependentViewIds()")
            && code.Contains("create each through the dependent (part) view"), "");
    }
}
