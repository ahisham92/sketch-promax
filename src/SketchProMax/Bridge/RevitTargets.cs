using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace SketchProMax.Bridge;

/// <summary>A tool call's answer as the connector passes it on: its text, whether it failed, and a picture (PNG, base64) if any.</summary>
internal sealed record ConnectorResult(string Text, bool IsError, string? PngBase64 = null);

/// <summary>
/// Who one connection serves. <paramref name="FromChat"/>: the in-Revit chat (Revit then asks before code, recipes and
/// file writes). <paramref name="Job"/>: one of the chat's parallel jobs (its changes take turns with the other jobs').
/// <paramref name="PreferredPid"/>: the Revit window whose chat it is. <paramref name="Claude"/> and
/// <paramref name="Model"/>: the Claude Code and model read_pdf_part reads a part with.
/// </summary>
internal sealed record ConnectorCaller(bool FromChat, string? Job, int? PreferredPid, string? Claude, string? Model);

/// <summary>
/// One connection's way to the Revit windows: finds the running ones from their announcement files (BridgeServer),
/// keeps which window and model Claude works on, and forwards each tool call to that window over its pipe. The connector
/// program keeps one for its whole run (one per Claude session); the chat's connection inside Revit keeps one per MCP
/// session, and reaches its own window directly (<see cref="LocalPipe"/>) rather than over the pipe. No Revit and no MCP
/// library here: the connector, the add-in and the unit tests compile this file.
/// </summary>
internal sealed class RevitTargets
{
    /// <summary>A job's call waits this many more times for a busy Revit, <see cref="JobActivatePause"/> apart (bug 189).</summary>
    internal const int JobActivateRetries = 6;
    internal static readonly TimeSpan JobActivatePause = TimeSpan.FromSeconds(10);

    /// <summary>What a job hears when Revit stayed busy through every try: wait and call again, never end the run.</summary>
    internal const string JobRevitBusy =
        "Revit was busy for about three minutes (most likely synchronizing with central, or another long operation of its own), so nothing was run. " +
        "This is not an error in your work: don't end your run and don't ask the user. Call the same tool again with the same arguments; " +
        "if Revit is still busy, do any reading or planning that doesn't need Revit meanwhile and call it again after that.";

    /// <summary>
    /// A model with no file behind it: a new one (no path) or a detached copy (Revit gives its bare name, "X_detached.rvt").
    /// A cloud model's path is not a disk path but it is saved.
    /// </summary>
    internal static bool NeverSaved(string? pathName) =>
        string.IsNullOrWhiteSpace(pathName) || !(pathName!.Contains("://") || pathName.StartsWith(@"\\", StringComparison.Ordinal)
                                                || (pathName.Length > 2 && char.IsLetter(pathName[0]) && pathName[1] == ':' && pathName[2] is '\\' or '/'));

    private readonly ConnectorCaller _caller;

    /// <summary>This Revit window's pipe and its request handler, when this runs inside Revit; requests to it skip the pipe.</summary>
    private readonly (string Pipe, Func<string, CancellationToken, Task<string>> Handle)? _local;

    public RevitTargets(ConnectorCaller caller, (string Pipe, Func<string, CancellationToken, Task<string>> Handle)? local = null)
    {
        _caller = caller;
        _local = local;
    }

    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SketchProMax");

    private static string SessionsFolder => Path.Combine(Folder, "sessions");

    // The Revit session and model Claude is working on. Null until chosen, or picked automatically when only one is open.
    // Kept as one immutable record so concurrent tool calls never see a pid from one choice and a model from another.
    private sealed record Target(int Pid, string? Model);
    private volatile Target? _target;

    // Revit windows that are running but did not answer the last ping (busy with a long operation, or frozen).
    private volatile int _unresponsive;

    // A job looked for what already exists (a ready-made tool or kept code) before its first code call (bug 129).
    private volatile bool _looked;

    private sealed record Session(int Pid, string Pipe, string RevitVersion, bool Busy, string? Blocked, List<(string Title, string Path, bool Active)> Documents,
        Reader? ReaderOf = null);

    /// <summary>A reader copy's window (bug 195): the central it copied, when, and whether it answers now.</summary>
    private sealed record Reader(string Source, DateTime OpenedUtc, bool Ready, string? CopyTitle);

    // ---- Set by the add-in (the connector program leaves them null) ------------------------------------------------

