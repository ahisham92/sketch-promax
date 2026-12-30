using System.Text.Json;
using SketchProMax.Revit;

/// <summary>
/// Bug 173: a Revit that hit its own error was said to have closed "while join_elements was running", though the check
/// started 10 s after the error. The journal's error time now decides which call is blamed; a big join batch keeps the
/// work first (a sync, or a save of the local copy inside the 15-minute gap).
/// </summary>
internal static class CrashTimingTests
{
    private static readonly string[] Journal =
    [
        "'E 30-Dec-2026 15:28:16.758;   0:< ",
        "  Jrn.ExternalEventExecution \"Sketch ProMax dispatcher\"",
        "'H 30-Dec-2026 15:28:21.028;   0:< ",
        "  Jrn.ExternalEventExecution \"Sketch ProMax dispatcher\"",
        "'C 30-Dec-2026 15:28:21.967;   0:<Auto ",
        "' 0:< Exception occurred",
        "'C 30-Dec-2026 15:28:29.472;   0:< ",
        "' 0:< ExceptionCode=0xc0000005 ExceptionFlags=0x00000000 ExceptionAddress=00007FFE001596C7",
        "'H 30-Dec-2026 15:28:31.029;   0:< ",
        "  Jrn.ExternalEventExecution \"Sketch ProMax dispatcher\"",
    ];

    public static void Run(Action<string, bool, string> check)
    {
        Journals(check);
        Recovery(check);
        BigBatch(check);
    }

    private static void Journals(Action<string, bool, string> check)
    {
        var crash = RunningCall.CrashIn(Journal);
        check("crash time: the error is timed by 'Exception occurred', with the code from the later line",
            crash is { Code: "0xc0000005" } && crash.At == new DateTime(2026, 12, 30, 15, 28, 21), crash?.ToString() ?? "none");
        check("crash time: a journal with no error gives none", RunningCall.CrashIn(Journal.Take(4).ToList()) is null, "");
        var codeOnly = Journal.Where(l => !l.Contains("Exception occurred")).ToList();
        check("crash time: with only the code line, its own time", RunningCall.CrashIn(codeOnly)?.At == new DateTime(2026, 12, 30, 15, 28, 29), "");
        var late = new RunningCall.Entry { Time = "2026-12-30T15:28:31", Tool = "join_elements" };
        var early = new RunningCall.Entry { Time = "2026-12-30T15:28:20", Tool = "run_revit_query_code" };
        var same = new RunningCall.Entry { Time = "2026-12-30T15:28:22", Tool = "join_elements" };
        check("crash time: a call that started 10 s after the error is not its cause", RunningCall.StartedAfter(late, crash), "");
        check("crash time: a call that started before it, or within 2 s, still is", !RunningCall.StartedAfter(early, crash) && !RunningCall.StartedAfter(same, crash), "");
        check("crash time: no journal error blames the running call as before", !RunningCall.StartedAfter(late, null), "");
    }

