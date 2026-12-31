using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using M = SketchProMax.Tools.ModelCopyMath;

namespace SketchProMax.Tools;

/// <summary>
/// copy_model_like (bug 209, 31 Dec 2026): make a part of the model like a finished part in one run. The owner: "for
/// modelling it should be a one step copy but not million steps repeating". The items of the finished part (by a part
/// parameter such as "Berth Number", or a level or scope box) are read against its blocks (the pieces between joints),
/// the rule is found from them (set from a joint, the spacing kept, the least joint distance kept; or a steady pitch
/// along the part; or only correcting what is there), and applied to the other part's own blocks, so the count and the
/// places follow its own lengths, joints and turns. What is already right is kept, what is near is moved, what is missing
/// is copied from the finished item (type, parameters, level), with its pocket in its host and its joins; nothing is
/// deleted. check_only first (the default), then one run that can be undone with one call, which ends with one
/// comparison against the finished part.
/// </summary>
public sealed class CopyModelLikeTool : IRevitTool
{
    public const string ToolName = "copy_model_like";

    public string Name => ToolName;
    public string Description =>
        "Make part of the model like a finished part in one run, with no code: e.g. Berth 1's tie-downs like Berth 3's, a " +
        "zone's fenders, bollards or mooring rings like another zone's, piles' embedment and types like the finished " +
        "berth's. Give the part parameter and values (default 'Berth Number'), the items to copy (category and words of " +
        "their type, family, comments or mark) and the blocks the items sit in (the pieces between joints, e.g. the " +
        "front capping beam floors). The rule comes from the finished part: rule 'blocks' (default) places each block's " +
        "items like the finished block of its kind nearest in length, set from the same joint, the spacing between them " +
        "kept and no nearer a joint than on the finished part (a short end block gets what the finished short block has); " +
        "rule 'pitch' keeps a steady spacing along the whole part so the count follows its length; rule 'adjust' only " +
        "corrects the part's own items (height against the block, type), adding nothing. Items already right are kept, " +
        "near ones are moved, missing ones are copied (type, parameters, level, the part value, the pocket in the host " +
        "slab's sketch, joins as on the finished item); nothing is deleted, extra ones are listed. check_only is the " +
        "default and lists what would be added, moved or left and why; run again with check_only false (after a check of " +
        "the same ask) to do it in short steps, then it compares once with the finished part. undo with the run's id " +
        "takes the whole run back. What the rule can't place is listed, not guessed.";
    public string PropertiesJson => """
    {
      "part_parameter": {"type": "string", "description": "The parameter that names the part, default 'Berth Number'. Or 'level' or 'scope box' to name parts by level or scope box."},
      "source_part": {"type": "string", "description": "The finished part's value, e.g. '3'."},
      "target_parts": {"type": "array", "items": {"type": "string"}, "description": "The parts to make like it, e.g. ['1', '2']."},
      "items": {"type": "array", "items": {"type": "object", "properties": {"category": {"type": "string"}, "match": {"type": "string"}, "rule": {"type": "string", "enum": ["blocks", "pitch", "adjust"]}}}, "description": "What to copy: e.g. [{category:'Floors', match:'TIE'}] (words of type, family, comments or mark; all items of the category without match)."},
      "blocks": {"type": "object", "properties": {"category": {"type": "string"}, "match": {"type": "string"}}, "description": "The pieces between joints the items sit along, e.g. {category:'Floors', match:'FRONT CAPPING BEAM'}."},
      "check_only": {"type": "boolean", "description": "Default true: change nothing, list what would be kept, moved, added, extra or can't be placed. false: do it (after a check of the same ask)."},
      "reach_mm": {"type": "number", "description": "An item of the other part this near (mm) to a wanted place is moved there instead of copying a new one. Default 2000."},
      "min_joint_clearance_mm": {"type": "number", "description": "No item nearer a joint than this (mm), whatever the rule (default 1000). The rule itself keeps the finished part's least joint distance, less what a shorter block takes off its far end."},
      "undo": {"type": "string", "description": "A real run's id (e.g. 'm1a2b3c'): takes that whole run back (copies removed, moves and types put back, pockets put back)."}
    }
    """;
    public string[] Required => [];
    public bool ModifiesModel => true;

    private static readonly HashSet<string> Checked = new(StringComparer.Ordinal);

    public ToolResult Execute(UIApplication app, ToolArgs args)
    {
        var doc = app.ActiveUIDocument?.Document;
        if (doc is null) return ToolResult.Error("No model is open.");
        if (args.OptString("undo") is { Length: > 0 } undo) return ModelCopy.TakeBack(doc, undo.Trim());
        var checkOnly = args.OptBool("check_only", true);
        var run = ModelCopy.Run.Plan(doc, args, checkOnly, out var why);
        if (run is null) return ToolResult.Error(why!);
        var key = run.AskKey;
        if (checkOnly) lock (Checked) Checked.Add(key);
        else
        {
            bool seen;
            lock (Checked) seen = Checked.Contains(key);
            if (!seen) return ToolResult.Error("Run it with check_only true first (the same ask): look at what it would add, move and leave, then run it with check_only false.");
        }
        if (checkOnly) return run.Answer();
        if (Bridge.Jobs.CanContinue(Name) is { } job)
        {
            var chat = Bridge.Approvals.Call?.Chat;
            job.ReadsInSteps = true;
            job.Continuation = InSteps(job, chat, run);
            Bridge.Jobs.Report(run.Progress);
            return ToolResult.Ok(new
            {
                status = "copying", job = job.Id, run = run.Id, steps = run.ToDo,
                next = $"Each few items are their own short Revit step. Call wait_for_job (job_id {job.Id}) for the result and the comparison with the finished part.",
            });
        }
        while (!run.Step(doc, int.MaxValue)) { }
        return run.Finish(doc);
    }