    /// <summary>The central model path of a window's open model (pid, title), for the reader copy (bug 195); null when not workshared.</summary>
    public static Func<int, string, string?>? Central;

    /// <summary>The model (its title) a chat's job was given to work on, by the job's key; null or "" when none.</summary>
    public static Func<string, string?>? JobModel;

    /// <summary>A chat or job now works on the model with this title (it chose it, or it was given it).</summary>
    public static Action<string?, string>? Touched;

    /// <summary>
    /// Before a chat's call goes to another Revit window: the reason it may not (a check job asking for a change), or null.
    /// That window doesn't know the chat's jobs, so this window decides.
    /// </summary>
    public static Func<string, string, string?>? RemoteGuard;

    /// <summary>After a chat's call came back from another Revit window: its text with what the user sent meanwhile added.</summary>
    public static Func<string, string, string, string>? RemoteAfter;

    /// <summary>
    /// For a job's first code call before it looked for what exists: the ready-made tools and kept code that match what
    /// the code says it does ("" when none). Set by the add-in, where the tools and the library are.
    /// </summary>
    public static Func<string, string>? ExistingFor;

    /// <summary>
    /// A code call's from/replace turned into the kept code it names (KeptRun, bug 170): the arguments to send on, or an
    /// error text when nothing can run. Set by the add-in, where the library is; null (left as sent) elsewhere.
    /// </summary>
    public static Func<string, IDictionary<string, JsonElement>?, (IDictionary<string, JsonElement>? Arguments, string? Error)>? ExpandFrom;


