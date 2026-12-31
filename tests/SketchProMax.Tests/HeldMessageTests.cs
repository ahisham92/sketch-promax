using SketchProMax.Tools;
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
        check("saved check: a timed, file-writing check can be answered again", ReadReuseMath.KeepableSaved("var sw = System.Diagnostics.Stopwatch.StartNew(); File.WriteAllText(p, s); return n;"), "");
        check("saved check: one that looks at the screen or selection is run each time",
            !ReadReuseMath.KeepableSaved("return uidoc.Selection.GetElementIds().Count;") && !ReadReuseMath.KeepableSaved(""), "");
        var since = new DateTime(2026, 12, 30, 22, 40, 0);
        var few = ReadReuseMath.ChangedSince(since, [12, 5], [7]);
        check("saved check: after a few changes it names them and says to read back only those",
            few.Contains("3 element(s)") && few.Contains("5, 12") && few.Contains("deleted 7") && few.Contains("element_readback") && !few.Contains("Claude"), few);
        check("saved check: nothing changed or too many: no list", ReadReuseMath.ChangedSince(since, [], []) == ""
            && ReadReuseMath.ChangedSince(since, Enumerable.Range(1, 61).Select(i => (long)i).ToList(), []) == "", "");
        check("save reminder (bug 203): Revit's Project Not Saved Recently is known by its id and its text",
            PopupAnswer.AsksToSaveRecently("TaskDialog_Project_Not_Saved_Recently", null) && PopupAnswer.AsksToSaveRecently(null, "This project has not been saved recently.")
            && !PopupAnswer.AsksToSaveRecently("TaskDialog_Changes_Not_Saved", "You have made changes to model X that have not been saved."), "");
        check("save reminder (bug 203): answered with Save the project only while jobs work and nobody is there or a call waits",
            PopupAnswer.SaveTheProject == 1001 && PopupAnswer.SavesRecently(true, true, false) && PopupAnswer.SavesRecently(true, false, true)
            && !PopupAnswer.SavesRecently(true, false, false) && !PopupAnswer.SavesRecently(false, true, true), "");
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
        check("saved check source: an unchanged model gives the kept answer before Revit is used", learned.IndexOf("Kept.Find(key", StringComparison.Ordinal) is > 0 and var f
            && f < learned.IndexOf("RevitCodeToolBase.RunScript(app, Code", StringComparison.Ordinal) && learned.Contains("ReadReuseMath.ChangedSince("), "");
        var format = Read("Tools", "SubmissionFormatTool.cs");
        var scoped = System.Text.RegularExpressions.Regex.Matches(format, @"new FilteredElementCollector\(doc, view\.Id\)").Count;
        check("format check source (bug 202): plans aren't drawn to find matchlines or taggable elements; a view is asked only when it has no crop",
            scoped == 1 && format.Contains("? new FilteredElementCollector(doc, view.Id)") && format.Contains("area is null") && format.Contains("ShownMatchlines(doc, index, view)"), scoped.ToString());
        check("format check source (bug 202): berths [0] is refused, not read as every berth", format.Contains("asked.All(b => b <= 0)") && format.Contains("0 isn't a berth"), "");
        check("read cap source: saved tools that only read take the job read cap", learned.Contains("ModifiesModel ? RevitCodeToolBase.CapSeconds : RunRevitQueryCodeTool.ReadCap()"), "");
    }
}