    private static async Task<ToolResult> InSteps(Bridge.Job job, Bridge.JobControl? chat, ModelCopy.Run run)
    {
        bool Stopping() => job.CancelRequested || chat?.Halting == true;
        try
        {
            for (var done = false; !done;)
            {
                if (Stopping()) return run.Answer(stopped: true);
                await Revit.GiveWay.WaitAsync(Stopping, ToolName).ConfigureAwait(false);
                done = await App.Dispatcher.InvokeAsync(app =>
                {
                    Revit.RunningCall.Begin("the chat", ToolName, app.ActiveUIDocument?.Document?.Title, null);
                    try
                    {
                        if (app.ActiveUIDocument?.Document is not { } doc || doc.Title != run.Model)
                            throw new InvalidOperationException("Another model is active in Revit now; run it again on that model.");
                        return run.Step(doc, IssueGate.StepBudgetMs * 2);
                    }
                    finally { Revit.RunningCall.End(); }
                }).ConfigureAwait(false);
                Bridge.Jobs.Report(run.Progress);
            }
            return await App.Dispatcher.InvokeAsync(app => app.ActiveUIDocument?.Document is { } doc ? run.Finish(doc) : run.Answer()).ConfigureAwait(false);
        }
        catch (Exception ex) { return run.Answer(error: $"{ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            job.Finished = DateTime.UtcNow;
            if (Bridge.Jobs.Running == job) Bridge.Jobs.Running = null;
        }
    }
}

/// <summary>The model side of copy_model_like: reading the parts, the steps, and undo.</summary>
internal static class ModelCopy
{
    private const double Ft = 0.3048;

    internal sealed record Spec(BuiltInCategory Category, string CategoryName, string Match, M.Rule Rule);

    /// <summary>One part's elements as the math sees them, with the elements themselves by id.</summary>
    internal sealed class Part
    {
        public required string Value { get; init; }
        public List<M.Block> Blocks { get; set; } = [];
        public List<M.Item> Items { get; } = [];
        public Dictionary<long, Element> Elements { get; } = new();
        public List<Element> Hosts { get; } = [];
    }

    internal sealed class Run
    {
        public required string Model { get; init; }
        public required string Id { get; init; }
        public required string AskKey { get; init; }
        public required string Parameter { get; init; }
        public bool CheckOnly { get; init; }
        public required Part Source { get; init; }
        public required List<(Part Part, List<M.Step> Steps, List<string> Notes)> Targets { get; init; }
        public required ToolArgs Args { get; init; }
        public string RuleText { get; set; } = "";
        private int _t, _s;
        public List<string> Done { get; } = [];
        public List<string> Failed { get; } = [];
        public Undo Record { get; } = new();
        public object? After { get; private set; }

        public int ToDo => Targets.Sum(t => t.Steps.Count(s => s.Act is M.Act.Add or M.Act.Move));
        public string Progress => _t < Targets.Count ? $"part {Targets[_t].Part.Value}: step {_s + 1} of {Targets[_t].Steps.Count}" : "comparing with the finished part";

        public static Run? Plan(Document doc, ToolArgs args, bool checkOnly, out string? why)
        {
            why = null;
            var parameter = args.OptString("part_parameter") is { Length: > 0 } p ? p.Trim() : BerthCompleteness.Parameter;
            var source = args.OptString("source_part")?.Trim() ?? "";
            var targets = args.StringList("target_parts").Select(t => t.Trim()).Where(t => t.Length > 0 && M.PartKey(t) != M.PartKey(source)).Distinct().ToList();
            if (source.Length == 0 || targets.Count == 0) { why = "Give source_part (the finished part's value) and target_parts."; return null; }
            var items = new List<Spec>();
            foreach (var e in args.Array("items"))
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                var cat = e.TryGetProperty("category", out var c) ? c.GetString() ?? "" : "";
                var match = e.TryGetProperty("match", out var mm) ? mm.GetString() ?? "" : "";
                var ruleText = e.TryGetProperty("rule", out var r) ? r.GetString() : null;
                if (M.RuleOf(ruleText) is not { } rule) { why = $"Rule '{ruleText}' isn't known: blocks, pitch or adjust."; return null; }
                if (CategoryOf(doc, cat) is not { } bic) { why = $"No category '{cat}' in this model (e.g. Floors, Structural Framing, Specialty Equipment, Generic Models)."; return null; }
                items.Add(new Spec(bic, cat, match.Trim(), rule));
            }
            if (items.Count == 0) { why = "Give items: what to copy, e.g. [{category:'Floors', match:'TIE'}]."; return null; }
            Spec? blocks = null;
            if (args.Raw.TryGetValue("blocks", out var be) && be.ValueKind == JsonValueKind.Object)
            {
                var cat = be.TryGetProperty("category", out var c) ? c.GetString() ?? "" : "";
                if (CategoryOf(doc, cat) is not { } bic) { why = $"No category '{cat}' for the blocks."; return null; }
                blocks = new Spec(bic, cat, be.TryGetProperty("match", out var mm) ? mm.GetString() ?? "" : "", M.Rule.Blocks);
            }
            if (blocks is null) { why = "Give blocks: the pieces between joints the items sit along, e.g. {category:'Floors', match:'FRONT CAPPING BEAM'}."; return null; }

