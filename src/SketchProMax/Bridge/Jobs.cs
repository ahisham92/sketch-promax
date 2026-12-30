using System.Text;
using Autodesk.Revit.UI;
using SketchProMax.Tools;

namespace SketchProMax.Bridge;

/// <summary>
/// Every tool call is a job. A call that runs longer than the connector can wait for is not lost: the job keeps running
/// in Revit, the call returns its id, and wait_for_job collects the result (or reports progress) later. Revit runs one
/// job at a time; a call that arrives meanwhile is told which job is running instead of hanging until it times out.
/// </summary>
public sealed class Job
{
    public int Id { get; init; }
    public string Tool { get; init; } = "";
    public DateTime Queued { get; } = DateTime.UtcNow;
    private long _startedTicks;
    public DateTime? Started
    {
        get { var t = System.Threading.Interlocked.Read(ref _startedTicks); return t == 0 ? null : new DateTime(t, DateTimeKind.Utc); }
        private set => System.Threading.Interlocked.Exchange(ref _startedTicks, value?.Ticks ?? 0);
    }
    public DateTime? Finished { get; internal set; }
    public Task<ToolResult> Task { get; internal set; } = null!;
    internal readonly TaskCompletionSource<bool> StartedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly CancellationTokenSource Abandon = new();
    public volatile bool CancelRequested;

    /// <summary>
    /// A time cap on the current step of a multi-step job (the field test). Each step gets its own object, so a cap timer
    /// that fires late only marks a step that has already finished, and a real cancel_job is never cleared by it.
    /// </summary>
    internal volatile StepLimit? Limit;

    /// <summary>The chat job that sent the call (its key), null for the main chat or the desktop app (bug 172).</summary>
    internal string? Owner;

    /// <summary>Its finished result was given to its caller (in the call's own answer or by wait_for_job).</summary>
    internal volatile bool Delivered;

    /// <summary>The call's identity (tool and arguments, HandoffKeys.Call): a retry of a call held for the user attaches to it.</summary>
    internal string Key = "";

    /// <summary>Set by the caller that runs the tool when it can hand the job on to <see cref="Continuation"/>.</summary>
    internal bool CanContinue;

    /// <summary>
    /// Set with <see cref="Continuation"/> by a read that goes on in short steps, each its own Revit API call (the format
    /// and issue checks): it doesn't hold Revit while it runs, so the other jobs' calls (and the chat's) run between its
    /// steps. A check of 30 sheets took minutes, and every other job of the window waited for all of it (bug 176).
    /// </summary>
    internal volatile bool ReadsInSteps;

    /// <summary>
    /// Set by a tool that returns at once and finishes its work in later Revit API calls (the field test): the job's
    /// result is this task's, and the task itself sets <see cref="Finished"/> and clears <see cref="Jobs.Running"/>.
    /// </summary>
    internal Task<ToolResult>? Continuation;

    /// <summary>
    /// Set with <see cref="Continuation"/> for a chat call: ends the chat step when the continuation does (says Skip or
    /// Stop, uses up a skip), so a Skip pressed during it never carries over to the next chat tool.
    /// </summary>
    internal Func<ToolResult, ToolResult>? AfterContinuation;

    // 0 queued, 1 running, 2 abandoned. Revit's thread and the bridge race to move it out of "queued"; whoever wins
    // decides whether the job runs, so a caller is never told "dropped" for a job that then runs.
    private int _state;

    /// <summary>On Revit's thread, just before running: false when the job was abandoned first.</summary>
    internal bool TryStart()
    {
        if (System.Threading.Interlocked.CompareExchange(ref _state, 1, 0) != 0) return false;
        Started = DateTime.UtcNow;
        return true;
    }

    /// <summary>From the bridge: true when the job had not started and now never will.</summary>
    internal bool TryAbandon()
    {
        if (System.Threading.Interlocked.CompareExchange(ref _state, 2, 0) != 0) return false;
        try { Abandon.Cancel(); } catch (ObjectDisposedException) { }
        return true;
    }

