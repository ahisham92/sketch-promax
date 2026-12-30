using System.Text.Json;
using System.Text.Json.Serialization;

namespace SketchProMax.Tools;

/// <summary>
/// "Prepare the submission" in one go (the owner, 2026-12-30: "preparing the submission did not do as we need, the
/// submission needs tags and stuff, it feels like we are re-inventing the wheel"). Every submission follows the same
/// fixed plan: the same stages in the same order for every berth (sheets and views, drawing look, tags, dimensions,
/// schedules, title block and key plan, notes, final check). One berth is finished first, so the user sees it and its
/// way of working is kept; then the other berths replay that way, while the user looks (never a wait for approval).
/// One progress list covers every berth: a stage is done only when its job marked it done AND the format check
/// (SubmissionFormat.Check) finds nothing open for it, so the list says what the model says, not what a job claims.
/// The plan is kept per model, so asking again carries on from where it stopped instead of starting from zero.
/// No Revit here (the tests compile it).
/// </summary>
internal static class SubmissionPlan
{
    /// <summary>
    /// One stage of the fixed plan. <paramref name="Checks"/>: the format check's lines (SubmissionFormat.Issue.Check)
    /// that belong to it; "*" = every line of the berth (the final check). <paramref name="How"/>: what the job does.
    /// </summary>
    internal sealed record Stage(string Key, string Title, string[] Checks, string How, string[] Tools);

    public static readonly Stage[] Stages =
    [
        new("model", "Model complete against the other berths", ["Model"],
            "Before the drawings: everything the other berths of the model have, this berth has too (bug 182). The plan's " +
            "modelGaps and submission_format (action=check) list each kind of element this berth lacks or has far too few " +
            "of for its length (blinding, cement stabilised sand, tie-downs, crane rail items, fenders, ladders...), and items " +
            "spaced or set back differently. Model each from a finished berth (copy and adapt), or note why this berth differs.",
            ["submission_format", "borrow_elements", "copy_from_file", "place_family_instances", "move_copy_rotate"]),
        new("sheets", "Sheets and views", ["Sheets", "Completeness", "Names", "Views", "Scale", "Fit"],
            "Every sheet of submission_format (action=show, berth) exists with its number and name, and carries its views with " +
            "their titles on sheet and scales (one scale for the same views of the berth; a view too long takes the next standard " +
            "scale). Keep sheets and views that are already right; add only what is missing. Where an earlier berth is done, copy " +
            "its sheets and views (duplicate_view_to_location, copy_view_detailing) and change only the berth, parts and sections.",
            ["submission_format", "create_sheets", "place_views_on_sheet", "duplicate_view_to_location", "copy_view_detailing"]),
        new("look", "Drawing look", [],
            "Apply the drawing format to every view of the berth (match_drawing_format action=apply, then action=check and look " +
            "at each picture pair): templates, filters, colours, view titles and line weights as in the issued sets.",
            ["match_drawing_format"]),
        new("tags", "Tags", ["Tags"],
            "Tag every pile inside the matchlines with the tag family the issued plans use (hidden beyond a matchline); name " +
            "beams, slab thickenings, joints and furniture on the framing plans; name piles, bars and spirals in the sections " +
            "and pile details. No empty tag, none on top of another (arrange_tags action=fix_overlaps).",
            ["tag_elements_in_view", "arrange_tags", "add_keynote_tags"]),
        new("dims", "Dimensions and levels", ["Dimensions"],
            "Grid bubbles and the dimensions between grids both ways and overall; levels in the elevations and sections (top " +
            "and toe of piles, deck, water levels, dredge level); pile diameters in the details. Never a typed-over value.",
            ["dimension_grids", "dimension_elements", "add_spot_elevations"]),
        new("schedules", "Schedules", ["Schedules"],
            "The schedules of the format placed on their sheets (furniture on the overall layout, piles schedule with its " +
            "colour key on each piles plan, sheet pile wall schedule where the berth has one), filtered to this berth.",
            ["create_schedule", "format_schedule", "place_views_on_sheet"]),
        new("titleblock", "Title block and key plan", ["Key plan", "Title block"],
            "Title block filled on every sheet (title lines, stage and month, revision row, issue date written the same way " +
            "on every sheet), and the key plan switched to only this berth (and the part, on piles and framing plans).",
            ["fill_title_blocks", "set_parameters", "set_sheet_revisions"]),
        new("notes", "Notes and references", ["Cross-references", "Notes"],
            "The berth's notes legend, legend and tidal bar on the sheets; REFERENCE DRAWINGS and every note citing only " +
            "sheets that exist in this submission.",
            ["general_notes", "update_text_notes", "place_legend_on_sheets"]),
        new("review", "Final check, every sheet seen", ["*"],
            "submission_format (action=check, berths) lists nothing for the berth and has no NOT COMPLETE note; then look at " +
            "each sheet once as a drawing (capture_view_image) and fix what looks wrong before marking this done.",
            ["submission_format", "capture_view_image", "check_drawings"]),
    ];

