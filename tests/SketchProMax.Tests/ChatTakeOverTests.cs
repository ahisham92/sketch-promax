/// <summary>
/// Bug 178: two Revit windows had one chat open; while one switched versions the other took the chat, and the jobs the
/// first had paused for the update stayed paused. The window that takes a chat now carries them on, and a switching
/// window keeps the chat while its next version starts.
/// </summary>
internal static class ChatTakeOverTests
{
    public static void RunSources(string root, Action<string, bool, string> check)
    {
        string Read(string path) => File.ReadAllText(Path.Combine(root, path)).Replace("\r\n", "\n");
        string Body(string text, string start)
        {
            var at = text.IndexOf(start, StringComparison.Ordinal);
            if (at < 0) return "";
            var end = text.IndexOf("\n    }\n", at, StringComparison.Ordinal);
            return end < 0 ? text.Substring(at) : text.Substring(at, end - at);
        }
        var jobs = Read("src/SketchProMax/Chat/ChatPane.Jobs.cs");
        var holds = Body(jobs, "private bool HoldsChat()");
        check("take over: a window that finds the chat held elsewhere remembers it",
            holds.Contains("_s.Elsewhere = true;"), holds);
        check("take over: taking a chat that was held elsewhere carries its jobs on",
            holds.Contains("if (_s.Elsewhere) TookOver();"), holds);
        var renew = Body(jobs, "private void RenewLeases()");
        check("take over: the minute's lease check also notices the chat came free, for chats in the background too",
            renew.Contains("s.Elsewhere = true") && renew.Contains("In(s, TookOver)"), renew);
        var took = Body(jobs, "private void TookOver()");
        check("take over: the holder's saved jobs become this window's before any is sent on",
            took.Contains("MergeNewer(_conv, theirs, jobsHeldByThem: true)") &&
            took.IndexOf("MergeNewer", StringComparison.Ordinal) < took.IndexOf("ResumeLeftPaused();", StringComparison.Ordinal), took);
        check("take over: once (the flag is cleared first) and logged", took.Contains("_s.Elsewhere = false;") && took.Contains("chat_taken_over"), took);
        var resume = Body(jobs, "private void ResumeLeftPaused()");
        check("take over: jobs are only sent on by the window that holds the chat", resume.Contains("if (!HoldsChat()) return;"), resume);
        var pane = Read("src/SketchProMax/Chat/ChatPane.cs");
        var handed = pane.IndexOf("_handedOver = true;\n            ChatHandover.Leave(", StringComparison.Ordinal);
        var renewAt = pane.LastIndexOf("RenewLeases();", handed, StringComparison.Ordinal);
        check("take over: a version switch renews the chat's lease just before it hands over, so the other window doesn't take it in between",
            handed > 0 && renewAt > 0 && handed - renewAt < 400, "");
    }
}
