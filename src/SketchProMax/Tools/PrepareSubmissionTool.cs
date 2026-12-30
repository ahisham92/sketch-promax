using System.IO;
using Autodesk.Revit.UI;

namespace SketchProMax.Tools;

/// <summary>
/// prepare_submission: "prepare the submission" as one run with a fixed plan (SubmissionPlan). action=plan keeps the
/// run for this model (berths, the berth done first, the marks so far) and gives the jobs to start: the first berth
/// alone, then the others at once, each with the same fixed stages; action=mark is how a job records a stage;
/// action=status is the one progress list, from the marks and the format check of the model (a stage is done only when
/// both agree), with what the main chat does next. Reads the model only; the run is kept in
/// %APPDATA%\SketchProMax\submissions\&lt;model&gt;.json, so asking again carries on and never starts from zero.
/// </summary>
public sealed class PrepareSubmissionTool : IRevitTool
{
    public const string ToolName = "prepare_submission";

    public string Name => ToolName;
    public string Description =>
        "Prepare a drawing submission in one go, with one fixed plan for every submission. Call it FIRST when the user asks to " +
        "prepare, make or finish a submission (one or more berths), before planning anything yourself. action=plan (berths, " +
        "first: the berth done first, default the first one asked) keeps the run for this model, carrying on with what an " +
        "earlier run already did, and returns the fixed stages (sheets and views, drawing look, tags, dimensions and levels, " +
        "schedules, title block and key plan, notes and references, final check) with the jobs to start: jobs.first is the " +
        "first berth alone, so the user sees it and its way of working is kept; jobs.rest are the other berths, started at " +
        "once when the first is finished, each replaying the first one's steps. The user is never waited for. action=mark " +
        "(from a job: berth, stage, state done/failed/open, note) records a stage. action=status (berths optional) is the one " +
        "progress list: per berth each stage done, open (with the lines the format check still lists), failed or to do, and " +
        "next: what to do now. A stage is done only when its job marked it AND the format check finds nothing open for it. " +
        "action=show gives the fixed stages only. status reads the model's sheets (about a minute in a big model); check=false " +
        "gives the marks alone. Changes nothing in the model.";
    public string PropertiesJson => """
    {
      "action": {"type": "string", "enum": ["show", "plan", "mark", "status"], "description": "Default status when a run exists, else show."},
      "berths": {"type": "array", "items": {"type": "integer"}, "description": "plan: the berths of the submission. status: the berths to list (default every berth of the run)."},
      "first": {"type": "integer", "description": "plan: the berth finished first for the user to see (default the first of berths)."},
      "berth": {"type": "integer", "description": "mark: the berth."},
      "stage": {"type": "string", "description": "mark: the stage key (sheets, look, tags, dims, schedules, titleblock, notes, review)."},
      "state": {"type": "string", "enum": ["done", "failed", "open"], "description": "mark: done (it holds), failed (could not finish, say why in note) or open (take the mark off). Default done."},
      "note": {"type": "string", "description": "mark: what was done, or why it failed, in one line."},
      "check": {"type": "boolean", "description": "status: false to skip reading the model (marks only). Default true."},
      "restart": {"type": "boolean", "description": "plan: true to forget the earlier run's marks (only when the user asks to start again)."}
    }
    """;
    public string[] Required => [];
    public bool ModifiesModel => false;

    private static readonly object Gate = new();

    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SketchProMax", "submissions");

    private static string FileOf(string modelKey) => Path.Combine(Folder, modelKey + ".json");