    public static Stage? StageOf(string key) =>
        Stages.FirstOrDefault(s => string.Equals(s.Key, (key ?? "").Trim(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.Title, (key ?? "").Trim(), StringComparison.OrdinalIgnoreCase));

    // ---- The kept plan -------------------------------------------------------------------------------------------------

    internal sealed class Mark
    {
        [JsonPropertyName("state")] public string State { get; set; } = "done";
        [JsonPropertyName("note")] public string Note { get; set; } = "";
        [JsonPropertyName("at")] public DateTime At { get; set; }
    }

    /// <summary>A model's submission run: its berths, the one done first, and each berth's marked stages ("berth:stage").</summary>
    internal sealed class Run
    {
        [JsonPropertyName("berths")] public List<int> Berths { get; set; } = [];
        [JsonPropertyName("first")] public int First { get; set; }
        [JsonPropertyName("started")] public DateTime Started { get; set; }
        [JsonPropertyName("marks")] public Dictionary<string, Mark> Marks { get; set; } = [];

        public Mark? MarkOf(int berth, string stage) => Marks.TryGetValue($"{berth}:{stage}", out var m) ? m : null;
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string Save(Run run) => JsonSerializer.Serialize(run, Json);

    public static Run? Load(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonSerializer.Deserialize<Run>(text!); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// The run for <paramref name="berths"/>: an earlier run of this model keeps every mark it had (asking again carries
    /// on, never starts from zero) and gains the new berths. The berth done first is <paramref name="first"/> when given,
    /// else the earlier run's, else the first berth asked for.
    /// </summary>
    public static Run Start(Run? earlier, IEnumerable<int> berths, int? first, DateTime now)
    {
        var asked = berths.Where(b => b > 0).Distinct().ToList();
        var run = earlier ?? new Run { Started = now };
        foreach (var b in asked) if (!run.Berths.Contains(b)) run.Berths.Add(b);
        if (first is > 0 && !run.Berths.Contains(first.Value)) run.Berths.Insert(0, first.Value);
        if (first is > 0) run.First = first.Value;
        else if (run.First <= 0 || !run.Berths.Contains(run.First)) run.First = asked.Count > 0 ? asked[0] : run.Berths.FirstOrDefault();
        return run;
    }

    /// <summary>Marks a stage of a berth done, failed or open again (open removes the mark).</summary>
    public static string? SetMark(Run run, int berth, string stage, string state, string note, DateTime now)
    {
        var s = StageOf(stage);
        if (s is null) return $"There is no stage \"{stage}\". Stages: {string.Join(", ", Stages.Select(x => x.Key))}.";
        if (!run.Berths.Contains(berth)) return $"Berth {berth} is not in this submission ({string.Join(", ", run.Berths)}). Call action=plan with it first.";
        var st = (state ?? "done").Trim().ToLowerInvariant();
        if (st is not ("done" or "failed" or "open")) return "state is done, failed or open.";
        if (st == "open") run.Marks.Remove($"{berth}:{s.Key}");
        else run.Marks[$"{berth}:{s.Key}"] = new Mark { State = st, Note = (note ?? "").Trim(), At = now };
        return null;
    }

    // ---- The jobs ------------------------------------------------------------------------------------------------------

    /// <summary>The whole task of the job for <paramref name="berth"/> (it doesn't see the chat).</summary>
    /// <summary>The lines of a berth's job task that list what it lacks against the other berths (bug 182); "" when nothing.</summary>
    public static string GapsText(IEnumerable<SubmissionFormat.Issue> gaps, int berth)
    {
        var mine = gaps.Where(g => BerthOf(g) == berth).ToList();
        if (mine.Count == 0) return "";
        var lines = mine.Take(40).Select(g => $"- [{g.Check}] {g.Sheet}: {g.Problem} {g.Fix}");
        return $"\n\nAgainst the other berths of this model, Berth {berth} lacks or differs in these {mine.Count} thing(s); deal with each " +
               "(stage model for the model lines, the sheet stages for the rest) or say why this berth truly differs:\n" + string.Join("\n", lines) +
               (mine.Count > 40 ? $"\n- and {mine.Count - 40} more: submission_format action=check lists them all." : "");
    }

    public static string Task(Run run, int berth)
    {
        var lines = new List<string>
        {
            $"Prepare Berth {berth}'s submission drawings to the built-in format (submission_format action=show, berth={berth}), " +
            "following this fixed plan in this order. After each stage, mark it with prepare_submission (action=mark, " +
            $"berth={berth}, stage, state=done or failed, note: what you did in one line).",
        };
        for (var i = 0; i < Stages.Length; i++)
            lines.Add($"{i + 1}. {Stages[i].Title} (stage={Stages[i].Key}): {Stages[i].How}");
        lines.Add("Build on what is there: keep every sheet, view, tag and dimension that is already right and add or correct only what " +
            "the check lists; never delete and redo the berth's sheets. Before writing code for a stage, use a kept tool or code made " +
            "for that step (list_learned_tools, worked_code) or the steps of an earlier job on this model that did it; save new code " +
            "that worked (save_as_tool) so the next berths reuse it.");
        if (berth != run.First)
            lines.Add($"Berth {run.First} was done first with this same plan: replay that job's steps (\"Jobs already done on this model\"; " +
                "chat_jobs action=ask that job while it is still open) with only the berth number, its parts, its design sections and its " +
                "piles changed: the same tools in the same order, the same tag, dimension and text types, the same view titles.");
        lines.Add("Handle Revit pop-ups yourself and keep working; never stop to ask. A stage you could not finish after two tries is " +
            "marked failed with why, and you go on with the next one.");
        return string.Join("\n", lines);
    }

    public static string DoneWhen(int berth) =>
        $"submission_format (action=check, berths=[{berth}]) lists nothing and has no NOT COMPLETE note; prepare_submission " +
        $"(action=status, berths=[{berth}]) shows every stage of Berth {berth} done; each sheet was looked at once (capture_view_image).";

    public static string Title(int berth, bool first) => first ? $"Berth {berth} submission (first, to show)" : $"Berth {berth} submission";

    // ---- Progress ------------------------------------------------------------------------------------------------------

    internal sealed record Row(int Berth, string Stage, string Title, string State, int Open, string Note);

    /// <summary>The berth an issue of the format check belongs to: its sheet's berth, or "Berth n"; 0 for general sheets.</summary>
    public static int BerthOf(SubmissionFormat.Issue issue)
    {
        if (SubmissionFormat.Parse(issue.Sheet) is { } at) return at.Berth;
        var m = System.Text.RegularExpressions.Regex.Match(issue.Sheet ?? "", @"^Berth (\d+)$");
        return m.Success ? int.Parse(m.Groups[1].Value) : 0;
    }

    /// <summary>
    /// Every berth's stages: done (marked done and the check finds nothing open for it), open (n lines the check lists),
    /// failed (the job said so), or to do. <paramref name="issues"/> null: the model wasn't checked (marks only, said so).
    /// <paramref name="notRead"/>: berths whose views the check hasn't read yet, so their final check can't be done.
    /// </summary>
    public static List<Row> Progress(Run run, IReadOnlyList<SubmissionFormat.Issue>? issues, ISet<int>? notRead = null)
    {
        var rows = new List<Row>();
        foreach (var berth in Order(run))
        {
            var mine = issues?.Where(i => BerthOf(i) == berth).ToList();
            foreach (var s in Stages)
            {
                var open = mine is null ? 0 : s.Checks.Contains("*") ? mine.Count : mine.Count(i => s.Checks.Contains(i.Check));
                var mark = run.MarkOf(berth, s.Key);
                var pending = s.Checks.Contains("*") && notRead?.Contains(berth) == true;
                var state = mark?.State == "failed" ? "failed"
                    : open > 0 ? "open"
                    : mark?.State == "done" && !pending ? "done"
                    : mark?.State == "done" ? "checking"
                    : "to do";
                rows.Add(new(berth, s.Key, s.Title, state, open, mark?.Note ?? ""));
            }
        }
        return rows;
    }

    /// <summary>The first berth, then the others in order.</summary>
    public static List<int> Order(Run run) =>
        run.Berths.Where(b => b == run.First).Concat(run.Berths.Where(b => b != run.First).OrderBy(b => b)).ToList();

    public static bool BerthDone(IEnumerable<Row> rows, int berth) => rows.Where(r => r.Berth == berth).All(r => r.State == "done");

    /// <summary>The one progress list: a line per berth, its stages in order with ✓ done, ✗ failed, ✱ open lines, ○ to do.</summary>
    public static List<string> Lines(Run run, IReadOnlyList<Row> rows)
    {
        var lines = new List<string>();
        foreach (var berth in Order(run))
        {
            var mine = rows.Where(r => r.Berth == berth).ToList();
            var done = mine.Count(r => r.State == "done");
            var parts = mine.Select(r => r.State switch
            {
                "done" => "✓ " + r.Title,
                "failed" => "✗ " + r.Title + (r.Note.Length > 0 ? $" ({r.Note})" : ""),
                "open" => $"✱ {r.Title}: {r.Open} open",
                "checking" => "✱ " + r.Title + ": check not complete yet",
                _ => "○ " + r.Title,
            });
            lines.Add($"Berth {berth}{(berth == run.First ? " (first)" : "")}: {done} of {mine.Count} · " + string.Join(" · ", parts));
        }
        var all = rows.Count;
        lines.Add($"Overall: {rows.Count(r => r.State == "done")} of {all} stages done, {Order(run).Count(b => BerthDone(rows, b))} of {run.Berths.Count} berths finished.");
        return lines;
    }

    /// <summary>What the main chat does now, by where the run is: first berth alone, then the rest at once, then the files.</summary>
    public static string Next(Run run, IReadOnlyList<Row> rows, bool anyJobOpen)
    {
        var first = run.First;
        var others = Order(run).Where(b => b != first).ToList();
        var started = rows.Where(r => r.Berth == first).Any(r => r.State != "to do");
        if (!BerthDone(rows, first))
            return started || anyJobOpen
                ? $"Berth {first} is being prepared first. Reply with the progress lines only. When its job reports, call action=status again: " +
                  "a stage it left open goes back to that job (chat_jobs action=message) with the lines to fix."
                : $"Start Berth {first} alone now: chat_jobs action=start with jobs.first (title, task, done_when, kind, single), as given. " +
                  "Don't start the other berths yet: they replay its way of working once it is done. Tell the user in one line that " +
                  $"Berth {first} comes first for them to see, then the rest follow by themselves, and show the progress lines.";
        var left = others.Where(b => !BerthDone(rows, b)).ToList();
        var untouched = left.Where(b => rows.Where(r => r.Berth == b).All(r => r.State == "to do")).ToList();
        if (untouched.Count > 0 && !anyJobOpen)
            return $"Berth {first} is finished. In this same turn: show it to the user (one line, and a picture of its piles plan and of a cross " +
                   "section with capture_view_image), and start the other berths at once with chat_jobs action=start parts (jobs.rest, as given; " +
                   "facts: what Berth " + first + "'s job reported). Don't wait for an answer: if the user then comments on Berth " + first +
                   ", fix it there and pass the same change to every berth job with action=message.";
        if (left.Count > 0)
            return $"{others.Count - left.Count} of {others.Count} other berths finished. Reply with the progress lines only. When a job reports, " +
                   "call action=status: a stage left open goes back to its job with the lines to fix (chat_jobs action=message); a failed one " +
                   "is retried once by that job with what failed, then reported.";
        return "Every berth is finished: each stage is marked done and the format check lists nothing. Say the submission is ready, " +
               "with the progress lines, then produce the files as the format says: " + string.Join(" ", SubmissionFormat.Files);
    }
}