    private static void Recovery(Action<string, bool, string> check)
    {
        var folder = Path.Combine(Path.GetTempPath(), "spm-crashtime-" + Guid.NewGuid().ToString("N"));
        RunningCall.FolderOverride = folder;
        Directory.CreateDirectory(folder);
        try
        {
            void Write(int pid, RunningCall.Entry e) => File.WriteAllText(RunningCall.FileOf(pid), JsonSerializer.Serialize(e));
            var remembered = new List<string>();
            IReadOnlyList<string> Read(string path) => path == "crashed.txt" ? Journal : ["'E 30-Dec-2026 15:00:00.000;   0:< "];

            Write(900001, new RunningCall.Entry
            {
                Time = "2026-12-30T15:28:31", Where = "the chat", Tool = "join_elements", Model = "Port model", Version = "9.9.9",
                Arguments = "{\"action\":\"check\"}", Journal = "crashed.txt", LastTool = "run_revit_query_code", LastEnded = "2026-12-30T15:28:20",
            });
            var lines = RunningCall.Recover(self: 1, alive: _ => false, remember: e => remembered.Add(e.Tool), journal: Read);
            var line = lines.FirstOrDefault() ?? "";
            check("crash after: the line says Revit's own error came first and the call didn't cause it",
                line.Contains("0xc0000005 at 15:28:21") && line.Contains("before join_elements") && line.Contains("did not cause it"), line);
            check("crash after: it names the call that ended last before it", line.Contains("run_revit_query_code, ended at 15:28:20"), line);
            check("crash after: the call is not remembered (no refusal, no 'don't do it again' note)", remembered.Count == 0, string.Join(",", remembered));

            Write(900002, new RunningCall.Entry { Time = "2026-12-30T15:28:10", Where = "the chat", Tool = "run_revit_code", Journal = "crashed.txt" });
            lines = RunningCall.Recover(1, _ => false, e => remembered.Add(e.Tool), Read);
            line = lines.FirstOrDefault() ?? "";
            check("crash during: a call that started before the error is still named and remembered, with the error",
                line.StartsWith("Revit closed by itself while run_revit_code was running") && line.Contains("0xc0000005") && remembered.SequenceEqual(["run_revit_code"]), line);

            remembered.Clear();
            Write(900003, new RunningCall.Entry { Time = "2026-12-30T15:20:00", Where = "the chat", Tool = "join_elements", Ended = "2026-12-30T15:20:05", Journal = "crashed.txt" });
            line = RunningCall.Recover(1, _ => false, e => remembered.Add(e.Tool), Read).FirstOrDefault() ?? "";
            check("crash between calls: nothing of Sketch ProMax was running, and the last call is named",
                line.Contains("nothing of Sketch ProMax was running") && line.Contains("join_elements") && line.Contains("15:20:05") && remembered.Count == 0, line);

            Write(900004, new RunningCall.Entry { Time = "2026-12-30T15:20:00", Tool = "join_elements", Ended = "2026-12-30T15:20:05", Journal = "fine.txt" });
            lines = RunningCall.Recover(1, _ => false, e => remembered.Add(e.Tool), Read);
            check("closed without an error after a call ended: nothing is said, the file goes",
                lines.Count == 0 && !File.Exists(RunningCall.FileOf(900004)), string.Join(" | ", lines));
        }
        finally
        {
            RunningCall.FolderOverride = null;
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    private static void BigBatch(Action<string, bool, string> check)
    {
        var rule = new AutoSyncRule();
        var now = new DateTime(2026, 12, 30, 15, 26, 30);
        check("big batch: nothing unsynced, nothing to keep", rule.BeforeBigStep("Local", 1, now) == AutoSyncRule.BeforeBig.Nothing, "");
        rule.Synced("Local", now.AddMinutes(-4));
        rule.Changed("Local", shared: true, Enumerable.Range(1, 60).Select(i => (long)i));
        check("big batch: inside the 15-minute gap with a little unsynced, the local copy is saved",
            rule.BeforeBigStep("Local", 1, now) == AutoSyncRule.BeforeBig.Save, "");
        rule.Changed("Local", shared: true, Enumerable.Range(61, 60).Select(i => (long)i));
        check("big batch: a lot unsynced (100+) synchronizes even inside the gap",
            rule.BeforeBigStep("Local", 1, now) == AutoSyncRule.BeforeBig.Sync, "");
        rule.Synced("Local", now.AddMinutes(-20));
        rule.Changed("Local", shared: true, [5]);
        check("big batch: past the gap, it synchronizes", rule.BeforeBigStep("Local", 1, now) == AutoSyncRule.BeforeBig.Sync, "");
        rule.Changed("Detached", shared: false, [1, 2, 3]);
        check("big batch: a model that isn't a local copy of a central model is left alone", rule.BeforeBigStep("Detached", 1, now) == AutoSyncRule.BeforeBig.Nothing, "");
        rule.Skip(1, now, "user said");
        check("big batch: skipped for the task, nothing", rule.BeforeBigStep("Local", 1, now) == AutoSyncRule.BeforeBig.Nothing, "");
        rule.Resume();
        rule.Configure(false, 250);
        check("big batch: auto sync off, nothing", rule.BeforeBigStep("Local", 1, now) == AutoSyncRule.BeforeBig.Nothing, "");
    }

    public static void RunSources(string root, Action<string, bool, string> check)
    {
        string Read(string path) => File.ReadAllText(Path.Combine(root, path)).Replace("\r\n", "\n");
        var join = Read("src/SketchProMax/Tools/JoinTools.cs");
        var keep = join.IndexOf("AutoSync.BeforeBigStep(doc", StringComparison.Ordinal);
        check("big batch: join_elements keeps the work before a batch of BigBatch pairs, before the first ItemBatch",
            keep > 0 && join.Contains("pairs.Count >= AutoSyncRule.BigBatch") && keep < join.IndexOf("ItemBatch.Run(doc", StringComparison.Ordinal), "");
        var app = Read("src/SketchProMax/App.cs");
        check("crash time: the core gives RunningCall this Revit's journal before it starts", app.Contains("RunningCall.Journal = FreezeWatch.Journal;"), "");
    }
}