    private static SubmissionPlan.Run? Read(string modelKey)
    {
        try { return File.Exists(FileOf(modelKey)) ? SubmissionPlan.Load(File.ReadAllText(FileOf(modelKey))) : null; }
        catch (System.IO.IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static void Write(string modelKey, SubmissionPlan.Run run)
    {
        Directory.CreateDirectory(Folder);
        var path = FileOf(modelKey);
        File.WriteAllText(path + ".tmp", SubmissionPlan.Save(run));
        if (File.Exists(path)) File.Delete(path);
        File.Move(path + ".tmp", path);
    }

    private static object Stages() => SubmissionPlan.Stages.Select((s, i) => new { step = i + 1, stage = s.Key, title = s.Title, how = s.How, tools = s.Tools }).ToList();

    public ToolResult Execute(UIApplication app, ToolArgs args)
    {
        var doc = app.ActiveUIDocument?.Document;
        var action = (args.OptString("action") ?? "").Trim().ToLowerInvariant();
        if (action == "show" || (action.Length == 0 && doc is null))
            return ToolResult.Ok(new { stages = Stages(), note = "The same plan for every submission. action=plan with the berths starts or carries on a run." });
        if (doc is null) return ToolResult.Error("No model is open.");
        var key = Checks.ModelKey(doc);
        var now = DateTime.UtcNow;
        var berths = args.LongList("berths").Select(b => (int)b).Where(b => b > 0).Distinct().ToList();
        if (berths.Count == 0 && args.OptLong("berth") is > 0 and var one && action != "mark") berths.Add((int)one);

        switch (action.Length == 0 ? "status" : action)
        {
            case "plan":
            {
                var firstAsked = args.OptLong("first") is > 0 and var f ? (int)f : (int?)null;
                if (berths.Count == 0 && firstAsked is null) return ToolResult.Error("Give berths: the berth numbers of the submission.");
                SubmissionPlan.Run run;
                bool carried;
                lock (Gate)
                {
                    var earlier = args.OptBool("restart") ? null : Read(key);
                    carried = earlier is { Marks.Count: > 0 };
                    run = SubmissionPlan.Start(earlier, berths, firstAsked, now);
                    Write(key, run);
                }
                var rows = SubmissionPlan.Progress(run, null);
                var rest = SubmissionPlan.Order(run).Where(b => b != run.First && !SubmissionPlan.BerthDone(rows, b)).ToList();
                // At the start: what each berth lacks against the other berths of the model (bug 182), so it goes into the
                // berth's job from the first step and no one has to remind it. Read in short steps from the chat; every berth's
                // list is kept, and later runs read only what changed.
                if (Bridge.Jobs.CanContinue(Name) is { } planJob)
                {
                    var chat = Bridge.Approvals.Call?.Chat;
                    planJob.ReadsInSteps = true;
                    planJob.Continuation = PlanInSteps(planJob, chat, run, rows, rest, carried);
                    Bridge.Jobs.Report("Comparing the berths");
                    return ToolResult.Ok(new
                    {
                        status = "comparing the berths", job = planJob.Id,
                        next = $"The berths are compared with each other in short steps (Revit stays usable). Call wait_for_job (job_id {planJob.Id}) for the plan and its jobs.",
                    });
                }
                return Planned(run, rows, rest, carried, SubmissionFormatTool.Complete(doc)?.Issues(run.Berths) ?? []);
            }
            case "mark":
            {
                var b = (int)(args.OptLong("berth") ?? 0);
                if (b <= 0) return ToolResult.Error("Give berth: the berth number.");
                var stage = args.OptString("stage") ?? "";
                lock (Gate)
                {
                    var run = Read(key);
                    if (run is null) return ToolResult.Error("No submission run for this model: the main chat starts one with action=plan.");
                    var refused = SubmissionPlan.SetMark(run, b, stage, args.OptString("state") ?? "done", args.OptString("note") ?? "", now);
                    if (refused is not null) return ToolResult.Error(refused);
                    Write(key, run);
                }
                return ToolResult.Ok(new
                {
                    berth = b, stage = SubmissionPlan.StageOf(stage)!.Key, marked = (args.OptString("state") ?? "done").ToLowerInvariant(),
                    next = "Go on with the next stage of the plan. The progress list counts a stage done only when the format check also finds nothing open for it.",
                });
            }
            case "status":
            {
                var run = Read(key);
                if (run is null) return ToolResult.Ok(new { run = false, stages = Stages(), note = "No submission run for this model yet: call action=plan with the berths." });
                var list = berths.Count > 0 ? berths.Where(run.Berths.Contains).ToList() : run.Berths;
                if (!args.OptBool("check", true)) return Status(run, list, null);
                // From the chat: the format check reads in short steps, each its own Revit API call (bug 164).
                if (Bridge.Jobs.CanContinue(Name) is { } job)
                {
                    var chat = Bridge.Approvals.Call?.Chat;
                    job.ReadsInSteps = true; // the other jobs' calls run between its steps (bug 176)
                    job.Continuation = StatusInSteps(job, chat, run, list);
                    Bridge.Jobs.Report("Format check: listing the sheets");
                    return ToolResult.Ok(new
                    {
                        status = "checking", job = job.Id,
                        next = $"The progress list is checked against the model in short steps, and Revit stays usable meanwhile. Call wait_for_job (job_id {job.Id}) for it.",
                    });
                }
                return Status(run, list, SubmissionFormatTool.Read(doc, list), SubmissionFormatTool.Complete(doc));
            }
            default:
                return ToolResult.Error("action is show, plan, mark or status.");
        }
    }

    /// <summary>The plan's answer, with each berth's gaps against the other berths in its job's task. Needs no Revit.</summary>
    private static ToolResult Planned(SubmissionPlan.Run run, List<SubmissionPlan.Row> rows, List<int> rest, bool carried, List<SubmissionFormat.Issue> gaps)
    {
        string Task(int b) => SubmissionPlan.Task(run, b) + SubmissionPlan.GapsText(gaps, b);
        return ToolResult.Ok(new
                {
                    berths = SubmissionPlan.Order(run),
                    first = run.First,
                    carriedOn = carried ? $"An earlier run of this model is kept: {run.Marks.Count(m => m.Value.State == "done")} stage(s) already marked done. Build on them; nothing is redone." : null,
                    stages = Stages(),
                    jobs = new
                    {
                        first = SubmissionPlan.BerthDone(rows, run.First) ? null : new
                        {
                            title = SubmissionPlan.Title(run.First, true), task = Task(run.First), done_when = SubmissionPlan.DoneWhen(run.First), kind = "everyday",
                            single = $"Berth {run.First} is finished first and alone, so the user sees it and the other berths replay its way of working.",
                        },
                        rest = rest.Select(b => new { title = SubmissionPlan.Title(b, false), task = Task(b), done_when = SubmissionPlan.DoneWhen(b), kind = "everyday" }).ToList(),
                    },
                    progress = SubmissionPlan.Lines(run, rows),
                    againstOtherBerths = gaps.Count > 0
                        ? gaps.Take(60).Select(i => new { berth = SubmissionPlan.BerthOf(i), sheet = i.Sheet, check = i.Check, problem = i.Problem, fix = i.Fix }).ToList()
                        : null,
                    againstOtherBerthsNote = gaps.Count > 0 ? $"{gaps.Count} thing(s) the other berths have that these berths lack or have differently: each is in its berth's job task (stage model and the sheet stages)." : null,
                    next = SubmissionPlan.Next(run, rows, AnyOpen()),
                });
    }

    private static async Task<ToolResult> PlanInSteps(Bridge.Job job, Bridge.JobControl? chat, SubmissionPlan.Run run, List<SubmissionPlan.Row> rows, List<int> rest, bool carried)
    {
        try
        {
            var contents = await SubmissionFormatTool.CompleteInStep(() => job.CancelRequested || chat?.Halting == true).ConfigureAwait(false);
            return Planned(run, rows, rest, carried, contents?.Issues(run.Berths) ?? []);
        }
        finally
        {
            job.Finished = DateTime.UtcNow;
            if (Bridge.Jobs.Running == job) Bridge.Jobs.Running = null;
        }
    }

    /// <summary>The status answer: the progress list, checked against <paramref name="sheets"/> when read. Needs no Revit.</summary>
    private static ToolResult Status(SubmissionPlan.Run run, List<int> list, List<SubmissionFormat.Sheet>? sheets, SubmissionFormatTool.Contents? contents = null)
    {
        List<SubmissionFormat.Issue>? issues = null;
        var notRead = new HashSet<int>();
        if (sheets is not null)
        {
            issues = SubmissionFormat.Check(sheets, list);
            // At the end too: nothing the other berths have may be missing (bug 182).
            if (contents is not null) issues.AddRange(contents.Issues(list));
            foreach (var s in sheets.Where(s => s.Views.Any(v => v.NotJudged)))
                if (SubmissionFormat.Parse(s.Number) is { Berth: > 0 } at) notRead.Add(at.Berth);
        }
        var shown = new SubmissionPlan.Run { Berths = list, First = run.First, Started = run.Started, Marks = run.Marks };
        if (!list.Contains(run.First)) shown.First = list.FirstOrDefault();
        var rows = SubmissionPlan.Progress(shown, issues, notRead);
        return ToolResult.Ok(new
        {
            first = run.First,
            progress = SubmissionPlan.Lines(shown, rows),
            open = issues?.Where(i => list.Contains(SubmissionPlan.BerthOf(i))).Select(i => new { berth = SubmissionPlan.BerthOf(i), sheet = i.Sheet, check = i.Check, problem = i.Problem, fix = i.Fix }).Take(60).ToList(),
            notReadYet = notRead.Count > 0 ? $"NOT COMPLETE: views of berth(s) {string.Join(", ", notRead.OrderBy(x => x))} are not read yet; call status again." : null,
            modelChecked = issues is not null,
            next = SubmissionPlan.Next(shown, rows, AnyOpen()),
        });
    }

    /// <summary>The chat's status with its format check as the job's continuation; ends the job.</summary>
    private static async Task<ToolResult> StatusInSteps(Bridge.Job job, Bridge.JobControl? chat, SubmissionPlan.Run run, List<int> list)
    {
        try
        {
            var reader = await SubmissionFormatTool.ReadInSteps(list, () => job.CancelRequested || chat?.Halting == true, ToolName).ConfigureAwait(false);
            if (reader is null) return ToolResult.Error($"{CancelPoint.Stopped}. The progress check did not finish.");
            var contents = await SubmissionFormatTool.CompleteInStep(() => job.CancelRequested || chat?.Halting == true).ConfigureAwait(false);
            return Status(run, list, reader.Result, contents);
        }
        catch (Exception ex)
        {
            return ToolResult.Error($"The progress check stopped ({ex.GetType().Name}: {ex.Message}).");
        }
        finally
        {
            job.Finished = DateTime.UtcNow;
            if (Bridge.Jobs.Running == job) Bridge.Jobs.Running = null;
        }
    }

    /// <summary>A berth's submission job is still running or waiting in the shown chat.</summary>
    private static bool AnyOpen()
    {
        try
        {
            return Chat.ChatJobs.Board?.Snapshot().Any(j => j.Open && j.Title.StartsWith("Berth ", StringComparison.OrdinalIgnoreCase)
                && j.Title.IndexOf("submission", StringComparison.OrdinalIgnoreCase) >= 0) == true;
        }
        catch (Exception) { return false; }
    }
}
