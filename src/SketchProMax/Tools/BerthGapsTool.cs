using Autodesk.Revit.UI;

namespace SketchProMax.Tools;

/// <summary>
/// berth_gaps: what each berth lacks against the other berths of the model, in one call with no code (bug 183). Every
/// berth's list is kept; a later call reads only what changed since. Returns only the differences, ready to give to jobs.
/// </summary>
public sealed class BerthGapsTool : IRevitTool
{
    public const string ToolName = "berth_gaps";

    public string Name => ToolName;
    public string Description =>
        "What a berth lacks against the other berths of this model, with no code: kinds of element (by category and type, " +
        "allowing for the berth's length: blinding, cement stabilised sand, tie-downs, crane rail items, fenders...) missing " +
        "or far too few, placed items spaced or set back differently along the quay, and per sheet series the views, tag " +
        "types, dimensions, spot levels, schedules and text notes the same sheet of the other berths has. Elements are " +
        "matched to berths by their 'Berth Number'. Call it once at the start of a submission and again at the end; it reads " +
        "in short steps, keeps every berth's list, and later calls read only what changed. Returns only the differences, " +
        "with a ready task per berth. Read-only.";
    public string PropertiesJson => """
    {
      "berths": {"type": "array", "items": {"type": "integer"}, "description": "The berths to check (default: the job's own berths, else every berth). Every berth of the model is compared with."},
      "inventory": {"type": "boolean", "description": "true: instead of the differences, list each sheet of these berths with its views and, per view, the tags, dimensions, spot levels and text notes it has, by type. From the kept list, so only what changed is read: use it instead of writing code that counts annotations per view or sheet."}
    }
    """;
    public string[] Required => [];
    public bool ModifiesModel => false;

    public ToolResult Execute(UIApplication app, ToolArgs args)
    {
        var doc = app.ActiveUIDocument?.Document;
        if (doc is null) return ToolResult.Error("No model is open.");
        var berths = args.LongList("berths").Select(b => (int)b).Where(b => b > 0).Distinct().ToList();
        string? from = null;
        if (berths.Count == 0 && Bridge.Jobs.Running?.Owner is { Length: > 0 } owner && Chat.ChatJobs.BerthsOf(owner) is { Count: > 0 } own)
        {
            berths = own;
            from = $"berths {string.Join(", ", own)} from this job's task";
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        if (Bridge.Jobs.CanContinue(Name) is { } job)
        {
            var chat = Bridge.Approvals.Call?.Chat;
            job.ReadsInSteps = true; // the other jobs' calls run between its steps
            job.Continuation = InSteps(job, chat, berths, from, args.OptBool("inventory"));
            Bridge.Jobs.Report("Comparing the berths");
            return ToolResult.Ok(new
            {
                status = "comparing", job = job.Id,
                next = $"The berths are read in short steps and Revit stays usable meanwhile. Call wait_for_job (job_id {job.Id}) for the differences.",
            });
        }
        var run = new BerthGaps.Run(doc);
        run.Step(doc, int.MaxValue);
        var contents0 = run.Finish();
        return args.OptBool("inventory") ? Inventory(run, berths, from, clock.Elapsed) : Answer(contents0, run, berths, from, clock.Elapsed);
    }

    private static ToolResult Inventory(BerthGaps.Run run, List<int> berths, string? from, TimeSpan took)
    {
        var chosen = berths.Count > 0 ? berths : run.Views.Select(v => v.Berth).Distinct().OrderBy(b => b).ToList();
        return ToolResult.Ok(new
        {
            berths = chosen,
            berthsFrom = from,
            read = run.Full ? $"every berth read ({run.Read:N0} elements) in {took.TotalSeconds:0} s; kept, so the next call reads only what changed"
                            : $"only what changed since the last call ({run.Read:N0} elements) in {took.TotalSeconds:0.0} s",
            sheets = BerthInventoryMath.Sheets(run.Views, run.Notes.Select(n => (n.Owner, n.What)), chosen),
            note = "Counts are of annotations owned by each view (tags, dimensions, spot levels, text notes), by family and type.",
        });
    }

    private static async Task<ToolResult> InSteps(Bridge.Job job, Bridge.JobControl? chat, List<int> berths, string? from, bool inventory)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var (contents, run) = await BerthGaps.InSteps(() => job.CancelRequested || chat?.Halting == true, Bridge.Jobs.Report, ToolName).ConfigureAwait(false);
            if (contents is null || run is null) return ToolResult.Error($"{CancelPoint.Stopped}. The berths were not compared.");
            return inventory ? Inventory(run, berths, from, clock.Elapsed) : Answer(contents, run, berths, from, clock.Elapsed);
        }
        catch (Exception ex) { return ToolResult.Error($"The berth comparison stopped ({ex.GetType().Name}: {ex.Message})."); }
        finally
        {
            job.Finished = DateTime.UtcNow;
            if (Bridge.Jobs.Running == job) Bridge.Jobs.Running = null;
        }
    }

    private static ToolResult Answer(SubmissionFormatTool.Contents contents, BerthGaps.Run run, List<int> berths, string? from, TimeSpan took)
    {
        var all = contents.Model.Select(b => b.Number).Union(contents.Sheets.Select(b => b.Number)).OrderBy(b => b).ToList();
        var checkedBerths = berths.Count > 0 ? berths : all;
        if (contents.Model.Count < 3)
            return ToolResult.Ok(new
            {
                berthsFound = all,
                note = $"Fewer than three berths have elements with '{BerthCompleteness.Parameter}', so there is nothing to compare the berths with.",
            });
        var issues = contents.Issues(checkedBerths);
        return ToolResult.Ok(new
        {
            berths = checkedBerths,
            berthsFrom = from,
            comparedWith = all,
            read = run.Full ? $"every berth read ({run.Read:N0} elements) in {took.TotalSeconds:0} s; kept, so the next call reads only what changed"
                            : $"only what changed since the last call ({run.Read:N0} elements) in {took.TotalSeconds:0.0} s",
            differences = issues.Count,
            byBerth = checkedBerths.Select(b => new
            {
                berth = b,
                gaps = issues.Where(i => SubmissionPlan.BerthOf(i) == b).Select(i => new { check = i.Check, sheet = i.Sheet, problem = i.Problem, fix = i.Fix }).Take(60).ToList(),
                task = SubmissionPlan.GapsText(issues, b) is { Length: > 0 } t ? $"Berth {b}: make it complete against the other berths of this model.{t}" : null,
            }).Where(x => x.gaps.Count > 0).ToList(),
            note = issues.Count == 0
                ? "Nothing the other berths have is missing or placed differently in these berths."
                : "Give each berth's task to its job (or do it), then call berth_gaps again: it reads only what changed.",
        });
    }
}