            var src = Read(doc, parameter, source, items, blocks);
            if (src.Blocks.Count == 0) { why = $"No blocks ({blocks.CategoryName} '{blocks.Match}') in part {source} by '{parameter}'."; return null; }
            var (ordered, way) = M.Order(src.Blocks);
            src.Blocks = ordered;
            var run = new Run
            {
                Model = doc.Title, Id = "m" + Guid.NewGuid().ToString("N").Substring(0, 6), Parameter = parameter, CheckOnly = checkOnly, Source = src,
                AskKey = doc.Title + "|" + string.Join("|", args.Raw.Where(kv => kv.Key is not ("check_only" or "undo")).OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value.GetRawText())),
                Targets = [], Args = args,
            };
            var reach = (args.OptDouble("reach_mm") is > 0 and var rm ? rm : 2000) / 1000;
            var minClear = (args.OptDouble("min_joint_clearance_mm") is > 0 and var mc ? mc : 1000) / 1000;
            var rules = new List<string>();
            foreach (var tv in targets)
            {
                var part = Read(doc, parameter, tv, items, blocks);
                var notes = new List<string>();
                if (part.Blocks.Count == 0) { run.Targets.Add((part, [], [$"no blocks ({blocks.CategoryName} '{blocks.Match}') in part {tv}: nothing to place along"])); continue; }
                part.Blocks = M.Order(part.Blocks, way).Blocks;
                var steps = new List<M.Step>();
                foreach (var spec in items)
                {
                    var sItems = Placed(src, spec, notes, "the finished part");
                    var tItems = Placed(part, spec, notes, $"part {tv}");
                    var pattern = M.Learn(src.Blocks, sItems);
                    List<M.Step> these;
                    switch (spec.Rule)
                    {
                        case M.Rule.Pitch:
                        {
                            var (w, cannot, text) = M.ByPitch(src.Blocks, sItems, part.Blocks);
                            these = M.Against(w, tItems.Select(x => x.Item).ToList(), reach);
                            these.AddRange(cannot.Select(c => new M.Step(M.Act.Cannot, null, null, c)));
                            rules.Add($"{spec.Match} ({spec.CategoryName}): {text}");
                            break;
                        }
                        case M.Rule.Adjust:
                            these = M.Adjust(src.Blocks, sItems, part.Blocks, tItems, pattern, reach);
                            rules.Add($"{spec.Match} ({spec.CategoryName}): only corrected, by place in the block ({pattern.Text})");
                            break;
                        default:
                        {
                            var (w, cannot) = M.ByBlocks(src.Blocks, sItems, part.Blocks, pattern, $"part {source}", minClear);
                            these = M.Against(w, tItems.Select(x => x.Item).ToList(), reach);
                            these.AddRange(cannot.Select(c => new M.Step(M.Act.Cannot, null, null, c)));
                            rules.Add($"{spec.Match} ({spec.CategoryName}): {pattern.Text}");
                            break;
                        }
                    }
                    steps.AddRange(these);
                }
                run.Targets.Add((part, steps, notes));
            }
            run.RuleText = string.Join("; ", rules.Distinct());
            return run;
        }

        private static List<M.Placed> Placed(Part part, Spec spec, List<string> notes, string label)
        {
            var list = new List<M.Placed>();
            var off = 0;
            foreach (var it in part.Items.Where(i => i.Category == spec.CategoryName + "|" + spec.Match))
            {
                // A square item faces the way of its block.
                var item = double.IsNaN(it.Angle) && M.Locate(part.Blocks, it with { Angle = 0 }) is { } b0 ? it with { Angle = part.Blocks[b0.Block].Angle } : it;
                if (M.Locate(part.Blocks, item) is { } p) list.Add(p); else off++;
            }
            if (off > 0) notes.Add($"{off} {spec.Match} item(s) of {label} lie beside every block: not counted");
            return list;
        }