    internal bool Abandoned => System.Threading.Volatile.Read(ref _state) == 2;

    /// <summary>Why the job was dropped before Revit started it, when something other than its caller dropped it.</summary>
    internal volatile string? DropReason;

    /// <summary>
    /// The call could not be handed to Revit at all (the dispatcher refused it, for example while Sketch ProMax was
    /// switching to an update): the job ends here with <paramref name="why"/>, so it never holds Revit "busy" (bug 87).
    /// </summary>
    internal ToolResult FailBeforeStart(string why)
    {
        DropReason = why;
        TryAbandon();
        var result = ToolResult.Error($"{why} Nothing was changed; call it again.");
        if (Task is null) Task = System.Threading.Tasks.Task.FromResult(result);
        Finished ??= DateTime.UtcNow;
        return result;
    }

    /// <summary>Where the job writes notes as it goes (run_revit_code's log); read for progress.</summary>
    internal StringBuilder? Log;

    /// <summary>A short progress line set by built-in tools (for example "120 of 400 views").</summary>
    internal volatile string? ProgressText;

    public TimeSpan Elapsed => (Finished ?? DateTime.UtcNow) - (Started ?? Queued);

    /// <summary>The latest progress: the tool's own line, else the last lines of its log. Safe to call from any thread.</summary>
    public string? Progress()
    {
        if (ProgressText is { } p) return p;
        if (Log is null) return null;
        try
        {
            var text = Log.ToString();
            return text.Length <= 600 ? text : "…" + text.Substring(text.Length - 600);
        }
        catch (Exception) { return null; } // written to on Revit's thread at this moment; ask again later
    }
}

/// <summary>One step's time cap: <see cref="Hit"/> is set by the step's timer only while the step is still running.</summary>
internal sealed class StepLimit
{
    private readonly object _gate = new();
    private bool _done, _hit;

    public bool Hit { get { lock (_gate) return _hit; } }

    private string? _reason;

    /// <summary>What a stopped snippet says when this cap stopped it (null: the plain "stopped on request").</summary>
    public string? Reason { get { lock (_gate) return _reason; } init => _reason = value; }

    /// <summary>From the timer: marks the cap as hit unless the step has already finished. True when it did.</summary>
    public bool TryHit() { lock (_gate) { if (_done) return false; _hit = true; return true; } }

    /// <summary>Like <see cref="TryHit()"/>, with its own reason (the user started working in Revit). The first hit's reason stays.</summary>
    public bool TryHit(string reason) { lock (_gate) { if (_done || _hit) return false; _hit = true; _reason = reason; return true; } }

    /// <summary>From the step, when it ends: later timer callbacks do nothing.</summary>
    public void Finish() { lock (_gate) _done = true; }
}

public static class Jobs
{
    private static readonly object Gate = new();
    private static readonly List<Job> Recent = [];
    private static int _next;

    /// <summary>The job Revit is running right now, if any.</summary>
    public static Job? Running { get; internal set; }

    /// <summary>
    /// True when the user (through cancel_job, or Skip step or Stop on the chat's job card) asked the running job to stop.
    /// Long loops should check it.
    /// </summary>
    public static bool CancelRequested => Running is { } job && (job.CancelRequested || job.Limit?.Hit == true || JobControl.Tool?.Halting == true);

    /// <summary>Why the running job is being stopped, when its time cap says so (null: stopped on request, or not at all).</summary>
    public static string? StopReason => Running is { CancelRequested: false, Limit: { Hit: true, Reason: { } reason } } ? reason : null;

    /// <summary>
    /// From a tool's Execute: the running job when the tool may hand it on by setting <see cref="Job.Continuation"/> (each
    /// later step its own Revit API call, so Revit stays responsive; the job's result is the continuation's). Null when
    /// the tool was not called in a way that allows it (from a recipe, a quick tool or another tool).
    /// </summary>
    internal static Job? CanContinue(string tool) => Running is { CanContinue: true } job && job.Tool == tool && job.Continuation is null ? job : null;