    /// <summary>
    /// A job's first code call, when the job has not yet looked for a ready-made tool or kept code, is held once and
    /// answered with what already exists (bug 129, 22 Nov 2026: jobs wrote about three pieces of code a minute, most of
    /// them looks at the model that had been written before, while 40 ready-made tools went unused). null: run it.
    /// Sending the same call again runs it, so a job is never stopped, only made to look first.
    /// </summary>
    public string? HoldFirstCode(string name, IDictionary<string, JsonElement>? arguments)
    {
        if (name is "worked_code" or "list_learned_tools" or "run_learned_tool" or "save_as_tool") { _looked = true; return null; }
        if (name is not ("run_revit_code" or "run_revit_query_code") || !_caller.FromChat) return null;
        // Code is no longer held after it was written to offer kept code to build on (bug 179): on 30 Dec 2026 that hold
        // fired 288 times, always on kept code only 25-53% alike, and jobs sent the same code again unchanged 192 times
        // (271,000 characters typed twice, about 33 minutes). Kept code is offered before writing instead: in the job's
        // task (JobHint, JobRecipes) and, for code that just worked, as an id to run it again (KeptRun.Ran).
        if (_looked || _caller.Job is not { Length: > 0 }) return null;
        _looked = true;
        var what = arguments is not null && arguments.TryGetValue("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";
        var existing = "";
        try { existing = ExistingFor?.Invoke(what) ?? ""; } catch (Exception) { existing = ""; }
        return "Not run yet. Sketch ProMax asks each job once to use what already exists before writing code." +
               (existing.Length > 0 ? existing : "\n\nLook first: list_learned_tools for a ready-made tool, and worked_code (action=find) with what this code does.") +
               (name == "run_revit_query_code" ? "\n\nFor a look at the model there are tools with no code: views_showing (which views and sheets show " +
                   "elements), element_readback (an element's type, levels, joins, sketch, shape points, parameters) and find_in_views " +
                   "(text, tags, clouds, dimensions, spot levels, bar lines, hatches and viewports in views or sheets), and sheet_readback " +
                   "(sheets' fields such as REV, LOD and issue date, their revisions, viewports with boxes and titles, and schedules)." : "") +
               "\n\nIf one of these does this step, use it (adapt kept code rather than rewriting it). If none fits, send this same call " +
               "again and it will run.";
    }

    /// <summary>A chat's job works in another Revit window now ("reading") or is back to thinking ("").</summary>
    public static Action<string, string>? RemoteActivity;

    /// <summary>The add-in: job <paramref name="key"/>'s first step while it isn't done (Tools.JobExample, bug 207), else null.</summary>
    public static Func<string, Tools.JobExample.FirstStep?>? JobFirstStep;

    /// <summary>The add-in: job <paramref name="key"/> took its first step, or said why the example doesn't fit.</summary>
    public static Action<string, string?>? FirstStepTaken;

    /// <summary>The add-in: whether a tool changes the model (the first step holds changes, not looks).</summary>
    public static Func<string, bool>? ChangesModel;

    /// <summary>Items one each call may run at most.</summary>
    public const int EachMax = 40;

    /// <summary>
    /// A call of the chat's, held to its job's first step (the finished example) and to running one step for many items
    /// in one call (bug 207); a code call with each=[…] runs kept code once per item, one after another.
    /// </summary>
    public async Task<ConnectorResult> CallAsync(string name, IDictionary<string, JsonElement>? arguments, CancellationToken ct)
    {
        var job = _caller.FromChat && _caller.Job is { Length: > 0 } j ? j : null;
        var code = name is "run_revit_code" or "run_revit_query_code";
        if (code && arguments is not null && arguments.TryGetValue("each", out var each) && each.ValueKind == JsonValueKind.Array)
            return await EachAsync(name, arguments, each, ct).ConfigureAwait(false);
        var said = arguments is not null && arguments.TryGetValue(Tools.JobExample.NotLike, out var nl) && nl.ValueKind == JsonValueKind.String
            && (nl.GetString() ?? "").Trim().Length >= Tools.JobExample.ReasonLength;
        var text = code && arguments is not null && arguments.TryGetValue("code", out var ce) && ce.ValueKind == JsonValueKind.String ? ce.GetString() ?? "" : "";
        if (job is not null)
        {
            Tools.JobExample.FirstStep? first = null;
            try { first = JobFirstStep?.Invoke(job); } catch (Exception) { first = null; }
            if (first is not null)
            {
                var changes = false;
                try { changes = ChangesModel?.Invoke(name) == true; } catch (Exception) { }
                switch (Tools.JobExample.Gate(first, name, arguments, changes, out var reason))
                {
                    case Tools.JobExample.Verdict.Refuse: return Text(Tools.JobExample.Refusal(first, name), true);
                    case Tools.JobExample.Verdict.RunAndDone or Tools.JobExample.Verdict.RunSkipped: FirstStepTaken?.Invoke(job, reason); break;
                }
            }
            // The same code a third time with only numbers changed: the rest in one call instead.
            if (code && !said && text.Length > 0 && !arguments!.ContainsKey("from")
                && Tools.JobExample.StepsOf(job).Repeats(text) is { Runs: >= Tools.JobExample.Trials } again)
                return Text(Tools.JobExample.SameStepRefusal(name, Tools.KeptRun.Ran.IdOf(again.FirstCode), again.Runs), true);
        }
        var result = await CallOnceAsync(name, Tools.JobExample.Without(arguments), ct).ConfigureAwait(false);
        if (job is not null && code && text.Length > 0 && !result.IsError) Tools.JobExample.StepsOf(job).Worked(text);
        return result;
    }

    /// <summary>
    /// Kept code run once per item (each: one list of replacements per item), one call after another, stopping at the first
    /// that fails; one answer with what each did.
    /// </summary>
    private async Task<ConnectorResult> EachAsync(string name, IDictionary<string, JsonElement> arguments, JsonElement each, CancellationToken ct)
    {
        if (!arguments.TryGetValue("from", out var from) || from.ValueKind != JsonValueKind.String)
            return Text("each needs from: the id of the code that worked for the first item (\"Ran as r…\"), then one list of replacements per item.", true);
        var items = each.EnumerateArray().ToList();
        if (items.Count == 0) return Text("each is empty: give one list of replacements per item.", true);
        if (items.Count > EachMax) return Text($"each takes at most {EachMax} items in one call; send the rest in a second call.", true);
        var description = arguments.TryGetValue("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";
        var sb = new System.Text.StringBuilder();
        var done = 0;
        for (var i = 0; i < items.Count; i++)
        {
            if (ct.IsCancellationRequested) break;
            var one = arguments.Where(kv => kv.Key is not ("each" or "replace" or "description")).ToDictionary(kv => kv.Key, kv => kv.Value);
            one["replace"] = items[i].ValueKind == JsonValueKind.Array ? items[i] : JsonSerializer.SerializeToElement(new[] { items[i] });
            one["description"] = JsonSerializer.SerializeToElement($"{description} (item {i + 1} of {items.Count})".Trim());
            var r = await CallAsync(name, one, ct).ConfigureAwait(false);
            sb.Append($"Item {i + 1} of {items.Count}: ").Append(r.IsError ? "FAILED: " : "").Append(r.Text.Length > 1200 ? r.Text.Substring(0, 1200) + "…" : r.Text).Append("\n\n");
            if (r.IsError) return Text(sb.Append($"Stopped at item {i + 1}: {done} of {items.Count} done. Fix that item's replacements (or the code) and send the rest again.").ToString(), true);
            done++;
        }
        return Text(sb.Append($"{done} of {items.Count} done in one call.").ToString(), done < items.Count);
    }

    private async Task<ConnectorResult> CallOnceAsync(string name, IDictionary<string, JsonElement>? arguments, CancellationToken ct)
    {
        if (name == ConnectorTools.StatusTool)
            return Text("Install the Sketch ProMax add-in, start Revit and open a model, then restart this app so the Revit tools load.", true);

        // Runs here, without Revit: a part of a large PDF read by its own chat.
        if (name == PdfPartReader.ToolName) return await PdfPartReader.CallAsync(arguments, _caller.Claude, _caller.Model, ct).ConfigureAwait(false);

        // Kept code run by its id: put together here, so the hold, the approval and the log all see the code that runs.
        if (ExpandFrom is { } expand && arguments is not null && arguments.ContainsKey("from"))
        {
            var (expanded, error) = expand(name, arguments);
            if (error is not null) return Text(error, true);
            if (!ReferenceEquals(expanded, arguments) && expanded is not null && expanded.TryGetValue("code", out var kc) && kc.GetString() is { Length: > 0 } keptCode)
            {
                // It is built on kept code by definition: never held to look first or to build on kept code.
                _looked = true;
                arguments = expanded;
            }
        }

        if (HoldFirstCode(name, arguments) is { } held) return Text(held, true);

        var everything = await DiscoverAsync(ct).ConfigureAwait(false);
        // Reader copies (bug 195) take only a job's reads with from_copy; they are never listed, chosen or worked on.
        var readers = everything.Where(x => x.ReaderOf is not null).ToList();
        var sessions = everything.Where(x => x.ReaderOf is null).ToList();
        var fromCopy = arguments is not null && arguments.TryGetValue("from_copy", out var fc) && fc.ValueKind == JsonValueKind.True;
        if (arguments is not null && arguments.ContainsKey("from_copy"))
            arguments = arguments.Where(kv => kv.Key != "from_copy").ToDictionary(kv => kv.Key, kv => kv.Value);
        if (name == "list_revit_models") return Text(Describe(sessions), false);
        if (name == "use_revit_model") return Choose(sessions, arguments);
        if (name == ConnectorTools.OpenTool) return await OpenAsync(sessions, arguments, ct).ConfigureAwait(false);

        if (sessions.Count == 0)
            return Text(_unresponsive > 0
                ? "Revit is running but not responding: it may be busy with a long operation or frozen. Ask the user to check Revit, then try again."
                : "Revit is not reachable. Ask the user to start Revit with the Sketch ProMax add-in and open a model.", true);

        var chosen = _target;
        var target = sessions.FirstOrDefault(s => s.Pid == chosen?.Pid);
        // A job given a model of its own (chat_jobs start with model=…) works on it, in whichever Revit window it is open.
        if (target is null && _caller.Job is { Length: > 0 } given && JobModel?.Invoke(given) is { Length: > 0 } wanted
            && sessions.SelectMany(s => s.Documents.Select(d => (Session: s, d.Title))).FirstOrDefault(x => string.Equals(x.Title, wanted, StringComparison.OrdinalIgnoreCase)) is { Session: not null } at)
        {
            target = at.Session;
            chosen = _target = new Target(at.Session.Pid, at.Title);
            Touched?.Invoke(given, at.Title);
        }
        if (target is null && _caller.PreferredPid is { } own && sessions.FirstOrDefault(s => s.Pid == own) is { } mine)
        {
            // Started by the chat pane inside a Revit window: work on that window unless Claude chose another model.
            target = mine;
            chosen = _target = new Target(mine.Pid, null);
        }
        if (target is null)
        {
            if (sessions.Count > 1)
                return Text("Several Revit windows are open. Ask the user which model to work on, then call use_revit_model.\n" + Describe(sessions), true);
            target = sessions[0];
            chosen = _target = new Target(target.Pid, null);
        }

        // A job's read of work that isn't its fresh change: answered by the reader copy, so the user's Revit isn't held (bug 195).
        var copyNote = "";
        if (ReaderCopyMath.Route(name, fromCopy, _caller.FromChat && _caller.Job is { Length: > 0 }))
        {
            var liveDoc = target.Documents.FirstOrDefault(d => chosen!.Model is { } m ? string.Equals(d.Title, m, StringComparison.OrdinalIgnoreCase) : d.Active);
            var copy = readers.FirstOrDefault(r => r.ReaderOf!.Ready && !r.Busy && liveDoc.Title is not null
                && (Central?.Invoke(target.Pid, liveDoc.Title) is { } central && string.Equals(r.ReaderOf.Source, central, StringComparison.OrdinalIgnoreCase))
                && ReaderCopyMath.Fresh(r.ReaderOf.OpenedUtc, ReaderCopyMath.LastSync(r.ReaderOf.Source)));
            if (copy is not null)
            {
                var ask = JsonSerializer.Serialize(new { method = "call_tool", name, arguments = arguments ?? new Dictionary<string, JsonElement>(), origin = (string?)null, job = (string?)null });
                var answer = await SendAsync(copy.Pipe, ask, 5000, ct).ConfigureAwait(false);
                if (answer is not null)
                {
                    using var ad = JsonDocument.Parse(answer);
                    var ar = ad.RootElement;
                    var aText = ar.GetProperty("text").GetString() ?? "";
                    var aErr = ar.TryGetProperty("isError", out var ae0) && ae0.GetBoolean();
                    var aPng = ar.TryGetProperty("pngBase64", out var ap) && ap.ValueKind == JsonValueKind.String ? ap.GetString() : null;
                    RemoteActivity?.Invoke(_caller.Job ?? "", "");
                    return new ConnectorResult(ReaderCopyMath.Note(copy.ReaderOf!.OpenedUtc.ToLocalTime()) + aText, aErr, aPng);
                }
            }
            copyNote = ReaderCopyMath.FellBack;
        }

        // Job questions don't touch a model, so they skip switching models (which would wait behind a busy Revit). Every
        // other call switches first; a busy Revit answers that at once with what it is running, so nothing runs on the wrong model.
        // Notes, questions, jobs and auto sync need no model either (bug 125: a note waited minutes behind a busy Revit).
        if (chosen!.Model is not null && name is not ("wait_for_job" or "cancel_job" or "memory_note" or "chat_questions" or "chat_jobs" or "auto_sync"))
        {
            var activate = await SendAsync(target.Pipe, JsonSerializer.Serialize(new { method = "activate_document", title = chosen.Model }), 5000, ct,
                readTimeoutMs: 15000).ConfigureAwait(false);
            // A job's wait for a Revit busy with a sync (or another long operation) is tried again, for a few minutes, rather
            // than ending its run (bug 189: jobs 27 and 28 waited 20 s while the model synchronized, gave up, and never came back).
            for (var retry = 0; activate is null && _caller.Job is { Length: > 0 } && retry < JobActivateRetries && !ct.IsCancellationRequested; retry++)
            {
                await Task.Delay(JobActivatePause, ct).ConfigureAwait(false);
                activate = await SendAsync(target.Pipe, JsonSerializer.Serialize(new { method = "activate_document", title = chosen.Model }), 5000, ct,
                    readTimeoutMs: 15000).ConfigureAwait(false);
            }
            if (activate is null && _caller.Job is { Length: > 0 })
                return Text(JobRevitBusy, true);
            // Revit answers within about 12 s with the reason when it can't switch (a dialog, an edit mode); no answer at
            // all means even the add-in's connection thread didn't get to answer.
            if (activate is null)
                return Text("The chosen Revit window didn't answer within 20 s, so nothing was run. Revit is probably showing a dialog " +
                            "(possibly behind another window), busy with a long operation of its own (a sync, loading, printing), or frozen. " +
                            "Ask the user to look at Revit: close the dialog or wait for the operation to end, then try again. " +
                            "list_revit_models shows whether the window answers again." +
                            (target.Blocked is { } why ? $" Last seen: {why}." : ""), true);
            using var a = JsonDocument.Parse(activate);
            if (a.RootElement.TryGetProperty("isError", out var ae) && ae.GetBoolean())
                return Text(a.RootElement.GetProperty("text").GetString() ?? "Could not switch models.", true);
        }

        // A chat's call to another Revit window: this window keeps the chat's jobs, so it guards and delivers for them.
        var remote = _caller.FromChat && _caller.Job is { Length: > 0 } && !(_local is { } here && here.Pipe == target.Pipe);
        var caller = _caller.Job ?? "";
        if (remote && RemoteGuard?.Invoke(caller, name) is { } refused) return Text(refused, true);
        if (remote) RemoteActivity?.Invoke(caller, "reading");

        // From the in-Revit chat, Revit asks the user before code, recipe and file-writing calls run. From one of its
        // parallel jobs, the job's changes take turns with the other jobs' in Revit.
        var request = JsonSerializer.Serialize(new
        {
            method = "call_tool", name, arguments = arguments ?? new Dictionary<string, JsonElement>(), origin = _caller.FromChat ? "chat" : null,
            job = _caller.FromChat && _caller.Job is { Length: > 0 } job ? job : null,
        });
        // The read has no timeout: a tool call may wait on the approval dialog in Revit.
        string? responseLine;
        try { responseLine = await SendAsync(target.Pipe, request, 5000, ct).ConfigureAwait(false); }
        finally { if (remote) RemoteActivity?.Invoke(caller, ""); }
        if (responseLine is null)
            return Text("Revit is not reachable. Ask the user to start Revit with the Sketch ProMax add-in and open a model.", true);

        using var doc = JsonDocument.Parse(responseLine);
        var root = doc.RootElement;
        var text = root.GetProperty("text").GetString() ?? "";
        var isError = root.TryGetProperty("isError", out var e) && e.GetBoolean();
        var png = root.TryGetProperty("pngBase64", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        if (remote && !ct.IsCancellationRequested && RemoteAfter is { } after) text = after(caller, name, text);
        return new ConnectorResult(text + copyNote, isError, png);
    }

    private ConnectorResult Choose(List<Session> sessions, IDictionary<string, JsonElement>? arguments)
    {
        var wanted = arguments is not null && arguments.TryGetValue("model", out var m) ? m.GetString() ?? "" : "";
        var version = arguments is not null && arguments.TryGetValue("revitVersion", out var v) ? v.ToString() : null;

        // No model named: the Revit window itself, also one with no model open yet.
        if (wanted.Trim().Length == 0)
        {
            var (index, why) = Window(sessions.Select(s => (s.RevitVersion, s.Pid)).ToList(), version, null);
            if (index < 0) return Text(why + "\n" + Describe(sessions), true);
            var window = sessions[index];
            _target = new Target(window.Pid, null);
            var active = window.Documents.FirstOrDefault(d => d.Active).Title ?? window.Documents.FirstOrDefault().Title;
            return Text(window.Documents.Count == 0
                ? $"Now working in Revit {window.RevitVersion}. It has no model open: open one with {ConnectorTools.OpenTool} (its file path)."
                : $"Now working in Revit {window.RevitVersion}, on the model active in it ('{active}').", false);
        }

        var matches = sessions
            .Where(s => string.IsNullOrEmpty(version) || s.RevitVersion == version)
            .SelectMany(s => s.Documents.Select(d => (Session: s, d.Title)))
            .Where(x => x.Title.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0)
            .ToList();
        var exact = matches.Where(x => string.Equals(x.Title, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 0) matches = exact;

        if (matches.Count == 0)
            return Text($"No open model matches '{wanted}'. A model that is not open yet: {ConnectorTools.OpenTool} with its file path.\n" + Describe(sessions), true);
        if (matches.Count > 1)
            return Text($"'{wanted}' matches more than one open model. Ask the user which one.\n" +
                string.Join("\n", matches.Select(x => $"- {x.Title} (Revit {x.Session.RevitVersion})")), true);

        _target = new Target(matches[0].Session.Pid, matches[0].Title);
        Touched?.Invoke(_caller.Job, matches[0].Title);
        return Text($"Now working on '{matches[0].Title}' in Revit {matches[0].Session.RevitVersion}.", false);
    }

    /// <summary>
    /// Which Revit window is meant: the one of <paramref name="version"/> when given, else the one being worked in
    /// (<paramref name="current"/>, its process id), else the only one. Its index, or -1 with why not.
    /// </summary>
    internal static (int Index, string Why) Window(IReadOnlyList<(string Version, int Pid)> windows, string? version, int? current)
    {
        if (windows.Count == 0) return (-1, "No Revit window with Sketch ProMax is running. Ask the user to start Revit.");
        var asked = !string.IsNullOrWhiteSpace(version);
        var fit = Enumerable.Range(0, windows.Count).Where(i => !asked || windows[i].Version == version!.Trim()).ToList();
        if (fit.Count == 0) return (-1, $"No connected Revit window is Revit {version!.Trim()}.");
        if (fit.Count == 1) return (fit[0], "");
        var mine = fit.Where(i => windows[i].Pid == current).ToList();
        if (mine.Count == 1) return (mine[0], "");
        return (-1, asked
            ? $"More than one Revit {version!.Trim()} window is open. Ask the user to close one, or choose a model that is open in the one meant (use_revit_model)."
            : "Several Revit windows are open. Give revitVersion to say which one.");
    }

    /// <summary>Opens a model from its path in a Revit window (a workshared one as a detached copy) and works on it.</summary>
    private async Task<ConnectorResult> OpenAsync(List<Session> sessions, IDictionary<string, JsonElement>? arguments, CancellationToken ct)
    {
        var path = arguments is not null && arguments.TryGetValue("path", out var p) && p.ValueKind == JsonValueKind.String ? (p.GetString() ?? "").Trim().Trim('"') : "";
        var version = arguments is not null && arguments.TryGetValue("revitVersion", out var v) ? v.ToString() : null;
        if (path.Length == 0) return Text("Give the model's full file path (path).", true);
        if (!path.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase)) return Text("Only Revit models (.rvt) can be opened this way.", true);
        if (sessions.Count == 0)
            return Text(_unresponsive > 0
                ? "Revit is running but not responding: it may be busy with a long operation or frozen. Ask the user to check Revit, then try again."
                : "No Revit window with Sketch ProMax is running. Ask the user to start Revit; a model need not be open.", true);
        var (index, why) = Window(sessions.Select(s => (s.RevitVersion, s.Pid)).ToList(), version, _target?.Pid ?? _caller.PreferredPid);
        if (index < 0) return Text(why + "\n" + Describe(sessions), true);
        var window = sessions[index];

        var answer = await SendAsync(window.Pipe, JsonSerializer.Serialize(new { method = "open_document", path }), 5000, ct, readTimeoutMs: 75000).ConfigureAwait(false);
        if (answer is null)
            return Text($"Revit {window.RevitVersion} didn't answer within about a minute. It may still be opening the model, or showing a dialog. " +
                        "Call list_revit_models in a moment: when the model is listed, choose it with use_revit_model." +
                        (window.Blocked is { } held ? $" Last seen: {held}." : ""), true);
        using var doc = JsonDocument.Parse(answer);
        var root = doc.RootElement;
        var text = root.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        if (root.TryGetProperty("isError", out var e) && e.GetBoolean()) return Text(text, true);
        var title = root.TryGetProperty("title", out var tt) && tt.ValueKind == JsonValueKind.String ? tt.GetString() : null;
        // Still opening: the window is chosen, the model when it is there.
        _target = new Target(window.Pid, string.IsNullOrEmpty(title) ? null : title);
        if (!string.IsNullOrEmpty(title)) Touched?.Invoke(_caller.Job, title!);
        return Text(text, false);
    }

    private string Describe(List<Session> sessions)
    {
        if (sessions.Count == 0)
            return _unresponsive > 0
                ? "Revit is running but not responding: it may be busy with a long operation or frozen. Ask the user to check Revit, then try again."
                : "No Revit window with Sketch ProMax is running.";
        var chosen = _target;
        var sb = new StringBuilder("Connected Revit windows:\n");
        foreach (var s in sessions)
        {
            var current = s.Pid == chosen?.Pid ? " (current)" : "";
            sb.AppendLine($"- Revit {s.RevitVersion}{current}{(s.Busy ? " (busy right now)" : "")}" +
                          (s.Blocked is { } why ? $" (waiting: {why}; ask the user to deal with it in Revit)" : ""));
            if (s.Documents.Count == 0) sb.AppendLine("    no model open");
            foreach (var d in s.Documents)
            {
                var flags = new List<string>();
                if (d.Active) flags.Add("active in Revit");
                if (s.Pid == chosen?.Pid && string.Equals(d.Title, chosen.Model, StringComparison.OrdinalIgnoreCase)) flags.Add("Claude is working on this");
                sb.AppendLine($"    {d.Title}{(flags.Count > 0 ? " [" + string.Join(", ", flags) + "]" : "")}");
            }
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Finds running Revit sessions from their announcement files, pinging each and removing stale ones.</summary>
    private async Task<List<Session>> DiscoverAsync(CancellationToken ct)
    {
        var found = new List<Session>();
        var silent = 0;
        if (!Directory.Exists(SessionsFolder)) { _unresponsive = 0; return found; }

        foreach (var file in Directory.GetFiles(SessionsFolder, "*.json"))
        {
            int pid;
            string pipe, version;
            try
            {
                using var info = JsonDocument.Parse(File.ReadAllText(file));
                pid = info.RootElement.GetProperty("pid").GetInt32();
                pipe = info.RootElement.GetProperty("pipe").GetString()!;
                version = info.RootElement.TryGetProperty("revitVersion", out var rv) ? rv.GetString() ?? "" : "";
            }
            catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                continue;
            }

            if (!IsRunning(pid))
            {
                // Revit crashed or closed without cleaning up.
                try { File.Delete(file); } catch (IOException) { }
                continue;
            }

            // A Revit that doesn't answer within a few seconds is skipped, so one stuck window never blocks the others.
            var pong = await SendAsync(pipe, """{"method":"ping"}""", 1500, ct, readTimeoutMs: 7000).ConfigureAwait(false);
            if (pong is null) { silent++; continue; }

            try
            {
                using var p = JsonDocument.Parse(pong);
                var docs = p.RootElement.TryGetProperty("documents", out var ds) && ds.ValueKind == JsonValueKind.Array
                    ? ds.EnumerateArray().Select(d => (
                        d.GetProperty("title").GetString() ?? "",
                        d.TryGetProperty("path", out var dp) ? dp.GetString() ?? "" : "",
                        d.TryGetProperty("active", out var da) && da.GetBoolean())).ToList()
                    : [];
                var busy = p.RootElement.TryGetProperty("busy", out var b) && b.ValueKind == JsonValueKind.True;
                var blocked = p.RootElement.TryGetProperty("blocked", out var bl) && bl.ValueKind == JsonValueKind.String ? bl.GetString() : null;
                Reader? reader = null;
                if (p.RootElement.TryGetProperty("reader", out var rd) && rd.ValueKind == JsonValueKind.Object)
                    reader = new Reader(rd.GetProperty("source").GetString() ?? "", new DateTime(rd.GetProperty("openedUtc").GetInt64(), DateTimeKind.Utc),
                        rd.GetProperty("ready").GetBoolean(), docs.FirstOrDefault(d => d.Item3).Item1);
                found.Add(new Session(pid, pipe, version, busy, blocked, docs, reader));
            }
            catch (JsonException) { }
        }
        _unresponsive = silent;
        return found.OrderBy(s => s.RevitVersion).ThenBy(s => s.Pid).ToList();
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
    }

    /// <summary>Sends one request line and returns the response line, or null when the pipe can't be reached.</summary>
    private async Task<string?> SendAsync(string pipeName, string request, int connectTimeoutMs, CancellationToken ct, int readTimeoutMs = 0)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (readTimeoutMs > 0) limit.CancelAfter(connectTimeoutMs + readTimeoutMs);
        if (_local is { } local && local.Pipe == pipeName)
        {
            // This Revit window itself: its request handler directly. A time limit cancels the request, as a connector
            // that stops waiting drops its pipe.
            try
            {
                var answer = await local.Handle(request, limit.Token).ConfigureAwait(false);
                return readTimeoutMs > 0 && limit.IsCancellationRequested ? null : answer;
            }
            catch (OperationCanceledException) when (readTimeoutMs > 0 && limit.IsCancellationRequested) { return null; }
        }
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(connectTimeoutMs, limit.Token).ConfigureAwait(false);
            var bytes = new UTF8Encoding(false).GetBytes(request + "\n");
            await pipe.WriteAsync(bytes, 0, bytes.Length, limit.Token).ConfigureAwait(false);
            await pipe.FlushAsync(limit.Token).ConfigureAwait(false);
            using var reader = new StreamReader(pipe, new UTF8Encoding(false));
            // Cancelling closes the pipe, which ends the read (the add-in then drops work still queued for Revit).
            using (limit.Token.Register(() => { try { pipe.Dispose(); } catch (Exception) { } }))
            {
                try { return await reader.ReadLineAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { limit.Token.ThrowIfCancellationRequested(); throw new IOException("The pipe closed."); }
                catch (IOException) when (limit.IsCancellationRequested) { limit.Token.ThrowIfCancellationRequested(); throw; }
            }
        }
        catch (Exception ex) when (ex is TimeoutException or IOException) { return null; }
        catch (OperationCanceledException) when (readTimeoutMs > 0 && limit.IsCancellationRequested) { return null; }
    }

    private static ConnectorResult Text(string text, bool isError) => new(text, isError);
}