        /// <summary>One short step: a few items each in its own change. True when every step is done.</summary>
        public bool Step(Document doc, int budgetMs)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < budgetMs)
            {
                if (_t >= Targets.Count) return true;
                var (part, steps, _) = Targets[_t];
                if (_s >= steps.Count) { _t++; _s = 0; continue; }
                var step = steps[_s++];
                if (step.Act is not (M.Act.Add or M.Act.Move) || step.Want is null) continue;
                var label = $"part {part.Value}: {step.Want.From.Type} ({step.Why})";
                var err = step.Act == M.Act.Add ? Add(doc, part, step.Want) : Move(doc, part, step);
                if (err is null) Done.Add(label); else Failed.Add($"{label}: {err}");
            }
            return _t >= Targets.Count;
        }

        private string? Add(Document doc, Part part, M.Want w)
        {
            if (!Source.Elements.TryGetValue(w.From.Id, out var from) || !from.IsValidObject) return "the finished item is gone";
            var shift = new XYZ((w.X - w.From.X) / Ft, (w.Y - w.From.Y) / Ft, (w.Top - w.From.Top) / Ft);
            var turn = Rigid2.Normalize(w.Angle - w.From.Angle);
            var at = new XYZ(w.X / Ft, w.Y / Ft, w.Top / Ft);
            var pocket = Pocket(doc, Source, from);
            ElementId? made = null;
            var err = Write(doc, "Sketch ProMax: copy as on the finished part", () =>
            {
                made = ElementTransformUtils.CopyElement(doc, from.Id, shift).FirstOrDefault();
                if (made is null) throw new InvalidOperationException("Revit made no copy");
                if (Math.Abs(turn) > 1e-6) ElementTransformUtils.RotateElement(doc, made, Autodesk.Revit.DB.Line.CreateBound(at, at + XYZ.BasisZ), turn);
                var e = doc.GetElement(made);
                SetPart(e, part.Value);
            });
            if (err is not null) return err;
            Record.Added.Add(made!.Value);
            var notes = new List<string>();
            if (pocket is { } pk && Host(doc, part, at, pk.HostType) is { } host)
            {
                var moved = pk.Curves.Select(c => Turned(c.CreateTransformed(Transform.CreateTranslation(shift)), at, turn)).ToList();
                if (AddLoop(doc, host, moved, out var ids) is { } perr) notes.Add($"pocket in {host.Name} not made: {perr}");
                else Record.Loops.Add((host.Id.Value, ids.Select(i => i.Value).ToList()));
            }
            else if (pocket is not null) notes.Add("no slab of the part where its pocket goes: pocket not made");
            if (Joins(doc, from, doc.GetElement(made)) is { Length: > 0 } jerr) notes.Add(jerr);
            return notes.Count == 0 ? null : "copied, but " + string.Join("; ", notes);
        }

        private string? Move(Document doc, Part part, M.Step s)
        {
            var w = s.Want!; var t = s.Target!;
            if (!part.Elements.TryGetValue(t.Id, out var e) || !e.IsValidObject) return "the item is gone";
            var shift = new XYZ((w.X - t.X) / Ft, (w.Y - t.Y) / Ft, (w.Top - t.Top) / Ft);
            var turn = Rigid2.Normalize(w.Angle - t.Angle);
            if (Math.Abs(Math.Abs(turn) - Math.PI) < 0.0087) turn = 0;
            var at = new XYZ(w.X / Ft, w.Y / Ft, w.Top / Ft);
            var pocket = Pocket(doc, part, e);
            var oldType = e.GetTypeId();
            ElementId? newType = Source.Elements.TryGetValue(w.From.Id, out var from) ? from.GetTypeId() : null;
            var err = Write(doc, "Sketch ProMax: move as on the finished part", () =>
            {
                if (shift.GetLength() > 1e-6) ElementTransformUtils.MoveElement(doc, e.Id, shift);
                if (Math.Abs(turn) > 1e-6) ElementTransformUtils.RotateElement(doc, e.Id, Autodesk.Revit.DB.Line.CreateBound(at, at + XYZ.BasisZ), turn);
                if (newType is { } nt && nt != oldType && e.IsValidType(nt)) e.ChangeTypeId(nt);
            });
            if (err is not null) return err;
            Record.Moved.Add((e.Id.Value, shift, at, turn, oldType.Value));
            if (pocket is { } pk && Math.Abs(shift.Z) < 1e-6)
            {
                if (MoveLoop(doc, pk.Host, pk.Ids, shift, at, turn) is { } perr) return $"moved, but its pocket in {pk.Host.Name} not moved: {perr}";
                Record.LoopMoves.Add((pk.Host.Id.Value, pk.Ids.Select(i => i.Value).ToList(), shift, at, turn));
            }
            return null;
        }

        private void SetPart(Element e, string value)
        {
            if (Parameter.Equals("level", StringComparison.OrdinalIgnoreCase) || Parameter.Equals("scope box", StringComparison.OrdinalIgnoreCase)) return;
            var p = e.LookupParameter(Parameter);
            if (p is null || p.IsReadOnly) return;
            if (p.StorageType == StorageType.String) p.Set(value);
            else if (p.StorageType == StorageType.Integer && int.TryParse(M.PartKey(value), out var i)) p.Set(i);
            else if (p.StorageType == StorageType.Double && double.TryParse(M.PartKey(value), out var d)) p.Set(d);
        }

        /// <summary>The whole run done: one comparison with the finished part (the same ask checked again).</summary>
        public ToolResult Finish(Document doc)
        {
            SaveUndo();
            var again = Plan(doc, Args, true, out var why);
            if (again is not null)
                After = again.Targets.Select(t => new
                {
                    part = t.Part.Value, compared = M.Count(t.Steps),
                    stillDiffers = BerthSheetCopyMath.Left(t.Steps.Where(s => s.Act != M.Act.Keep).Select(Line), 40),
                }).ToList();
            else After = why;
            return Answer();
        }

        private void SaveUndo()
        {
            if (Record.Empty) return;
            try
            {
                var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SketchProMax", "copy-model");
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, Id + ".json"), Record.ToJson(Model));
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
            lock (Undos) Undos[Id] = (Model, Record);
        }

        private static string Line(M.Step s) => s.Act switch
        {
            M.Act.Add => $"add {s.Want!.From.Type}: {s.Why}",
            M.Act.Move => $"move {s.Target!.Type} {s.Target.Id}: {s.Why}",
            M.Act.Extra => $"extra {s.Target!.Type} {s.Target.Id}: {s.Why}",
            M.Act.Cannot => $"can't: {s.Why}" + (s.Target is { } t ? $" ({t.Type} {t.Id})" : ""),
            _ => $"kept {s.Target?.Type}",
        };

        public ToolResult Answer(bool stopped = false, string? error = null) => ToolResult.Ok(new
        {
            checkOnly = CheckOnly,
            run = CheckOnly ? null : Id,
            stopped = stopped ? "stopped on request; what is listed under done was done (undo with this run id takes it back)" : null,
            error,
            rule = RuleText,
            finishedPart = $"{Parameter} {Source.Value}: {Source.Blocks.Count} blocks ({string.Join(", ", Source.Blocks.Select(b => b.Length.ToString("0.00")))} m), {Source.Items.Count} items",
            parts = Targets.Select(t => new
            {
                part = t.Part.Value,
                blocks = string.Join(", ", t.Part.Blocks.Select(b => b.Length.ToString("0.00"))) + " m",
                plan = M.Count(t.Steps),
                steps = BerthSheetCopyMath.Left(t.Steps.Where(s => s.Act != M.Act.Keep).Select(Line), 60),
                notes = t.Notes.Count > 0 ? t.Notes : null,
            }).ToList(),
            done = CheckOnly ? null : $"{Done.Count} done, {Failed.Count} not",
            notDone = Failed.Count > 0 ? BerthSheetCopyMath.Left(Failed, 40) : null,
            afterwards = After,
            next = CheckOnly
                ? "If the plan is right, run the same ask with check_only false. What is under 'can't' needs a decision and is not guessed."
                : $"Look once at what is under 'afterwards'. To take this whole run back: undo '{Id}'.",
        });
    }

    // ---- Reading a part ---------------------------------------------------------------------------------------------

    private static BuiltInCategory? CategoryOf(Document doc, string name)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) return null;
        if (Enum.TryParse<BuiltInCategory>(n.StartsWith("OST_", StringComparison.OrdinalIgnoreCase) ? n : "OST_" + n.Replace(" ", ""), true, out var b)) return b;
        foreach (Category c in doc.Settings.Categories)
            if (c.Name.Equals(n, StringComparison.OrdinalIgnoreCase) || c.Name.Equals(n + "s", StringComparison.OrdinalIgnoreCase)) return (BuiltInCategory)c.Id.Value;
        return null;
    }

    private static bool InPart(Document doc, Element e, string parameter, string value)
    {
        if (parameter.Equals("level", StringComparison.OrdinalIgnoreCase))
            return doc.GetElement(e.LevelId) is Level l && (l.Name.Equals(value, StringComparison.OrdinalIgnoreCase) || M.PartKey(l.Name) == M.PartKey(value));
        if (parameter.Equals("scope box", StringComparison.OrdinalIgnoreCase))
        {
            var box = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_VolumeOfInterest).FirstOrDefault(b => b.Name.Equals(value, StringComparison.OrdinalIgnoreCase));
            var bb = box?.get_BoundingBox(null); var eb = e.get_BoundingBox(null);
            if (bb is null || eb is null) return false;
            var m = (eb.Min + eb.Max) / 2;
            return m.X >= bb.Min.X && m.X <= bb.Max.X && m.Y >= bb.Min.Y && m.Y <= bb.Max.Y;
        }
        var p = e.LookupParameter(parameter) ?? doc.GetElement(e.GetTypeId())?.LookupParameter(parameter);
        if (p is null) return false;
        var v = p.StorageType == StorageType.String ? p.AsString() : p.AsValueString();
        return M.PartKey(v) == M.PartKey(value);
    }

    private static bool Matches(Document doc, Element e, string match)
    {
        if (match.Length == 0) return true;
        var type = doc.GetElement(e.GetTypeId());
        var text = string.Join(" ", e.Name, type?.Name ?? "", (type as FamilySymbol)?.FamilyName ?? "",
            e.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? "", e.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString() ?? "",
            type?.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_COMMENTS)?.AsString() ?? "").ToUpperInvariant();
        return match.ToUpperInvariant().Split([' '], StringSplitOptions.RemoveEmptyEntries).All(text.Contains);
    }

    private static Part Read(Document doc, string parameter, string value, List<Spec> items, Spec blocks)
    {
        var part = new Part { Value = value };
        var cats = items.Select(i => i.Category).Append(blocks.Category).Append(BuiltInCategory.OST_Floors).Distinct();
        var itemIds = new HashSet<long>();
        foreach (var cat in cats)
            foreach (var e in new FilteredElementCollector(doc).OfCategory(cat).WhereElementIsNotElementType())
            {
                if (!InPart(doc, e, parameter, value)) continue;
                var bb = e.get_BoundingBox(null);
                if (bb is null) continue;
                var isItem = false;
                foreach (var spec in items.Where(s => s.Category == cat && Matches(doc, e, s.Match)))
                {
                    if (!itemIds.Add(e.Id.Value)) break;
                    isItem = true;
                    var (x, y, angle) = PlanOf(e, bb);
                    part.Items.Add(new M.Item(e.Id.Value, spec.CategoryName + "|" + spec.Match, doc.GetElement(e.GetTypeId())?.Name ?? "", x, y, bb.Max.Z * Ft, angle));
                    part.Elements[e.Id.Value] = e;
                    break;
                }
                if (isItem) continue;
                if (cat == blocks.Category && Matches(doc, e, blocks.Match) && BlockOf(e) is { } b) { part.Blocks.Add(b with { Top = bb.Max.Z * Ft }); part.Elements[e.Id.Value] = e; }
                if (e is Floor) part.Hosts.Add(e);
            }
        return part;
    }

    /// <summary>An item's place and facing in plan (metres): a family's point and turn, else its footprint's middle and long side (NaN when square).</summary>
    private static (double X, double Y, double Angle) PlanOf(Element e, BoundingBoxXYZ bb)
    {
        if (e.Location is LocationPoint lp) return (lp.Point.X * Ft, lp.Point.Y * Ft, lp.Rotation);
        var pts = Footprint(e);
        if (pts.Count < 3) return ((bb.Min.X + bb.Max.X) / 2 * Ft, (bb.Min.Y + bb.Max.Y) / 2 * Ft, double.NaN);
        var (cx, cy, angle, len, wid) = Rect(pts);
        return (cx, cy, len > 1.2 * wid ? angle : double.NaN);
    }

    private static M.Block? BlockOf(Element e)
    {
        var pts = Footprint(e);
        if (pts.Count < 3) return null;
        var (cx, cy, angle, len, wid) = Rect(pts);
        return new M.Block(e.Id.Value, cx - Math.Cos(angle) * len / 2, cy - Math.Sin(angle) * len / 2, angle, len, wid, 0);
    }

    /// <summary>The middle, long direction, length and width of a footprint (its extents along its longest spread).</summary>
    private static (double X, double Y, double Angle, double Length, double Width) Rect(List<(double X, double Y)> pts)
    {
        var a = M.Principal(pts, 0);
        double c = Math.Cos(a), s = Math.Sin(a);
        var us = pts.Select(p => p.X * c + p.Y * s).ToList(); var vs = pts.Select(p => -p.X * s + p.Y * c).ToList();
        double u0 = us.Min(), u1 = us.Max(), v0 = vs.Min(), v1 = vs.Max();
        double um = (u0 + u1) / 2, vm = (v0 + v1) / 2;
        return (um * c - vm * s, um * s + vm * c, a, u1 - u0, v1 - v0);
    }

    private static List<(double X, double Y)> Footprint(Element e)
    {
        var pts = new List<(double X, double Y)>();
        void Walk(GeometryElement? g)
        {
            if (g is null) return;
            foreach (var o in g)
            {
                if (o is Solid s && s.Volume > 0) foreach (Edge ed in s.Edges) foreach (var p in ed.Tessellate()) pts.Add((p.X * Ft, p.Y * Ft));
                else if (o is GeometryInstance gi) Walk(gi.GetInstanceGeometry());
            }
        }
        try { Walk(e.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Coarse })); }
        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        return pts;
    }

    // ---- Pockets in the host slab's sketch, and joins ---------------------------------------------------------------

    internal sealed record PocketOf(Floor Host, string HostType, List<ElementId> Ids, List<Curve> Curves);

    /// <summary>The loop of a slab's sketch that the item sits in (a hole the item's own size): its curves and their elements.</summary>
    private static PocketOf? Pocket(Document doc, Part part, Element item)
    {
        var bb = item.get_BoundingBox(null);
        if (bb is null) return null;
        foreach (var h in part.Hosts)
        {
            if (h.Id == item.Id || h is not Floor floor || part.Items.Any(i => i.Id == h.Id.Value)) continue;
            var hb = h.get_BoundingBox(null);
            if (hb is null || bb.Min.X < hb.Min.X - 1e-3 || bb.Max.X > hb.Max.X + 1e-3 || bb.Min.Y < hb.Min.Y - 1e-3 || bb.Max.Y > hb.Max.Y + 1e-3) continue;
            if (doc.GetElement(floor.SketchId) is not Sketch sketch) continue;
            const double tol = 30 / 304.8;
            foreach (CurveArray loop in sketch.Profile)
            {
                var curves = loop.Cast<Curve>().ToList();
                var ends = curves.SelectMany(c => new[] { c.GetEndPoint(0), c.GetEndPoint(1) }).ToList();
                double x0 = ends.Min(p => p.X), x1 = ends.Max(p => p.X), y0 = ends.Min(p => p.Y), y1 = ends.Max(p => p.Y);
                if (Math.Abs(x0 - bb.Min.X) > tol || Math.Abs(x1 - bb.Max.X) > tol || Math.Abs(y0 - bb.Min.Y) > tol || Math.Abs(y1 - bb.Max.Y) > tol) continue;
                var ids = new List<ElementId>();
                foreach (var id in sketch.GetAllElements())
                    if (doc.GetElement(id) is CurveElement ce && curves.Any(c => Same(c, ce.GeometryCurve))) ids.Add(id);
                return new PocketOf(floor, doc.GetElement(floor.GetTypeId())?.Name ?? "", ids, curves);
            }
        }
        return null;
    }

    private static bool Same(Curve a, Curve b)
    {
        const double t = 1 / 304.8;
        XYZ a0 = a.GetEndPoint(0), a1 = a.GetEndPoint(1), b0 = b.GetEndPoint(0), b1 = b.GetEndPoint(1);
        return (a0.IsAlmostEqualTo(b0, t) && a1.IsAlmostEqualTo(b1, t)) || (a0.IsAlmostEqualTo(b1, t) && a1.IsAlmostEqualTo(b0, t));
    }

    private static Curve Turned(Curve c, XYZ at, double turn) =>
        Math.Abs(turn) < 1e-9 ? c : c.CreateTransformed(Transform.CreateRotationAtPoint(XYZ.BasisZ, turn, at));

    /// <summary>The part's slab that the copied item's place lies in, of the same type as the finished item's host.</summary>
    private static Floor? Host(Document doc, Part part, XYZ at, string type) =>
        part.Hosts.OfType<Floor>().Where(f => !part.Items.Any(i => i.Id == f.Id.Value))
            .Where(f => f.get_BoundingBox(null) is { } b && at.X >= b.Min.X && at.X <= b.Max.X && at.Y >= b.Min.Y && at.Y <= b.Max.Y)
            .OrderBy(f => (doc.GetElement(f.GetTypeId())?.Name ?? "") == type ? 0 : 1).FirstOrDefault();

    private static string? AddLoop(Document doc, Floor host, List<Curve> curves, out List<ElementId> made)
    {
        made = [];
        var ids = made;
        return InSketch(doc, host, sketch => { foreach (var c in curves) ids.Add(doc.Create.NewModelCurve(Flat(c, sketch.SketchPlane), sketch.SketchPlane).Id); });
    }

    private static string? MoveLoop(Document doc, Floor host, List<ElementId> ids, XYZ shift, XYZ at, double turn) =>
        ids.Count == 0 ? "its loop wasn't found" : InSketch(doc, host, _ =>
        {
            ElementTransformUtils.MoveElements(doc, ids, new XYZ(shift.X, shift.Y, 0));
            if (Math.Abs(turn) > 1e-9) ElementTransformUtils.RotateElements(doc, ids, Autodesk.Revit.DB.Line.CreateBound(new XYZ(at.X, at.Y, 0), new XYZ(at.X, at.Y, 1)), turn);
        });

    private static Curve Flat(Curve c, SketchPlane plane)
    {
        var z = plane.GetPlane().Origin.Z;
        var dz = z - c.GetEndPoint(0).Z;
        return Math.Abs(dz) < 1e-9 ? c : c.CreateTransformed(Transform.CreateTranslation(new XYZ(0, 0, dz)));
    }

    /// <summary>One edit of a slab's sketch, as Revit's Edit Boundary: committed or rolled back whole.</summary>
    internal static string? InSketch(Document doc, Floor host, Action<Sketch> edit)
    {
        if (doc.GetElement(host.SketchId) is not Sketch sketch) return "the slab has no sketch";
        var errors = new List<string>();
        try
        {
            using var scope = new SketchEditScope(doc, "Sketch ProMax: pocket as on the finished part");
            scope.Start(sketch.Id);
            using (var t = new Transaction(doc, "Sketch ProMax: pocket"))
            {
                t.Start();
                try { edit(sketch); }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or ArgumentException or InvalidOperationException) { t.RollBack(); scope.Cancel(); return ex.Message; }
                t.Commit();
            }
            scope.Commit(new Failures(errors));
            return errors.Count > 0 ? "Revit refused: " + string.Join("; ", errors.Distinct()) : null;
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException) { return ex.Message; }
    }

    /// <summary>The copy joined as the finished item is: to the part's elements of the same categories it now meets.</summary>
    private static string Joins(Document doc, Element from, Element? made)
    {
        if (made is null) return "";
        var joined = JoinGeometryUtils.GetJoinedElements(doc, from).Select(doc.GetElement).Where(x => x?.Category is not null).ToList();
        if (joined.Count == 0) return "";
        var cats = joined.Select(j => j!.Category.Id).Distinct().ToList();
        var bb = made.get_BoundingBox(null);
        if (bb is null) return "";
        var near = new FilteredElementCollector(doc).WherePasses(new BoundingBoxIntersectsFilter(new Outline(bb.Min, bb.Max)))
            .WherePasses(new ElementMulticategoryFilter(cats)).WherePasses(new ElementIntersectsElementFilter(made))
            .Where(x => x.Id != made.Id).ToList();
        var failed = 0;
        foreach (var n in near)
        {
            var srcLike = joined.FirstOrDefault(j => j!.Category.Id == n.Category?.Id);
            var err = Write(doc, "Sketch ProMax: join as on the finished part", () =>
            {
                if (!JoinGeometryUtils.AreElementsJoined(doc, made, n)) JoinGeometryUtils.JoinGeometry(doc, n, made);
                if (srcLike is not null && JoinGeometryUtils.IsCuttingElementInJoin(doc, from, srcLike) != JoinGeometryUtils.IsCuttingElementInJoin(doc, made, n))
                    JoinGeometryUtils.SwitchJoinOrder(doc, made, n);
            });
            if (err is not null) failed++;
        }
        return failed > 0 ? $"{failed} of {near.Count} joins not made" : "";
    }

    // ---- One change at a time -----------------------------------------------------------------------------------------

    internal static string? Write(Document doc, string name, Action change)
    {
        var errors = new List<string>();
        using var t = new Transaction(doc, name);
        var o = t.GetFailureHandlingOptions();
        o.SetFailuresPreprocessor(new Failures(errors));
        o.SetForcedModalHandling(false);
        o.SetClearAfterRollback(true);
        t.SetFailureHandlingOptions(o);
        if (t.Start() != TransactionStatus.Started) return "Revit didn't start the change";
        try { change(); }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or ArgumentException or InvalidOperationException)
        {
            t.RollBack();
            return ex.Message;
        }
        return t.Commit() == TransactionStatus.Committed ? null : errors.Count > 0 ? "Revit refused: " + string.Join("; ", errors.Distinct()) : "Revit refused it";
    }

    private sealed class Failures(List<string> errors) : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
        {
            var bad = false;
            foreach (var m in a.GetFailureMessages())
            {
                if (m.GetSeverity() == FailureSeverity.Warning) { a.DeleteWarning(m); continue; }
                bad = true;
                errors.Add(m.GetDescriptionText());
            }
            return bad ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }

    // ---- Undo ---------------------------------------------------------------------------------------------------------

    /// <summary>What a real run changed, so one call takes it all back.</summary>
    internal sealed class Undo
    {
        public List<long> Added { get; } = [];
        public List<(long Id, XYZ Shift, XYZ At, double Turn, long OldType)> Moved { get; } = [];
        public List<(long Host, List<long> Curves)> Loops { get; } = [];
        public List<(long Host, List<long> Curves, XYZ Shift, XYZ At, double Turn)> LoopMoves { get; } = [];
        public bool Empty => Added.Count == 0 && Moved.Count == 0 && Loops.Count == 0 && LoopMoves.Count == 0;

        public string ToJson(string model) => JsonSerializer.Serialize(new
        {
            model,
            added = Added,
            moved = Moved.Select(m => new[] { m.Id, m.Shift.X, m.Shift.Y, m.Shift.Z, m.At.X, m.At.Y, m.At.Z, m.Turn, m.OldType }),
            loops = Loops.Select(l => new { host = l.Host, curves = l.Curves }),
            loopMoves = LoopMoves.Select(l => new { host = l.Host, curves = l.Curves, v = new[] { l.Shift.X, l.Shift.Y, l.Shift.Z, l.At.X, l.At.Y, l.At.Z, l.Turn } }),
        });

        public static Undo? FromJson(string json, out string model)
        {
            model = "";
            try
            {
                using var d = JsonDocument.Parse(json);
                var r = d.RootElement;
                model = r.GetProperty("model").GetString() ?? "";
                var u = new Undo();
                foreach (var a in r.GetProperty("added").EnumerateArray()) u.Added.Add(a.GetInt64());
                foreach (var m in r.GetProperty("moved").EnumerateArray())
                {
                    var v = m.EnumerateArray().Select(x => x.GetDouble()).ToList();
                    u.Moved.Add(((long)v[0], new XYZ(v[1], v[2], v[3]), new XYZ(v[4], v[5], v[6]), v[7], (long)v[8]));
                }
                foreach (var l in r.GetProperty("loops").EnumerateArray())
                    u.Loops.Add((l.GetProperty("host").GetInt64(), l.GetProperty("curves").EnumerateArray().Select(x => x.GetInt64()).ToList()));
                foreach (var l in r.GetProperty("loopMoves").EnumerateArray())
                {
                    var v = l.GetProperty("v").EnumerateArray().Select(x => x.GetDouble()).ToList();
                    u.LoopMoves.Add((l.GetProperty("host").GetInt64(), l.GetProperty("curves").EnumerateArray().Select(x => x.GetInt64()).ToList(), new XYZ(v[0], v[1], v[2]), new XYZ(v[3], v[4], v[5]), v[6]));
                }
                return u;
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return null; }
        }
    }

    private static readonly Dictionary<string, (string Model, Undo Record)> Undos = new(StringComparer.Ordinal);

    /// <summary>Takes a whole real run back: its copies and pockets removed, its moves, turns and types put back.</summary>
    public static ToolResult TakeBack(Document doc, string id)
    {
        (string Model, Undo Record)? found = null;
        lock (Undos) if (Undos.TryGetValue(id, out var u)) found = u;
        if (found is null)
        {
            var file = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SketchProMax", "copy-model", id + ".json");
            if (System.IO.File.Exists(file) && Undo.FromJson(System.IO.File.ReadAllText(file), out var model) is { } rec) found = (model, rec);
        }
        if (found is not { } f) return ToolResult.Error($"No run '{id}' to take back.");
        if (f.Model != doc.Title) return ToolResult.Error($"Run '{id}' was in {f.Model}; make that model active first.");
        var r = f.Record;
        var failed = new List<string>();
        foreach (var (host, curves, shift, at, turn) in Enumerable.Reverse(r.LoopMoves))
            if (doc.GetElement(new ElementId(host)) is Floor fl && InSketch(doc, fl, _ =>
                {
                    var ids = curves.Select(c => new ElementId(c)).Where(c => doc.GetElement(c) is not null).ToList();
                    if (Math.Abs(turn) > 1e-9) ElementTransformUtils.RotateElements(doc, ids, Autodesk.Revit.DB.Line.CreateBound(new XYZ(at.X, at.Y, 0), new XYZ(at.X, at.Y, 1)), -turn);
                    ElementTransformUtils.MoveElements(doc, ids, new XYZ(-shift.X, -shift.Y, 0));
                }) is { } e1) failed.Add($"pocket in {host}: {e1}");
        foreach (var (host, curves) in Enumerable.Reverse(r.Loops))
            if (doc.GetElement(new ElementId(host)) is Floor fl && InSketch(doc, fl, _ =>
                {
                    var ids = curves.Select(c => new ElementId(c)).Where(c => doc.GetElement(c) is not null).ToList();
                    if (ids.Count > 0) doc.Delete(ids);
                }) is { } e2) failed.Add($"pocket in {host}: {e2}");
        var err = Write(doc, "Sketch ProMax: take back copy_model_like " + id, () =>
        {
            foreach (var (eid, shift, at, turn, oldType) in Enumerable.Reverse(r.Moved))
            {
                var e = doc.GetElement(new ElementId(eid));
                if (e is null) continue;
                if (e.GetTypeId().Value != oldType) e.ChangeTypeId(new ElementId(oldType));
                if (Math.Abs(turn) > 1e-9) ElementTransformUtils.RotateElement(doc, e.Id, Autodesk.Revit.DB.Line.CreateBound(at, at + XYZ.BasisZ), -turn);
                if (shift.GetLength() > 1e-9) ElementTransformUtils.MoveElement(doc, e.Id, -shift);
            }
            var added = r.Added.Select(a => new ElementId(a)).Where(a => doc.GetElement(a) is not null).ToList();
            if (added.Count > 0) doc.Delete(added);
        });
        if (err is not null) failed.Add(err);
        if (failed.Count == 0) lock (Undos) Undos.Remove(id);
        return ToolResult.Ok(new
        {
            undone = id, copiesRemoved = r.Added.Count, movesPutBack = r.Moved.Count, pocketsRemoved = r.Loops.Count, pocketsPutBack = r.LoopMoves.Count,
            notUndone = failed.Count > 0 ? failed : null,
        });
    }
}