    /// <summary>The job's whole result: the first Revit call's, or, when the tool handed on, the continuation's.</summary>
    internal static async Task<ToolResult> Follow(Job job, Task<ToolResult> first)
    {
        var result = await first.ConfigureAwait(false);
        if (job.Continuation is not { } rest) return result;
        ToolResult end;
        try { end = await rest.ConfigureAwait(false); }
        catch (Exception)
        {
            try { job.AfterContinuation?.Invoke(ToolResult.Error("The step ended with an error.")); } catch (Exception) { }
            throw;
        }
        return job.AfterContinuation is { } after ? after(end) : end;
    }

    /// <summary>Sets the running job's progress line, shown by wait_for_job.</summary>
    public static void Report(string text)
    {
        if ((Running ?? Stepping) is { } job) job.ProgressText = text;
    }

    /// <summary>The read going on in steps (<see cref="Job.ReadsInSteps"/>) while it lets other calls in; null when none.</summary>
    internal static volatile Job? Stepping;

    /// <summary>The running call handed on to a read in steps: Revit is free for other calls until its next step.</summary>
    internal static void LetOthersIn(Job job)
    {
        if (!job.ReadsInSteps || job.Continuation is not { } rest) return;
        Stepping = job;
        if (Running == job) Running = null;
        _ = rest.ContinueWith(_ => { if (Stepping == job) Stepping = null; }, TaskScheduler.Default);
    }

    /// <summary>
    /// Creates a job unless one is still queued or running (two calls sent at once would otherwise both queue, and the
    /// second would wait behind the first). Returns null and the job in the way when busy.
    /// </summary>
    internal static Job? TryCreate(string tool, out Job? busyWith)
    {
        lock (Gate)
        {
            busyWith = Recent.LastOrDefault(InTheWay);
            if (busyWith is not null) return null;
            return Create(tool);
        }
    }

    /// <summary>
    /// How long a job may stay created but never handed to Revit (its task not set) before it counts as lost: that gap is
    /// normally a few microseconds, so a job still there after this was cut off by an exception or an update switch.
    /// </summary>
    internal static readonly TimeSpan LostAfter = TimeSpan.FromSeconds(30);

    /// <summary>
    /// True when the job keeps other calls waiting: queued or running, not dropped. A job dropped before it started
    /// (cancel_job, an update switch) or lost before it reached Revit never does (bug 87: one such job refused every call).
    /// </summary>
    internal static bool InTheWay(Job j) => InTheWay(j, DateTime.UtcNow);

    internal static bool InTheWay(Job j, DateTime now)
    {
        if (j.Abandoned) return false;
        if (j.ReadsInSteps && j.Continuation is not null && j.Started is not null) return false; // other calls run between its steps
        if (j.Task is null)
        {
            if (now - j.Queued < LostAfter) return true;
            j.FailBeforeStart("The call never reached Revit (it was cut off, for example by an update switch).");
            return false;
        }
        return !j.Task.IsCompleted;
    }

    /// <summary>
    /// Drops every job still waiting for Revit, with <paramref name="why"/> as its answer. Called when this core stops
    /// (an update switch): its dispatcher stops with it, so a queued job would otherwise wait for ever (bug 87).
    /// </summary>
    internal static int DropQueued(string why)
    {
        List<Job> all;
        lock (Gate) all = Recent.ToList();
        return Drop(all, why);
    }

    /// <summary>Drops those of <paramref name="jobs"/> that have not started; the number dropped.</summary>
    internal static int Drop(IEnumerable<Job> jobs, string why)
    {
        var dropped = 0;
        foreach (var job in jobs)
        {
            if (job.Started is not null || job.Abandoned) continue;
            job.DropReason = why;
            if (job.TryAbandon()) dropped++;
            else job.DropReason = null;
        }
        return dropped;
    }

