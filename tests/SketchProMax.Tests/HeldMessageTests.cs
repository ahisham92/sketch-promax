using SketchProMax.Chat;

/// <summary>
/// A message sent while the chat is shrunk waits in line and goes by itself (bug 199); saved tools that only read take a
/// job's shorter read cap like typed reads (bug 200).
/// </summary>
internal static class HeldMessageTests
{
    public static void Run(Action<string, bool, string> check)
    {
        check("held: a message sent during a shrink or a turn without steps waits in line", ChatWork.HoldTyped(planning: false, hasSteps: false, length: 12), "");
        check("held: not while a brief is planned, not when steps can take it, not an empty box",
            !ChatWork.HoldTyped(true, false, 12) && !ChatWork.HoldTyped(false, true, 12) && !ChatWork.HoldTyped(false, false, 0), "");
        var shrink = ChatWork.HeldText(true);
        check("held: the line says it goes by itself after the shrink", shrink.Contains("shrunk") && shrink.Contains("by itself") && !shrink.Contains("Claude"), shrink);
        check("read cap: a job's read stops at 40 s only while the user used Revit lately",
            SketchProMax.Revit.GiveWayMath.ReadCap(true, true, 40, 90) == 40 && SketchProMax.Revit.GiveWayMath.ReadCap(true, false, 40, 90) == 90
            && SketchProMax.Revit.GiveWayMath.ReadCap(false, true, 40, 90) == 90, "");
    }

    public static void RunSources(string root, Action<string, bool, string> check)
    {
        string Read(params string[] parts) => File.ReadAllText(Path.Combine([root, "src", "SketchProMax", .. parts])).Replace("\r\n", "\n");
        var pane = Read("Chat", "ChatPane.cs");
        var send = pane.Substring(pane.IndexOf("private async Task SendAsync()", StringComparison.Ordinal));
        check("held source: Send holds the message instead of leaving it in the box",
            send.IndexOf("ChatWork.HoldTyped(", StringComparison.Ordinal) is > 0 and var h && h < send.IndexOf("Sketch ProMax is still answering. Wait for it", StringComparison.Ordinal), "");
        var end = pane.Substring(pane.IndexOf("private void EndTurn()", StringComparison.Ordinal));
        check("held source: the turn's end sends what waited, after the chat kind switches",
            end.IndexOf("left.AddRange(_s.Held);", StringComparison.Ordinal) is > 0 and var a && a < end.IndexOf("SendLeftover(left", StringComparison.Ordinal)
            && end.IndexOf("SetChatType(kind);", StringComparison.Ordinal) < end.IndexOf("SendLeftover(left", StringComparison.Ordinal), "");
        var learned = Read("Tools", "LearnedTools.cs");
        check("read cap source: saved tools that only read take the job read cap", learned.Contains("ModifiesModel ? RevitCodeToolBase.CapSeconds : RunRevitQueryCodeTool.ReadCap()"), "");
    }
}
