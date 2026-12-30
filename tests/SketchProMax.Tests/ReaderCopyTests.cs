using SketchProMax.Bridge;

/// <summary>Bug 195: the reader copy starts only when it pays and fits, takes only a job's reads, and only while fresh.</summary>
internal static class ReaderCopyTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var now = DateTime.UtcNow;
        check("reader: starts for jobs on a central model with the memory for it",
            ReaderCopyMath.ShouldStart(true, true, true, 20_000, 10_000, false, null, now), ReaderCopyMath.NeededMb(10_000).ToString());
        check("reader: not when off, not workshared, no jobs, already running, or short of memory",
            !ReaderCopyMath.ShouldStart(false, true, true, 20_000, 10_000, false, null, now) && !ReaderCopyMath.ShouldStart(true, false, true, 20_000, 10_000, false, null, now)
            && !ReaderCopyMath.ShouldStart(true, true, false, 20_000, 10_000, false, null, now) && !ReaderCopyMath.ShouldStart(true, true, true, 20_000, 10_000, true, null, now)
            && !ReaderCopyMath.ShouldStart(true, true, true, 12_000, 10_000, false, null, now), "");
        check("reader: after a failed try it waits 30 minutes",
            !ReaderCopyMath.ShouldStart(true, true, true, 20_000, 10_000, false, now.AddMinutes(-10), now) && ReaderCopyMath.ShouldStart(true, true, true, 20_000, 10_000, false, now.AddMinutes(-31), now), "");
        check("reader: a job's read with from_copy goes there; a change, the main chat or no from_copy doesn't",
            ReaderCopyMath.Route("run_revit_query_code", true, true) && ReaderCopyMath.Route("capture_view_image", true, true)
            && !ReaderCopyMath.Route("run_revit_code", true, true) && !ReaderCopyMath.Route("run_revit_query_code", true, false) && !ReaderCopyMath.Route("run_revit_query_code", false, true), "");
        check("reader: fresh only while the user's window hasn't synchronized since it was opened",
            ReaderCopyMath.Fresh(now, now.AddMinutes(-1)) && ReaderCopyMath.Fresh(now, null) && !ReaderCopyMath.Fresh(now, now.AddMinutes(1)), "");
        check("reader: one sync file per central, whatever the case", ReaderCopyMath.Key(@"\\srv\A\M.rvt") == ReaderCopyMath.Key(@"\\SRV\a\m.rvt "), "");
    }
}

/// <summary>Bug 198: a chat call Revit didn't take waits by itself when Revit is only busy or nobody is there.</summary>
internal static class BusyWaitTests
{
    public static void Run(Action<string, bool, string> check)
    {
        check("busy: a busy Revit is waited for, never a card to click", SketchProMax.Revit.RevitBlock.WaitQuietly(SketchProMax.Revit.RevitBlock.Kind.NotResponding, false), "");
        check("busy: anything is waited for while nobody is there",
            SketchProMax.Revit.RevitBlock.WaitQuietly(SketchProMax.Revit.RevitBlock.Kind.Dialog, true) && SketchProMax.Revit.RevitBlock.WaitQuietly(SketchProMax.Revit.RevitBlock.Kind.Unknown, true), "");
        check("busy: with the user there, a dialog or an edit mode still asks them",
            !SketchProMax.Revit.RevitBlock.WaitQuietly(SketchProMax.Revit.RevitBlock.Kind.Dialog, false) && !SketchProMax.Revit.RevitBlock.WaitQuietly(SketchProMax.Revit.RevitBlock.Kind.EditMode, false), "");
    }
}