    internal static Job Create(string tool)
    {
        lock (Gate)
        {
            var job = new Job { Id = ++_next, Tool = tool };
            Recent.Add(job);
            if (Recent.Count > 60) Recent.RemoveAt(0);
            return job;
        }
    }

    public static Job? Find(int? id)
    {
        lock (Gate) return id is { } n ? Recent.FirstOrDefault(j => j.Id == n) : Recent.LastOrDefault();
    }

    /// <summary>
    /// The job wait_for_job means when it names none (bug 172): the caller's own latest call whose result it hasn't had
    /// yet, else its own latest call. Before, it was the latest call of anyone's: with parallel chat jobs a job got another
    /// job's result, or its own result again, poll after poll (11 of 58 polls in two of the 30 Dec jobs).
    /// </summary>
    public static Job? FindFor(string? owner)
    {
        lock (Gate)
        {
            var mine = Recent.Where(j => j.Owner == owner).ToList();
            return mine.LastOrDefault(j => !j.Delivered) ?? mine.LastOrDefault();
        }
    }

    internal static string Describe(Job job)
    {
        var state = job.Task?.IsCompleted == true ? "finished" : job.Started is null ? "waiting for Revit" : "running";
        return $"job {job.Id} ({job.Tool}, {state}, {Duration(job.Elapsed)})";
    }

    internal static string Duration(TimeSpan t) =>
        t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min {t.Seconds} s" : $"{Math.Max(0, (int)t.TotalSeconds)} s";

    /// <summary>The answer for a call that can't run because another job is: what is running and what to do.</summary>
    internal static ToolResult Busy(Job? running) => ToolResult.Error(
        (running is null
            ? "Revit is busy finishing an earlier request."
            : $"Revit is still running {Describe(running)}.{(running.Progress() is { } p ? $" Progress: {p}" : "")}") +
        " Call wait_for_job to wait for it and get its result, or cancel_job to ask it to stop. Don't send other model work meanwhile.");

    /// <summary>A job's state as a tool result: its own result once finished, otherwise how it is getting on.</summary>
    internal static ToolResult Status(Job job)
    {
        if (job.Task is { IsCompleted: true } done)
        {
            if (done.IsCanceled) return ToolResult.Error($"Job {job.Id} ({job.Tool}) was {(job.DropReason is { } reason ? "dropped before Revit started it: " + reason : "cancelled before Revit started it.")} Nothing was changed; call it again if it is still needed.");
            if (done.IsFaulted) return ToolResult.Error($"Job {job.Id} ({job.Tool}) failed: {done.Exception?.GetBaseException().Message}");
            var r = done.Result;
            return r with { Text = $"Job {job.Id} ({job.Tool}) finished after {Duration(job.Elapsed)}{(job.CancelRequested ? " (stop was requested)" : "")}:\n{r.Text}" };
        }
        if (job.Abandoned)
            return ToolResult.Error($"Job {job.Id} ({job.Tool}) was dropped before Revit started it{(job.DropReason is { } why ? ": " + why : ".")} Nothing was changed; call it again if it is still needed.");
        return ToolResult.Ok(new
        {
            job = job.Id, tool = job.Tool,
            status = job.Started is null ? "waiting for Revit to start it" : "running",
            elapsed = Duration(job.Elapsed),
            stopRequested = job.CancelRequested ? true : (bool?)null,
            progress = job.Progress(),
            next = "Call wait_for_job again to keep waiting. Revit can't take other model work until it finishes.",
        });
    }
}

/// <summary>Waits for a job started by an earlier call and returns its result. Answered by the bridge, not Revit's thread.</summary>
public sealed class WaitForJobTool : IRevitTool
{
    public string Name => "wait_for_job";
    public string Description =>
        "Get the result of a long tool call that was still running when its call returned (it said 'still running as job N'), " +
        "or see what Revit is busy with. Waits up to wait_seconds for the job to finish, then returns its result, or its " +
        "progress so far if it is still running. Call again to keep waiting.";
    public string PropertiesJson => """
    {
      "job_id": {"type": "integer", "description": "The job number. Default: the latest job."},
      "wait_seconds": {"type": "integer", "description": "How long to wait for it to finish, 0-50 (default 40)."}
    }
    """;
    public string[] Required => [];
    public bool ModifiesModel => false;

    public ToolResult Execute(UIApplication app, ToolArgs args) => Answer(args, Pick(args, null));

    private static Job? Pick(ToolArgs args, string? owner) => args.OptLong("job_id") is { } id ? Jobs.Find((int)id) : Jobs.FindFor(owner);

    internal static ToolResult Answer(ToolArgs args, Job? job)
    {
        if (job is null) return ToolResult.Ok(new { status = "no jobs", note = "No tool call of yours has run in this Revit session yet (or that job number is too old)." });
        // Asked for no job in particular, and its own last call's result was given already: say so, not the result again.
        if (args.OptLong("job_id") is null && job.Delivered && job.Task is { IsCompleted: true })
            return ToolResult.Ok(new
            {
                status = "nothing of yours is running",
                note = $"Your last call, job {job.Id} ({job.Tool}), finished {Duration(DateTime.UtcNow - (job.Finished ?? DateTime.UtcNow))} ago and its result was already given to you. Go on with your next step.",
            });
        var status = Jobs.Status(job);
        if (job.Task is { IsCompleted: true }) job.Delivered = true;
        return status;
    }

    private static string Duration(TimeSpan t) => Jobs.Duration(t);

    internal static async Task<ToolResult> AnswerAsync(ToolArgs args, CancellationToken ct, string? owner = null)
    {
        var job = Pick(args, owner);
        if (job?.Task is { IsCompleted: false } task)
        {
            var wait = Math.Max(0, Math.Min(50, (int)(args.OptLong("wait_seconds") ?? 40)));
            try { await System.Threading.Tasks.Task.WhenAny(task, System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(wait), ct)).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        return Answer(args, job);
    }
}

/// <summary>Asks the running (or queued) job to stop. Answered by the bridge, not Revit's thread.</summary>
public sealed class CancelJobTool : IRevitTool
{
    public string Name => "cancel_job";
    public string Description =>
        "Ask a long-running tool call to stop. A job still waiting for Revit is dropped. A running one stops at its next " +
        "check: batch tools stop between items (what is done so far is kept as one Undo step), and run_revit_code / " +
        "run_revit_query_code stop at the next step of any loop or lambda (checks are added to the code by themselves). Revit itself can't be interrupted in the middle of " +
        "one API call (a regeneration, a big boolean), so that part always runs to the end.";
    public string PropertiesJson => """
    {
      "job_id": {"type": "integer", "description": "Default: the running job."}
    }
    """;
    public string[] Required => [];
    public bool ModifiesModel => false;

    public ToolResult Execute(UIApplication app, ToolArgs args) => Cancel(args);

    internal static ToolResult Cancel(ToolArgs args)
    {
        var job = args.OptLong("job_id") is { } id ? Jobs.Find((int)id) : Jobs.Running ?? Jobs.Find(null);
        if (job is null || job.Task is { IsCompleted: true } || job.Abandoned)
            return ToolResult.Ok(new { status = "nothing to cancel", job = job?.Id });
        job.CancelRequested = true;
        if (job.TryAbandon())
            return ToolResult.Ok(new { status = "dropped before it started", job = job.Id, tool = job.Tool });
        return ToolResult.Ok(new
        {
            status = "stop requested", job = job.Id, tool = job.Tool, elapsed = Jobs.Duration(job.Elapsed),
            note = "It stops at its next check. Call wait_for_job to see when it has stopped and what it kept.",
        });
    }
}
