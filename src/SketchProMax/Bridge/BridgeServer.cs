using System.IO;
using System.IO.Pipes;
#if NETFRAMEWORK
using System.Security.AccessControl;
using System.Security.Principal;
#endif
using System.Text;
using System.Text.Json;
using Autodesk.Revit.UI;
using SketchProMax.Revit;
using SketchProMax.Tools;

namespace SketchProMax.Bridge;

/// <summary>
/// Lets the Claude desktop app (or Claude Code), through SketchProMax.Mcp.exe, use the Revit tools.
/// Conversations run on the user's Claude plan; there is no API key.
///
/// Every Revit process gets its own pipe and announces itself with a file in %APPDATA%\SketchProMax\sessions,
/// so several Revit windows and versions can be connected at once; the MCP server picks one by model name.
///
/// Protocol: one JSON request line per connection, one JSON response line back.
///   {"method":"ping"}                                   -> {"ok":true,"pid":..,"revitVersion":"2025","documents":[..]}
///   {"method":"activate_document","title":"..."}       -> {"ok":true} or {"text":"...","isError":true}
///   {"method":"open_document","path":"..."}            -> {"ok":true,"title":"...","text":"..."} (no title: still opening) or {"text":"...","isError":true}
///   {"method":"call_tool","name":"...","arguments":{}}  -> {"text":"...","isError":false,"pngBase64":null}
///   (call_tool may carry "origin":"chat" when the in-Revit chat started the connector; see Approvals and ApprovalPolicy,
///   and "job":"<key>" when one of the chat's parallel jobs did; see JobTurns and Chat.JobBoard.)
/// The tool catalogue is written to %APPDATA%\SketchProMax\tools.json at startup so the MCP server can
/// list tools even before Revit is running. The chat's own connection inside Revit (ChatMcp) sends this window the same
/// requests without the pipe, straight to <see cref="Handle"/>.
/// </summary>
public sealed class BridgeServer
{
    public static int SessionId { get; } = System.Diagnostics.Process.GetCurrentProcess().Id;

    public static string PipeName => $"SketchProMax.Revit.{Environment.UserName}.{SessionId}";

    private static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SketchProMax");

    private static string SessionFile => Path.Combine(Root, "sessions", $"{SessionId}.json");

    public bool IsListening { get; private set; }

    public static string ToolsFile => Path.Combine(Root, "tools.json");

    private readonly ToolRegistry _registry;

    public ToolRegistry Registry => _registry;
    private readonly RevitDispatcher _dispatcher;
    private readonly CancellationTokenSource _cts = new();
    private readonly string _revitVersion;

    public BridgeServer(ToolRegistry registry, RevitDispatcher dispatcher, string revitVersion)
    {
        _registry = registry;
        _dispatcher = dispatcher;
        _revitVersion = revitVersion;
        // The model active in this window, kept at every idle moment, so a caller's switch to the model already active needs
        // no turn in Revit (bug 185: every outside call switched first and was refused while the jobs' calls ran).
        RevitDispatcher.Idle += NoteActive;
        // Nobody at the PC (an autopilot overnight): the jobs' calls follow each other with almost no breather.
        JobTurns.SinceInput = Revit.SwitchGate.SinceInput;
        // The chat's calls to a model open in another Revit window: that window doesn't know the chat's jobs, so this one
        // pins each job to its model, refuses a check job's changes, and delivers what the user sent it meanwhile.
        RevitTargets.JobModel = Chat.ChatJobs.ModelOf;
        RevitTargets.ExistingFor = LearnedTools.ExistingFor;
        RevitTargets.ExpandFrom = (tool, arguments) =>
        {
            var expanded = KeptRun.Arguments(tool, arguments, out var error, KeptRun.Kept, KeptRun.Step);
            return (expanded, error);
        };
        RevitTargets.Touched = Chat.ChatJobs.Touched;
        RevitTargets.JobFirstStep = Chat.ChatJobs.FirstStepOf;
        RevitTargets.FirstStepTaken = Chat.ChatJobs.FirstStepTaken;
        RevitTargets.ChangesModel = tool => _registry.Find(tool) is { ModifiesModel: true } || LearnedTools.Load(tool) is { ModifiesModel: true };
        RevitTargets.RemoteGuard = (key, tool) => _registry.Find(tool) is { ModifiesModel: true } && Chat.ChatJobs.IsCheck(key)
            ? $"This job only reads (it checks work, or reads before the plan is approved), so it can't change the model ({tool} changes it). Read and check only, and put what needs changing in your answer, ending with the line your task asks for."
            : null;
        RevitTargets.RemoteAfter = (key, tool, text) => key == Chat.ChatJobs.Shown ? JobNotes.Attach(tool, text)
            : Chat.ChatJobs.TakeAsides(key, tool) is { } aside ? JobText.Add(text, null, aside) : text;
        RevitTargets.RemoteActivity = (key, activity) => Chat.ChatJobs.SetActivity(key, activity.Length > 0 ? Chat.JobBoard.Reading : "");
    }

    public void Start()
    {
        var ct = _cts.Token;
        Task.Run(() => AcceptLoop(ct));
        // The catalogue (every tool's schema, serialised) and the session file are written off Revit's thread: the core
        // starts while Revit may be opening a model. A connector asking before they land sees the previous ones.
        var started = DateTime.UtcNow;
        Task.Run(() =>
        {
            WriteToolCatalogue();
            if (ct.IsCancellationRequested) return; // stopped already: Stop may have removed the session file
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(SessionFile)!);
                File.WriteAllText(SessionFile, JsonSerializer.Serialize(new
                {
                    pid = SessionId, pipe = PipeName, revitVersion = _revitVersion, started,
                }));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        });
    }

    /// <summary>
    /// Stops listening. When Revit closes the session file goes too; when an update is being switched to
    /// (<paramref name="keepSession"/>), it stays, since the new core takes over the same pipe name straight away.
    /// </summary>
    public void Stop(bool keepSession = false)
    {
        RevitDispatcher.Idle -= NoteActive;
        _cts.Cancel();
        IsListening = false;
        if (keepSession) return;
        try { File.Delete(SessionFile); } catch (IOException) { }
    }

    /// <summary>When the Claude app (through the connector) last talked to this Revit window, for the ribbon.</summary>
    public static DateTime? LastContact { get; private set; }

    private void WriteToolCatalogue()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ToolsFile)!);
            var tools = _registry.All.Select(t => new
            {
                name = t.Name,
                description = ToolSchema.Description(t),
                inputSchema = ToolSchema.InputSchema(t),
            });
            // Written to a temp file and swapped in, so the MCP server never reads a half-written catalogue.
            var temp = ToolsFile + $".{SessionId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(tools, new JsonSerializerOptions { WriteIndented = true }));
            try
            {
                if (File.Exists(ToolsFile)) File.Replace(temp, ToolsFile, null);
                else File.Move(temp, ToolsFile);
            }
            catch (IOException)
            {
                // Another Revit window wrote it at the same moment; copying over is still better than a stale file.
                File.Copy(temp, ToolsFile, true);
            }
            finally
            {
                try { File.Delete(temp); } catch (IOException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            /* non-fatal: the MCP server reports that Revit hasn't run yet */
        }
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                // Several connections at once: a status ping must not wait behind a long tool call.
                pipe = CreatePipe();
                IsListening = true;
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { pipe?.Dispose(); return; }
            catch (Exception)
            {
                // Whatever went wrong (pipe name taken, out of handles...), keep trying rather than go quiet for good.
                pipe?.Dispose();
                IsListening = false;
                try { await Task.Delay(2000, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }
            _ = Task.Run(() => Serve(pipe, ct));
        }
    }

    /// <summary>A pipe only this Windows user can open, and never from another machine.</summary>
    private static NamedPipeServerStream CreatePipe()
    {
#if NETFRAMEWORK
        var security = new PipeSecurity();
        var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("No current Windows user.");
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        return new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
#else
        // CurrentUserOnly gives the pipe an ACL for this user alone.
        return new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
#endif
    }

    private async Task Serve(NamedPipeServerStream pipe, CancellationToken ct)
    {
        using (pipe)
        using (var request = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            try
            {
                var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
                var line = await reader.ReadLineAsync().ConfigureAwait(false);
                // If the connector goes away (Claude cancelled the call), work still queued for Revit is dropped.
                _ = WatchForDisconnect(pipe, request);
                var response = line is null ? Error("empty request") : await Handle(line, request.Token).ConfigureAwait(false);
                var bytes = new UTF8Encoding(false).GetBytes(response + "\n");
                await pipe.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
                await pipe.FlushAsync(ct).ConfigureAwait(false);
                pipe.WaitForPipeDrain();
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// The connector sends one line and then only reads, so a read that ends means it disconnected. Cancels the request
    /// then. Once the response is sent the pipe is disposed, which ends this read too; the request is over by then.
    /// </summary>
    private static async Task WatchForDisconnect(Stream pipe, CancellationTokenSource request)
    {
        var gone = false;
        try
        {
            var buffer = new byte[1];
            while (await pipe.ReadAsync(buffer, 0, 1, request.Token).ConfigureAwait(false) > 0) { }
            gone = true;
        }
        catch (IOException) { gone = true; }
        catch (Exception) { /* disposed or cancelled: the request finished normally */ }
        if (!gone) return;
        try { request.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>The title of the model active in this window at Revit's last idle moment (null before the first).</summary>
    internal static volatile string? ActiveTitle;

    private static void NoteActive(UIApplication app)
    {
        try { ActiveTitle = app.ActiveUIDocument?.Document?.Title; }
        catch (Exception) { /* kept */ }
    }

    // The open models as of the last time Revit answered, for pings that arrive while Revit is busy.
    private volatile object _lastDocuments = Array.Empty<object>();

    internal async Task<string> Handle(string line, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            LastContact = DateTime.UtcNow;
            switch (root.GetProperty("method").GetString())
            {
                case "ping":
                    var lookup = _dispatcher.InvokeAsync<object>(app =>
                    {
                        var active = app.ActiveUIDocument?.Document;
                        ActiveTitle = active?.Title;
                        return app.Application.Documents.Cast<Autodesk.Revit.DB.Document>()
                            .Where(d => !d.IsFamilyDocument && !d.IsLinked && !SketchProMax.Revit.ChangeKeeper.IsKept(d))
                            .Select(d => new { title = d.Title, path = d.PathName, active = active != null && d.Equals(active) })
                            .ToList();
                    }, ct);
                    // Revit only answers when idle; a busy Revit still reports itself, with the last known models.
                    // Busy means a tool is actually running. A lookup that is merely waiting its turn gets a little
                    // longer, since the dispatcher wakes an idle Revit on its own; it is never reported as busy.
                    var answered = await Task.WhenAny(lookup, Task.Delay(1500)).ConfigureAwait(false) == lookup;
                    if (!answered && !_dispatcher.IsRunning)
                        answered = await Task.WhenAny(lookup, Task.Delay(2500)).ConfigureAwait(false) == lookup;
                    var busy = !answered && _dispatcher.IsRunning;
                    if (answered) _lastDocuments = await lookup.ConfigureAwait(false);
                    // Not answered and nothing of ours running: say what holds Revit (a dialog, a long operation, an edit mode).
                    var blocked = answered || busy ? null : Blocked(_dispatcher.Blocker());
                    return JsonSerializer.Serialize(new { ok = true, pid = SessionId, revitVersion = _revitVersion, busy, blocked, documents = _lastDocuments, reader = Revit.ReaderCopy.PingInfo() });

                case "activate_document":
                    var wanted = root.GetProperty("title").GetString() ?? "";
                    // Already the active model (the usual case: the caller chose it once with use_revit_model): nothing to switch,
                    // so it doesn't wait for Revit and the call goes on to the front of the line (bug 185).
                    if (ActiveTitle is { } activeNow && string.Equals(activeNow, wanted, StringComparison.OrdinalIgnoreCase))
                        return JsonSerializer.Serialize(new { ok = true });
                    if (Jobs.Running is { } busyWith)
                        return Error($"Switching to '{wanted}' waits until the jobs aren't running in this window: {Jobs.Busy(busyWith).Text} " +
                                     $"The model active here is '{ActiveTitle ?? "unknown"}'. To hold the jobs, call chat_jobs with action=pause (it needs no turn in Revit).");
                    // Switching documents is only allowed from the external event, not from Idling. Bounded: a Revit that
                    // doesn't take it (a dialog, an edit mode) is reported with the reason rather than left hanging.
                    // Only not being picked up means nothing changed: once Revit has started the switch it runs to the end,
                    // however long opening the model takes.
                    using (var switching = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        var waitStart = Environment.TickCount;
                        var activation = _dispatcher.InvokeFromEventAsync(app =>
                        {
                            started.TrySetResult(true);
                            return Activate(app, wanted);
                        }, switching.Token);
                        var pickedUp = Task.WhenAny(activation, started.Task);
                        var why = await _dispatcher.WaitForPickupAsync(pickedUp, "Switching to the chosen model", ActivateWaitMs, DialogWaitMs, ct).ConfigureAwait(false);
                        if (why is not null && !started.Task.IsCompleted && !activation.IsCompleted)
                        {
                            switching.Cancel();
                            return Error(why);
                        }
                        var left = Math.Max(1000, ActivateWaitMs - unchecked(Environment.TickCount - waitStart));
                        if (await Task.WhenAny(activation, Task.Delay(left, ct)).ConfigureAwait(false) != activation)
                            return Error($"Revit is switching to '{wanted}', and opening it is taking a while (a large model). The switch carries on; " +
                                         "nothing else was run. Try the call again in a moment.");
                        var error = await activation.ConfigureAwait(false);
                        return error is null ? JsonSerializer.Serialize(new { ok = true }) : Error(error);
                    }

                case "open_document":
                    if (Jobs.Running is { } inTheWay) return Error(Jobs.Busy(inTheWay).Text);
                    var file = root.GetProperty("path").GetString() ?? "";
                    if (!System.IO.File.Exists(file)) return Error($"There is no file at '{file}'. Check the path (the user's Documents and Downloads folders are common places).");
                    // Opening a document is only allowed from the external event, like switching. Not being picked up means
                    // nothing happened; once Revit has started, the opening runs to the end however long it takes.
                    using (var opening = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        var begun = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        var open = _dispatcher.InvokeFromEventAsync(app =>
                        {
                            begun.TrySetResult(true);
                            return ModelOpener.Open(app, file);
                        }, CancellationToken.None);
                        var taken = Task.WhenAny(open, begun.Task);
                        var held = await _dispatcher.WaitForPickupAsync(taken, "Opening the model", ActivateWaitMs, DialogWaitMs, ct).ConfigureAwait(false);
                        if (held is not null && !begun.Task.IsCompleted && !open.IsCompleted)
                            return Error(held + " The model will open once Revit is free; call list_revit_models to see it.");
                        if (await Task.WhenAny(open, Task.Delay(OpenWaitMs, ct)).ConfigureAwait(false) != open)
                            return JsonSerializer.Serialize(new
                            {
                                ok = true,
                                text = $"Revit is opening '{System.IO.Path.GetFileName(file)}', which takes a while for a large model. It carries on by itself. " +
                                       "Call list_revit_models in a minute or two: when the model is listed, choose it with use_revit_model. " +
                                       "If Revit shows as waiting on a dialog there, ask the user to answer it.",
                            });
                        var opened = await open.ConfigureAwait(false);
                        return opened.Error is not null ? Error(opened.Error) : JsonSerializer.Serialize(new { ok = true, title = opened.Title, text = opened.Text });
                    }

                case "call_tool":
                    var name = root.GetProperty("name").GetString() ?? "";
                    var args = root.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object
                        ? a.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone())
                        : new Dictionary<string, JsonElement>();
                    var fromChat = root.TryGetProperty("origin", out var origin) && origin.ValueKind == JsonValueKind.String && origin.GetString() == "chat";
                    // One of the chat's parallel jobs (its own session): its changes take turns with the other jobs'.
                    var jobKey = fromChat && root.TryGetProperty("job", out var jk) && jk.ValueKind == JsonValueKind.String && jk.GetString() is { Length: > 0 } k ? k : null;
                    // The chat shown in the pane is the main chat; a chat left working in the background takes turns like a job.
                    jobKey = Chat.JobBoard.Caller(jobKey, Chat.ChatJobs.Shown);
                    // Pause all (Chat.JobPause): a job's call while paused runs nothing; one that runs counts as in Revit, so
                    // the job's process is ended only once it has none (never in the middle of a change).
                    var paused = jobKey is not null && !Chat.JobBoard.IsChatKey(jobKey) ? Chat.JobPause.Enter(jobKey) : null;
                    ToolResult result;
                    if (paused is not null) result = ToolResult.Error(paused);
                    else
                    {
                        try { result = await CallTool(name, args, fromChat, ct, jobKey: jobKey).ConfigureAwait(false); }
                        finally { if (jobKey is not null && !Chat.JobBoard.IsChatKey(jobKey)) Chat.JobPause.Exit(jobKey); }
                    }
                    // Messages the user typed while the chat task ran go with the answer Claude reads now (any tool's,
                    // "still running" too). Not when the caller has gone: they then stay queued, and the chat sends
                    // what is left when the turn ends. A job's calls never take them: they are the main chat's.
                    // A view the chat looked at: it goes to the phone with the reply when the phone asked (PhonePictures).
                    if (fromChat && result is { IsError: false, PngImage: { Length: > 0 } png } && name.EndsWith("capture_view_image", StringComparison.Ordinal)
                        && (jobKey is null || Chat.JobBoard.IsChatKey(jobKey)))
                        Phone.PhonePictures.Keep(jobKey, png, DateTime.UtcNow);
                    if (fromChat && jobKey is null && !ct.IsCancellationRequested) result = result with { Text = JobNotes.Attach(name, result.Text) };
                    // A job's own: what the user or a teammate sent it while it worked goes with this step's answer.
                    else if (fromChat && jobKey is not null && !ct.IsCancellationRequested && Chat.ChatJobs.TakeAsides(jobKey, name) is { } aside)
                        result = result with { Text = JobText.Add(result.Text, null, aside) };
                    return JsonSerializer.Serialize(new
                    {
                        text = result.Text,
                        isError = result.IsError,
                        pngBase64 = result.PngImage is null ? null : Convert.ToBase64String(result.PngImage),
                    });

                default:
                    return Error("unknown method");
            }
        }
        catch (Exception ex)
        {
            return Error($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>How long a call waits for Revit to pick it up before concluding Revit is in an edit mode or a dialog.</summary>
    private const int StartWaitMs = 20000;

    /// <summary>A read Revit didn't take is tried this many more times, this long each, before the user is asked.</summary>
    private const int ReadRetries = 2, ReadRetryMs = 8000;

    /// <summary>How long switching models may wait for Revit (the connector waits 20 s for the answer).</summary>
    private const int ActivateWaitMs = 12000;

    /// <summary>How long an open_revit_model call waits for the model before answering that it is still opening.</summary>
    private const int OpenWaitMs = 50000;

    /// <summary>A modal dialog open this long ends the wait early: Revit runs no add-in work behind one.</summary>
    private const int DialogWaitMs = 4000;

    /// <summary>A short "why Revit isn't answering" for pings, or null when there is nothing to say.</summary>
    private static string? Blocked(RevitBlock.State state) => state.Kind switch
    {
        RevitBlock.Kind.Dialog => string.IsNullOrWhiteSpace(state.Title) ? "a dialog is open in Revit" : $"a dialog is open in Revit: '{state.Title!.Trim()}'",
        RevitBlock.Kind.NotResponding => "Revit is busy with a long operation of its own",
        RevitBlock.Kind.EditMode => "Revit is in an edit mode",
        _ => null,
    };

    /// <summary>How long a call waits for its result before returning "still running" (the connector gives up later than this).</summary>
    private const int InlineWaitMs = 45000;

    private async Task<ToolResult> CallTool(string name, Dictionary<string, JsonElement> args, bool fromChat, CancellationToken ct, int handoffs = 0,
        string? jobKey = null)
    {
        // A PC without a valid key runs no tools (Licensing/LicenseState; TritoRevit's shared tools aren't licensed).
        if (!App.Shared && !Licensing.LicenseState.Allowed)
            return ToolResult.Error("Sketch ProMax isn't licensed on this PC, so its tools are off. Tell the user to click License on the " +
                                    "Sketch ProMax tab and send the PC code shown there to whoever gave them Sketch ProMax, for a key.");
        // Job questions are answered here, without Revit's thread, so they work while Revit is busy.
        if (name == "wait_for_job") return await WaitForJobTool.AnswerAsync(new ToolArgs(args), ct, fromChat ? jobKey : null).ConfigureAwait(false);
        if (name == "cancel_job") return CancelJobTool.Cancel(new ToolArgs(args));
        // The chat's parallel jobs: only the main chat of the pane manages them (not a job, not the desktop app).
        // A chat working in the background (its chat key) manages its own jobs as the shown chat does.
        // A Claude outside Revit (the desktop app) may list, start, message, pause and continue the shown chat's jobs, without Revit's turn (bug 182).
        if (name == ChatJobsTool.ToolName) return ChatJobsTool.Answer(new ToolArgs(args), coordinator: !fromChat || jobKey is null || Chat.JobBoard.IsChatKey(jobKey),
            jobKey: fromChat ? jobKey : null, outside: !fromChat);
        if (name == AutoSyncTool.ToolName) return AutoSyncTool.Answer(new ToolArgs(args));
        // The chat's Questions tab: the coordinator's and the jobs' questions to the user.
        // A note needs nothing from Revit: while Revit is busy it is saved here instead of waiting (bug 116).
        if (name == "memory_note" && (Jobs.Running is not null || _dispatcher.IsRunning)) return MemoryNoteTool.Answer(new ToolArgs(args));
        if (name == ChatQuestionsTool.ToolName) return ChatQuestionsTool.Answer(new ToolArgs(args), fromChat, fromChat ? jobKey : null);
        // An autopilot's question to the user on their phone: answered here, it may wait for the reply.
        if (name == AskUserTool.ToolName) return await AskUserTool.AnswerAsync(new ToolArgs(args), fromChat, jobKey, ct).ConfigureAwait(false);
        // A call of the main chat's task (its card, Pause, Skip step, Stop, Undo all and typed notes); a job's calls are its own.
        var task = fromChat && jobKey is null;

        if (name == "run_learned_tool" && args.TryGetValue("name", out var inner) && inner.ValueKind == JsonValueKind.String
            && LearnedTools.Load(inner.GetString()!) is { } learned)
        {
            // Run the learned tool itself, so it gets its own approval, transaction and log entry.
            name = learned.Name;
            args = args.TryGetValue("arguments", out var a) && a.ValueKind == JsonValueKind.Object
                ? a.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone())
                : new Dictionary<string, JsonElement>();
        }
        var tool = _registry.Find(name);
        if (tool is null) return ToolResult.Error($"Unknown tool '{name}'.");
        // A job that only reads (a check of a teammate's work, a goal reviewer, reading before a plan): it reports what needs fixing.
        if (tool.ModifiesModel && fromChat && jobKey is not null && Chat.ChatJobs.IsCheck(jobKey))
            return ToolResult.Error($"This job only reads (it checks work, or reads before the plan is approved), so it can't change the model ({tool.Name} changes it). " +
                                    "Read and check only, and put what needs changing in your answer, ending with the line your task asks for.");
        // Another chat already works on this model (an Autopilot run, or a coordinator with jobs): the shown chat's change goes to it.
        if (tool.ModifiesModel && fromChat && Chat.ChatJobs.ChangeRefusal(jobKey) is { } handed) return ToolResult.Error(handed);
        // A job that changes the model gets its work checked when it finishes (JobReview.Wanted); one that only reads doesn't.
        if (tool.ModifiesModel && fromChat && jobKey is not null) Chat.ChatJobs.ChangesModel(jobKey);

        var key = HandoffKeys.Call(name, args);
        if (Jobs.Running is { Continuation: { } rest } held && held.Key == key)
        {
            // The same call again (Claude retried it) while its hand-off waits for the user: wait for that one, so the
            // user sees one card or window and Continue runs the work once.
            await Task.WhenAny(rest, Task.Delay(InlineWaitMs, ct)).ConfigureAwait(false);
            if (rest.IsCompleted) return rest.Status == TaskStatus.RanToCompletion ? rest.Result : Jobs.Status(held);
            return StillRunning(held);
        }
        // The chat task's Pause, Skip step and Stop between steps: a pause waits here, off Revit's thread, so Revit stays free.
        if (task && JobControl.Current is { } control && await BeforeStep(control, tool.Name, ct).ConfigureAwait(false) is { } early) return early;

        // Code is compiled here, off Revit's thread, before the call asks for its turn (bug 186): Revit then only runs it.
        await PrecompileAsync(tool, args).ConfigureAwait(false);

        // Auto sync (Settings > Chat, Revit.AutoSync): while the model is synchronized every call waits, and a model that
        // reached the set number of changes is synchronized before the next change; then the work carries on.
        string? synced = null;
        if (tool.ModifiesModel && Revit.AutoSync.MaybeDue()) synced = await SyncFirstAsync(jobKey, ct).ConfigureAwait(false);
        else if (jobKey is null) await AfterSyncAsync(ct).ConfigureAwait(false);
        ToolResult Noted(ToolResult r) => synced is null ? r : r with { Text = "Auto sync: " + synced + "\n\n" + r.Text };

        Job? job;
        JobTurns.Ticket? turn = null;
        if (jobKey is null)
        {
            // The main chat, the desktop app or another outside caller: it goes to the front of the line and runs right after
            // the call Revit is running now, instead of being refused as busy while the jobs' calls come back to back (bug 182).
            job = await TakeFrontTurnAsync(tool, ct).ConfigureAwait(false);
            if (job is null) return Jobs.Busy(Jobs.Running);
        }
        else
        {
            // A parallel job waits instead: a change for its turn in the one line (the applier), any call for Revit to be free and rested.
            (job, turn) = await TakeTurnAsync(jobKey, tool, ct).ConfigureAwait(false);
            if (job is null) return ToolResult.Error(ct.IsCancellationRequested ? "The call was cancelled while it waited its turn; nothing was run."
                : $"{tool.Name} waited more than {(int)TurnWait.TotalMinutes} minutes for its turn in Revit, so nothing was run. Call it again to wait again.");
        }
        job.Key = key;
        job.Owner = fromChat ? jobKey : null;
        // From here until job.Task is set, an exception would leave a job that holds Revit "busy" for ever (bug 87: the
        // dispatcher refuses work while Sketch ProMax switches to an update): it ends the job with the reason instead.
        CancellationTokenSource queued;
        Task<ToolResult> firstCall;
        try
        {
        // Dropped while still queued if the caller goes away or cancel_job asks; once started it runs to the end.
        queued = CancellationTokenSource.CreateLinkedTokenSource(ct, job.Abandon.Token);
        job.CanContinue = true;
        firstCall = _dispatcher.InvokeAsync(app =>
        {
            if (!job.TryStart()) return ToolResult.Error("Dropped before Revit started it; nothing was changed.");
            Jobs.Running = job;
            job.StartedSignal.TrySetResult(true);
            // The chat task this call belongs to, for its whole run (a later task gets a control of its own).
            var chat = task ? JobControl.Current : null;
            JobControl.Tool = chat;
            if (task)
            {
                JobFeed.StepStarted(tool.Name);
                JobUndo.BeginTool();
            }
            // Every way out of a chat call ends its step (the feed, and a skip is used up), rejected or not.
            ToolResult Ended(ToolResult r) => task && job.Continuation is null ? AfterStep(chat, tool.Name, r) : r;
            // A job the user took over keeps only their own changes (Chat.HandEdits): this call's are Sketch ProMax's.
            Chat.HandEdits.ToolStarted();
            try
            {
                // Time saved and AI time: from here (the approval wait included) to the end of the run.
                TimeLog.BeginTool(app, tool, fromChat);
                if (app.ActiveUIDocument is null) return Ended(ToolResult.Error("No model is open in this Revit window. Open one with open_revit_model (its file path), or ask the user to open one."));
                // A batch of this call may stop at an item boundary to synchronize (auto sync); nothing else may.
                Revit.AutoSync.Seen(app.ActiveUIDocument.Document);
                // An autopilot (this window's, or another window's reaching this one) backs up each model before its first change.
                if (fromChat && tool.ModifiesModel && Chat.Autopilot.Unattended) Revit.AutopilotBackups.Ensure(app.ActiveUIDocument.Document);
                Revit.AutoSync.InCallNow(true);
                // Whether to ask first (Approvals, ApprovalPolicy): risky calls and the always-asked ones always; normal
                // changes per the approval level, unless the task is approved or the user said not to ask about the tool
                // again. From the chat this dialog is the only prompt the user sees (Claude Code runs there without its own).
                // Before anyone is asked to approve it: code that closed Revit before is refused, and a whole-model scan is held once to be split (bug 139).
                // The reader copy answers reads only, and never saves (bug 195).
                if (Revit.ReaderCopy.IsReader && tool.ModifiesModel)
                    return Ended(ToolResult.Error("This is the reader copy, which only reads: make changes in the user's Revit (call without from_copy)."));
                var code = CrashedCode.CodeOf(args);
                if (CrashedCode.Refusal(tool.Name, code) is { } refused) return Ended(ToolResult.Error(refused));
                if (CrashedCode.WholeModelScan(tool.Name, code) is { } split) return Ended(ToolResult.Error(split));
                // A view Revit closed on is not changed again by itself, and annotations Revit refused there are not retried (bug 171).
                var modelTitle = app.ActiveUIDocument.Document.Title;
                // A full disk, low memory or Revit's window handles nearly used up: a job step waits instead of closing Revit (bug 176).
                if (fromChat && CrashSigns.Check(tool.Name, tool.ModifiesModel, app.ActiveUIDocument.Document.PathName) is { } crashSign) return Ended(ToolResult.Error(crashSign));
                if (tool.ModifiesModel && CrashedCode.ViewRefusal(tool.Name, modelTitle, args, code) is { } crashedView) return Ended(ToolResult.Error(crashedView));
                if (tool.ModifiesModel && ViewGuard.Before(modelTitle, tool.Name, args, code, DateTime.UtcNow) is { } refusedAgain) return Ended(ToolResult.Error(refusedAgain));
                var decision = Approvals.Decide(app, tool, args, fromChat, chat);
                // A tool with its own approval dialog (the package plan, each redline) asks a normal change there instead.
                var askHere = !Revit.ReaderCopy.IsReader && decision.Ask && !(decision.CanSilence && Approvals.OwnDialog(tool.Name));
                Approvals.Call = new Approvals.CallState(decision, chat, askHere);
                if (askHere && !Approvals.Ask(tool, args, decision, chat)) return Ended(ToolResult.Error("The user rejected this change in Revit. Ask them how to proceed."));
                RunningCall.Begin(fromChat ? "the chat" : "Claude", tool.Name, app.ActiveUIDocument.Document.Title, args);
                Revit.UnattendedDialogs.BeginCall(app.ActiveUIDocument.Document, Revit.UnattendedDialogs.Who(jobKey));
                ToolResult result;
                // A parallel job's step leaves no view open and says what it changed (bug 192).
                var views = Revit.JobViews.Start(app, jobKey is not null && !Chat.JobBoard.IsChatKey(jobKey));
                try
                {
                    result = FailureGuard.Run(() =>
                    {
                        try { return tool.Execute(app, new ToolArgs(args)); }
                        catch (ManualStepException manual) { return Handoff.FromException(tool, app, new ToolArgs(args), manual); }
                        catch (OperationCanceledException ex) when (job.CancelRequested || chat?.Halting == true) { return ToolResult.Error(JobControl.EndedEarly(ex.Message)); }
                        catch (Exception ex) { return ToolResult.Error(Describe(tool, ex)); }
                    });
                }
                finally { RunningCall.End(); }
                result = Revit.JobViews.End(app, views, tool, result);
                if (tool.ModifiesModel && result.IsError)
                {
                    var errors = FailureGuard.LastErrors.Concat(result.Text.Split('\n').Where(l => ViewGuard.KindOf(l) is not null)).ToList();
                    if (ViewGuard.Refused(modelTitle, tool.Name, args, errors, DateTime.UtcNow) is { } skipThem) result = result with { Text = result.Text + "\n" + skipThem };
                }
                result = Revit.AutoSync.Noted(result);
                // Revit closed during a call before this start: the chat hears it once, with its next answer (bug 139).
                if (CrashedCode.TakeNote() is { } closed) result = result with { Text = "Sketch ProMax: " + closed + "\n\n" + result.Text };
                ActivityLog.Write(app.ActiveUIDocument?.Document?.Title ?? "", tool, args, result);
                // Changes that worked, with their whole arguments, so redo_steps can do the work again after a crash.
                if (tool.ModifiesModel && !result.IsError)
                    RedoLog.Write(app.ActiveUIDocument?.Document?.Title ?? "", tool.Name, System.Text.Json.JsonSerializer.Serialize(args), result.Text);
                TimeLog.EndTool(result);
                return Ended(Capped(result));
            }
            finally
            {
                Chat.HandEdits.ToolEnded();
                TimeLog.EndTool(null); // rejected or no model: only the wait is counted (no-op once ended above)
                Revit.AutoSync.InCallNow(false);
                Approvals.Call = null;
                if (task) JobUndo.EndTool();
                JobControl.Tool = null;
                // The chat step of a call that handed on ends with its continuation (Jobs.Follow).
                if (task && job.Continuation is not null) job.AfterContinuation = r => AfterStep(chat, tool.Name, r);
                // A tool that handed on to a continuation (the field test) is still running: the continuation ends the job.
                if (job.Continuation is null)
                {
                    job.Finished = DateTime.UtcNow;
                    Jobs.Running = null;
                }
                // A read that goes on in short steps lets the other calls in between them (bug 176).
                else if (!tool.ModifiesModel) Jobs.LetOthersIn(job);
            }
        }, queued.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (turn is not null) JobTurns.Shared.Leave(turn);
            ActivityLog.Note("job_not_queued", $"job {job.Id} ({tool.Name}): {ex.GetBaseException().Message}");
            return job.FailBeforeStart(ex is InvalidOperationException ? ex.Message : $"Revit couldn't take the call ({ex.GetBaseException().Message}).");
        }
        job.Task = Jobs.Follow(job, firstCall);
        // A parallel job's call holds its turn until its Revit job ends (a "still running" answer doesn't give it back),
        // and Revit gets its breather before the next job's call, after any call (the main chat's too).
        _ = job.Task.ContinueWith(_ =>
        {
            // A change that brought the model to the auto-sync limit: synchronize now, before the next call of any job.
            if (tool.ModifiesModel && Revit.AutoSync.MaybeDue()) _ = SyncFirstAsync(null, CancellationToken.None);
            JobTurns.Shared.Rested(job.Elapsed);
            if (turn is not null) JobTurns.Shared.Leave(turn);
            if (jobKey is not null) Interlocked.Exchange(ref _frontStreak, 0); // a job's call ran: front calls may jump again
            if (jobKey is not null) Chat.ChatJobs.SetActivity(jobKey, ""); // thinking again
        }, TaskScheduler.Default);

        // Revit picks work up within a second when idle. If it doesn't, it is showing a dialog (said within a few seconds,
        // with its title), busy with a long operation of its own, in an edit mode, or running a command of its own: say
        // which rather than time out. The wait asks Revit again every second.
        var pickedUp = Task.WhenAny(job.Task, job.StartedSignal.Task);
        var why = await _dispatcher.WaitForPickupAsync(pickedUp, $"{tool.Name} (job {job.Id})", StartWaitMs, DialogWaitMs, ct).ConfigureAwait(false);
        // A parallel job's call isn't dropped or handed to a card nobody sees: it stays queued and runs as soon as Revit
        // takes work again, the job shows Waiting for Revit to be free (JobWatch leaves it alone), and the chat says once
        // what holds Revit (19 Nov 2026: Revit took nothing for 32 minutes and two jobs were stopped and split).
        if (why is not null && jobKey is not null && !ct.IsCancellationRequested && !pickedUp.IsCompleted)
            why = await WaitWhileHeldAsync(pickedUp, tool, job.Id, why, jobKey, ct).ConfigureAwait(false);
        // The chat's own call: a busy Revit, or anything while nobody is there, is waited for and the call carries on when
        // Revit takes it, instead of a card waiting for a click (bug 198).
        else if (why is not null && fromChat && !ct.IsCancellationRequested && !pickedUp.IsCompleted
                 && RevitBlock.WaitQuietly(_dispatcher.Blocker().Kind, Chat.Away.On || Chat.Autopilot.Unattended || Revit.SwitchGate.SinceInput() >= Chat.Away.NoInputFor))
        {
            ActivityLog.Note("busy_waited_itself", $"{tool.Name} (job {job.Id}): Revit busy ({_dispatcher.Blocker().Kind}); the chat waits for it by itself, no card");
            why = await WaitWhileHeldAsync(pickedUp, tool, job.Id, why, null, ct).ConfigureAwait(false);
            if (why is null) ActivityLog.Note("busy_waited", $"{tool.Name} (job {job.Id}): Revit took it, the chat carried on");
        }
        // A read changes nothing, so before asking the user it is tried again quietly (it stays queued and Revit is asked
        // again), unless a dialog or a hung Revit says waiting can't help.
        for (var retry = 0; why is not null && !tool.ModifiesModel && retry < ReadRetries && !ct.IsCancellationRequested
                            && !pickedUp.IsCompleted && _dispatcher.Blocker().Kind is not (RevitBlock.Kind.Dialog or RevitBlock.Kind.NotResponding); retry++)
            why = await _dispatcher.WaitForPickupAsync(pickedUp, $"{tool.Name} (job {job.Id}, try {retry + 2})", ReadRetryMs, DialogWaitMs, ct).ConfigureAwait(false);
        // Only "dropped" when the bridge, not Revit, won the race: otherwise the job is running and is waited for below.
        if (why is not null && !ct.IsCancellationRequested && job.TryAbandon())
        {
            // A job's call that waited the whole time: nothing ran; it says so (WaitWhileHeldAsync told the user already).
            if (jobKey is not null) return ToolResult.Error(why);
            // Only the user can end an edit mode or answer a dialog: hand it over, and send the call again on Continue.
            if (handoffs >= 3) return ToolResult.Error(why);
            return await HandOverBlocked(key + "\n#" + handoffs, name, args, fromChat, tool.Name, why, handoffs, ct, jobKey).ConfigureAwait(false);
        }

        await Task.WhenAny(job.Task, Task.Delay(InlineWaitMs, ct)).ConfigureAwait(false);
        if (job.Task.IsCompleted)
        {
            job.Delivered = true;
            return Noted(job.Task.Status == TaskStatus.RanToCompletion ? job.Task.Result : Jobs.Status(job));
        }
        return Noted(StillRunning(job));
    }

    // ---- Revit taking no work ------------------------------------------------------------------------------------

    /// <summary>
    /// A parallel job's call Revit didn't pick up (<see cref="StartWaitMs"/>): Revit takes no work at all, held by a
    /// command, a dialog or an edit mode of its own. The call stays queued for up to <see cref="TurnWait"/> and runs the
    /// moment Revit is free; meanwhile the job shows <see cref="Chat.JobBoard.Blocked"/> and the chat says once what holds
    /// Revit and how to free it. Null when the call was picked up, else why it never was (nothing ran).
    /// </summary>
    private async Task<string?> WaitWhileHeldAsync(Task pickedUp, IRevitTool tool, int id, string why, string? jobKey, CancellationToken ct)
    {
        var state = await _dispatcher.BlockerAsync().ConfigureAwait(false);
        var busy = "";
        try { busy = Revit.FreezeWatch.Cause().What; } catch (Exception) { /* the journal can't be read: no name */ }
        if (jobKey is not null) Chat.ChatJobs.SetActivity(jobKey, Chat.JobBoard.Blocked);
        var line = RevitBlock.HeldLine(state, busy);
        ActivityLog.Note("revit_held", $"{tool.Name} (job {id}) waits for Revit: {state.Kind}, last command {busy}");
        Chat.ChatPane.RevitHeld(line);
        var started = DateTime.UtcNow;
        var tries = 0;
        var heard = _dispatcher.Heard;
        var heldSince = started - TimeSpan.FromMilliseconds(StartWaitMs);
        try
        {
            while (!pickedUp.IsCompleted && !ct.IsCancellationRequested && DateTime.UtcNow - started < TurnWait)
            {
                await _dispatcher.WaitForPickupAsync(pickedUp, $"{tool.Name} (job {id}, still waiting)", HeldStepMs, int.MaxValue / 2, ct).ConfigureAwait(false);
                if (pickedUp.IsCompleted || ct.IsCancellationRequested) break;
                // Nobody at Revit and a command left open (no dialog, no edit mode): Esc ends it, so the jobs don't wait for
                // nothing (19 Nov 2026: a Spot Elevation left open held every job for 16 minutes while the user was away).
                // Revit idled or ran other work meanwhile: it isn't held by a command, only busy; start the count again.
                if (_dispatcher.Heard != heard) { heard = _dispatcher.Heard; heldSince = DateTime.UtcNow; continue; }
                var now = await _dispatcher.BlockerAsync().ConfigureAwait(false);
                var activity = Revit.FreezeWatch.Activity();
                var cause = Revit.FreezeWatch.Cause();
                if (!RevitBlock.EndCommandNow(now.Kind, DateTime.UtcNow - heldSince, tries, Chat.Away.NobodyThere(Chat.Away.On || Chat.Autopilot.Unattended, Revit.SwitchGate.SinceInput()),
                        activity.Quiet, Revit.FreezeCause.IsLongWork(cause)))
                {
                    if (Chat.Away.On || Chat.Autopilot.Unattended)
                        ActivityLog.Note("revit_esc_skipped", $"{tool.Name} (job {id}): Revit held {(int)(DateTime.UtcNow - heldSince).TotalSeconds} s, {now.Kind}, " +
                                                              $"{FreezeCause.Verdict(activity)} ({activity.CpuPercent}% processor), last command {cause.What}: not ended");
                    continue;
                }
                tries++;
                Revit.FreezeWatch.EndLeftCommand();
                ActivityLog.Note("revit_esc", $"{tool.Name} (job {id}): Revit took no work for {(int)(DateTime.UtcNow - heldSince).TotalMinutes} min while nobody was there " +
                                              $"(last command {cause.What}, {FreezeCause.Verdict(activity)}, {activity.CpuPercent}% processor); Esc pressed twice to end it (try {tries})");
                if (tries == 1)
                    Chat.Away.Note($"Revit took no work for two minutes{(busy.Length > 0 ? $" ({busy} was still open)" : "")}; Esc ended it so the jobs could carry on");
            }
        }
        catch (OperationCanceledException) { }
        if (pickedUp.IsCompleted)
        {
            if (jobKey is not null) Chat.ChatJobs.SetActivity(jobKey, tool.ModifiesModel ? Chat.JobBoard.Applying : Chat.JobBoard.Reading);
            return null;
        }
        if (jobKey is not null) Chat.ChatJobs.SetActivity(jobKey, "");
        return $"Revit took no work for {(int)TurnWait.TotalMinutes} minutes ({why}) Nothing was run. Tell the user in one sentence what " +
               "holds Revit (" + line + "); don't start other Revit work meanwhile.";
    }

    /// <summary>How long each wait step of a held call lasts (one activity-log line per step).</summary>
    private const int HeldStepMs = 60_000;

    // ---- Auto sync ----------------------------------------------------------------------------------------------

    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private int _syncWanted;

    /// <summary>True from the moment a call decides the model is due a sync until the sync ended: no new Revit work starts.</summary>
    private bool SyncPending => Volatile.Read(ref _syncWanted) > 0;

    /// <summary>
    /// Auto sync (Revit.AutoSync): pauses every job (no call starts Revit work while it is pending; one already running
    /// ends first), synchronizes the model with central from Revit's external event, and lets the work carry on. One sync
    /// at a time; a call that waited behind another's sync finds nothing due and goes on. The job's card says
    /// Synchronizing with central meanwhile. What happened, for the call's result, or null when nothing was synchronized.
    /// </summary>
    private async Task<string?> SyncFirstAsync(string? jobKey, CancellationToken ct)
    {
        Interlocked.Increment(ref _syncWanted);
        if (jobKey is not null) Chat.ChatJobs.SetActivity(jobKey, Chat.JobBoard.Syncing);
        var entered = false;
        try
        {
            await _syncGate.WaitAsync(ct).ConfigureAwait(false);
            entered = true;
            if (!Revit.AutoSync.MaybeDue()) return null;
            var started = DateTime.UtcNow;
            // Not while the user is using Revit either: a sync holds Revit 10-30 s and can't be cut short (Revit.GiveWay, bug 180).
            while (Jobs.Running is not null || _dispatcher.IsRunning || Revit.GiveWay.Present())
            {
                if (DateTime.UtcNow - started > TurnWait) return null;
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
            return await _dispatcher.InvokeFromEventAsync(app => Revit.AutoSync.RunDue(app), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            ActivityLog.Note("auto_sync", "didn't run: " + ex.Message);
            return null;
        }
        finally
        {
            Interlocked.Decrement(ref _syncWanted);
            if (entered) _syncGate.Release();
            if (jobKey is not null) Chat.ChatJobs.SetActivity(jobKey, "");
        }
    }

    /// <summary>A call of the main chat or the desktop app waits while a sync is pending instead of being told Revit is busy.</summary>
    private async Task AfterSyncAsync(CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        try
        {
            while (SyncPending && DateTime.UtcNow - started < TurnWait) await Task.Delay(200, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Compiles a code call's snippet (or a learned tool's) into the shared cache, off Revit's thread. Never throws.</summary>
    private static async Task PrecompileAsync(IRevitTool tool, IReadOnlyDictionary<string, JsonElement> args)
    {
        string? code = tool is LearnedTool learned ? learned.Code
            : tool.Name is "run_revit_code" or "run_revit_query_code" && args.TryGetValue("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(code)) return;
        try { await Task.Run(() => ScriptCompiler.Compile(code!)).ConfigureAwait(false); }
        catch (Exception) { /* compiled again on Revit's thread, which reports the errors */ }
    }

    private static async Task HeavyWaitAsync(string jobKey, string tool, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var shown = false;
        try
        {
            while (Revit.GiveWayMath.HeavyWaits(Revit.GiveWay.On, Revit.GiveWay.UsedWithin(Revit.GiveWayMath.QuietMinute), DateTime.UtcNow - started))
            {
                if (!shown) { shown = true; Chat.ChatJobs.SetActivity(jobKey, Chat.JobBoard.GivingWay); }
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (shown)
            {
                Chat.ChatJobs.SetActivity(jobKey, "");
                var waited = (int)(DateTime.UtcNow - started).TotalSeconds;
                if (waited >= 5) ActivityLog.Note("gave_way", $"{tool} waited {waited} s for a minute in which the user didn't use Revit");
            }
        }
    }

    /// <summary>The longest a parallel job's call waits for its turn and for Revit (its session allows longer: ClaudeCli.JobStart).</summary>
    internal static readonly TimeSpan TurnWait = TimeSpan.FromMinutes(30);

    /// <summary>A read lets the change at the front of the line go first once that change has waited this long for Revit.</summary>
    private static readonly TimeSpan ReadYieldsAfter = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A parallel job's call waits its turn. A change takes a ticket in the one line (JobTurns, the applier: changes are
    /// applied one at a time) and waits to be at the front; a read takes none and runs between changes, unless the change at
    /// the front has waited for Revit more than <see cref="ReadYieldsAfter"/>. Then any call waits for Revit to be free of
    /// other work and for Revit's breather after the last call, and creates its Revit job. The job's card and animation
    /// follow along (ChatJobs.SetActivity: waiting to apply, applying, reading; thinking again when the call ends). Returns
    /// the Revit job and the ticket (the caller gives it back when the job ends); a null job when the wait was cancelled or
    /// too long (no ticket is kept then).
    /// </summary>
    private async Task<(Job? Job, JobTurns.Ticket? Turn)> TakeTurnAsync(string jobKey, IRevitTool tool, CancellationToken ct)
    {
        // A link reload or a save holds Revit 20-90 s and can't be cut short (bug 186): it waits for a minute in which
        // the user doesn't use this Revit, at most GiveWayMath.HeavyCeiling. Before the line, so other changes go on.
        if (Revit.GiveWayMath.Heavy(tool.Name)) await HeavyWaitAsync(jobKey, tool.Name, ct).ConfigureAwait(false);
        var turns = JobTurns.Shared;
        var ticket = tool.ModifiesModel ? turns.Enter(jobKey, tool.Name) : null;
        Interlocked.Increment(ref _jobsWaiting);
        bool waited = false, got = false, syncing = false, givingWay = false;
        var started = DateTime.UtcNow;
        var gaveWaySince = default(DateTime);
        try
        {
            if (ticket is not null && turns.Position(ticket) > 1)
            {
                waited = true;
                void Moved() => Chat.ChatJobs.SetActivity(jobKey, Chat.JobBoard.WaitingToApply, Math.Max(1, turns.Position(ticket)));
                turns.Changed += Moved;
                try
                {
                    Moved();
                    if (!await turns.WaitAsync(ticket, TurnWait, ct).ConfigureAwait(false)) return (null, null);
                }
                finally { turns.Changed -= Moved; }
            }
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // The user answers in the chat or changes the model by hand: no job call starts until they pause (Revit.GiveWay, bug 180).
                // Paused from the Sketch ProMax window (all jobs, or the jobs using this Revit; bug 187): read off Revit's
                // thread, so it works while Revit is held. The call just waits; its turn-wait clock doesn't run meanwhile.
                var heldHere = Chat.Companion.HoldsHere;
                if (heldHere) started = DateTime.UtcNow;
                var userFirst = heldHere || Revit.GiveWay.Now();
                if (userFirst && !givingWay)
                {
                    givingWay = waited = true;
                    gaveWaySince = DateTime.UtcNow;
                    Chat.ChatJobs.SetActivity(jobKey, Chat.JobBoard.GivingWay);
                }
                else if (!userFirst && givingWay)
                {
                    givingWay = false;
                    var waitedS = (int)(DateTime.UtcNow - gaveWaySince).TotalSeconds;
                    if (waitedS >= 5) ActivityLog.Note("gave_way", Revit.GiveWayMath.Waited(tool.Name, waitedS));
                    if (ticket is not null) Chat.ChatJobs.SetActivity(jobKey, Chat.JobBoard.WaitingToApply, Math.Max(1, turns.Position(ticket)));
                    else Chat.ChatJobs.SetActivity(jobKey, "");
                }
                // A read lets a change that has waited for Revit a while go first; otherwise it runs between changes.
                // A call at the front of the line (the main chat's, the desktop app's: TakeFrontTurnAsync) goes first.
                if (!userFirst && !FrontWaiting && Jobs.Running is null && !_dispatcher.IsRunning && !SyncPending && turns.RestLeft == TimeSpan.Zero
                    && (ticket is not null || !turns.ChangeOverdue(ReadYieldsAfter)) && Jobs.TryCreate(tool.Name, out _) is { } job)
                {
                    var keep = ticket;
                    if (keep is not null) turns.Began(keep);
                    ticket = null; // handed to the caller
                    got = true;
                    Chat.ChatJobs.SetActivity(jobKey, keep is not null ? Chat.JobBoard.Applying : Chat.JobBoard.Reading);
                    return (job, keep);
                }
                if (DateTime.UtcNow - started > TurnWait) return (null, null);
                // Every job pauses while the model is synchronized with central (auto sync).
                if (SyncPending && !syncing && !givingWay)
                {
                    syncing = waited = true;
                    Chat.ChatJobs.SetActivity(jobKey, Chat.JobBoard.Syncing);
                }
                else if (!SyncPending && syncing)
                {
                    syncing = false;
                    if (ticket is not null) Chat.ChatJobs.SetActivity(jobKey, Chat.JobBoard.WaitingToApply, Math.Max(1, turns.Position(ticket)));
                    else Chat.ChatJobs.SetActivity(jobKey, "");
                }
                if (!waited && ticket is not null)
                {
                    waited = true;
                    Chat.ChatJobs.SetActivity(jobKey, Chat.JobBoard.WaitingToApply, 1);
                }
                await Task.Delay(Math.Max(50, Math.Min(400, (int)turns.RestLeft.TotalMilliseconds)), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { return (null, null); }
        finally
        {
            Interlocked.Decrement(ref _jobsWaiting);
            if (ticket is not null) turns.Leave(ticket);
            // Gave up waiting (cancelled or too long): back to thinking. A call that got Revit says so until it ends.
            if (!got && waited) Chat.ChatJobs.SetActivity(jobKey, "");
        }
    }

    // ---- The front of the line ---------------------------------------------------------------------------------------

    private readonly SemaphoreSlim _frontGate = new(1, 1);
    private int _frontWaiting, _frontStreak, _jobsWaiting;

    /// <summary>Front calls in a row before a waiting job's call goes first once.</summary>
    internal const int FrontStreakMax = 3;

    /// <summary>A front call waits for Revit: the jobs' next calls let it go first.</summary>
    private bool FrontWaiting => Volatile.Read(ref _frontWaiting) > 0;

    /// <summary>How long a front call waits for the call Revit runs now to end before it says Revit is busy.</summary>
    internal static readonly TimeSpan FrontWait = TimeSpan.FromMinutes(3);

    /// <summary>
    /// A call that isn't a parallel job's (the main chat shown in the pane, the desktop app, a Claude outside Revit): one
    /// at a time, it waits for the call Revit runs now (and a sync) to end, with no breather, and goes before the jobs'
    /// next calls. So control calls and quick looks no longer need someone to hunt for a free moment (bug 182: 15+
    /// minutes of retries to get a pause, an update or a new job in while jobs ran back to back). After
    /// <see cref="FrontStreakMax"/> front calls in a row a waiting job's call goes first once, so jobs aren't starved.
    /// Null when Revit stayed busy for <see cref="FrontWait"/> or the caller went away.
    /// </summary>
    private async Task<Job?> TakeFrontTurnAsync(IRevitTool tool, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var entered = false;
        Interlocked.Increment(ref _frontWaiting);
        try
        {
            if (!await _frontGate.WaitAsync(FrontWait, ct).ConfigureAwait(false)) return null;
            entered = true;
            var waitedForJob = false;
            while (DateTime.UtcNow - started < FrontWait)
            {
                ct.ThrowIfCancellationRequested();
                // Fair to the jobs: after a few front calls in a row, a job that waits gets one call in first.
                var letJobGo = FrontStreakMax <= Volatile.Read(ref _frontStreak) && Volatile.Read(ref _jobsWaiting) > 0 && !waitedForJob;
                if (letJobGo)
                {
                    waitedForJob = true;
                    Interlocked.Decrement(ref _frontWaiting);
                    try
                    {
                        var until = DateTime.UtcNow.AddSeconds(30);
                        while (Volatile.Read(ref _frontStreak) != 0 && DateTime.UtcNow < until) await Task.Delay(100, ct).ConfigureAwait(false);
                    }
                    finally { Interlocked.Increment(ref _frontWaiting); }
                    continue;
                }
                if (Jobs.Running is null && !_dispatcher.IsRunning && !SyncPending && Jobs.TryCreate(tool.Name, out _) is { } job)
                {
                    Interlocked.Increment(ref _frontStreak);
                    var waited = (int)(DateTime.UtcNow - started).TotalSeconds;
                    if (waited >= 5) ActivityLog.Note("front_turn", $"{tool.Name} waited {waited} s at the front of the line");
                    return job;
                }
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
            return null;
        }
        catch (OperationCanceledException) { return null; }
        finally
        {
            Interlocked.Decrement(ref _frontWaiting);
            if (entered) _frontGate.Release();
        }
    }

    /// <summary>How long a call waits at a paused chat task before telling Claude to send it again (the connector waits longer).</summary>
    private const int PauseWaitMs = 40000;

    /// <summary>
    /// Before a chat tool call starts: waits while the task is paused, and answers for the step when the user pressed
    /// Skip step or Stop meanwhile (nothing runs then). Null: run the call.
    /// </summary>
    private static async Task<ToolResult?> BeforeStep(JobControl control, string tool, CancellationToken ct)
    {
        if (control.EnterPause() || control.State == JobState.Paused)
        {
            JobFeed.SetPaused(true);
            try { await control.WaitWhilePausedAsync(PauseWaitMs, ct).ConfigureAwait(false); }
            finally { JobFeed.SetPaused(false); }
            if (control.State == JobState.Paused) return ToolResult.Error(JobControl.PausedText);
        }
        switch (control.State)
        {
            case JobState.Skipping:
                control.StepEnded();
                JobFeed.StepEnded(tool, "skipped", "skipped by the user before it started");
                return new ToolResult(JobControl.SkippedText + " (It was skipped before it started; nothing was run.)");
            case JobState.Stopping:
                JobFeed.StepEnded(tool, "stopped", "the user stopped the task before it started");
                return ToolResult.Error(JobControl.StoppedText + " (Nothing of this step was run.)");
        }
        return null;
    }

    /// <summary>
    /// A chat tool call ended: says Skip step or Stop first and ends the step in the job feed. The user's messages are
    /// added where the answer goes back to Claude (a result collected later by wait_for_job carries them then).
    /// </summary>
    private static ToolResult AfterStep(JobControl? control, string tool, ToolResult result)
    {
        var text = JobControl.AfterStep(control, tool, result.Text, result.IsError, out var state, notes: false);
        var reason = state == "failed" ? (result.Text.Replace("\r", "").Split('\n').FirstOrDefault(l => l.Trim().Length > 0) ?? "") : "";
        JobFeed.StepEnded(tool, state, reason.Length > 200 ? reason.Substring(0, 200) + "…" : reason);
        // A skipped step is not an error: Claude should move on, not try it again.
        return result with { Text = text, IsError = state != "skipped" && result.IsError };
    }

    private static ToolResult StillRunning(Job job) => new(JsonSerializer.Serialize(new
    {
        status = "still running in Revit",
        job = job.Id, tool = job.Tool, elapsed = Jobs.Duration(job.Elapsed), progress = job.Progress(),
        next = $"Call wait_for_job (a sketch-promax tool) with job_id {job.Id} to wait for the result; it is kept when it finishes. Don't send other model work meanwhile, " +
               "and use cancel_job if it should stop.",
    }));

    /// <summary>One hand-off for a call Revit didn't take, shared by every identical call while it is open.</summary>
    private sealed class BlockedCall
    {
        public readonly CancellationTokenSource Stop = new();
        public readonly TaskCompletionSource<ToolResult> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Waiters;
    }

    private readonly Dictionary<string, BlockedCall> _blocked = new();

    /// <summary>
    /// Hands a call Revit didn't take to the user, once per identical call: a retry while the step is open waits for the
    /// same answer (one card or window), and Continue sends the call again once; every waiter gets that one result.
    /// The step closes as Stop only when every caller has gone.
    /// </summary>
    private async Task<ToolResult> HandOverBlocked(string key, string name, Dictionary<string, JsonElement> args, bool fromChat, string tool, string why,
        int handoffs, CancellationToken ct, string? jobKey)
    {
        BlockedCall entry;
        bool first;
        lock (_blocked)
        {
            first = !_blocked.TryGetValue(key, out entry!);
            if (first) _blocked[key] = entry = new BlockedCall();
            entry.Waiters++;
        }
        if (first) _ = Task.Run(() => RunBlocked(entry, key, name, args, fromChat, tool, why, handoffs, jobKey));
        try
        {
            var gone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (ct.Register(() => gone.TrySetResult(true)))
            {
                if (await Task.WhenAny(entry.Result.Task, gone.Task).ConfigureAwait(false) != entry.Result.Task)
                    return ToolResult.Error("The call was cancelled while the user was asked to free Revit.");
            }
            return await entry.Result.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_blocked)
            {
                if (--entry.Waiters == 0 && !entry.Result.Task.IsCompleted)
                    try { entry.Stop.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task RunBlocked(BlockedCall entry, string key, string name, Dictionary<string, JsonElement> args, bool fromChat, string tool, string why, int handoffs,
        string? jobKey)
    {
        ToolResult result;
        try
        {
            var step = await BlockedStep(tool).ConfigureAwait(false);
            result = await Handoff.AskBlocked(step, entry.Stop.Token).ConfigureAwait(false)
                ? await CallTool(name, args, fromChat, entry.Stop.Token, handoffs + 1, jobKey).ConfigureAwait(false)
                : ToolResult.Error(why);
        }
        catch (Exception ex) { result = ToolResult.Error($"{ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            lock (_blocked) { if (_blocked.TryGetValue(key, out var open) && open == entry) _blocked.Remove(key); }
        }
        entry.Result.TrySetResult(result);
    }

    /// <summary>
    /// The hand-off for a call Revit didn't take: what is holding Revit and how the user frees it, in one short line each,
    /// naming the step as the user would ("reading your model"), never by its tool id (RevitBlock.Card).
    /// </summary>
    private async Task<HandoffStep> BlockedStep(string tool)
    {
        var state = await _dispatcher.BlockerAsync().ConfigureAwait(false);
        return RevitBlock.Card(state, RevitBlock.Friendly(tool, _registry.Find(tool)?.ModifiesModel ?? true));
    }

    /// <summary>Makes the named open model the active one, so tools act on it. Returns an error message or null.</summary>
    private static string? Activate(UIApplication app, string title)
    {
        var doc = app.Application.Documents.Cast<Autodesk.Revit.DB.Document>()
            .Where(d => !d.IsFamilyDocument && !d.IsLinked && !SketchProMax.Revit.ChangeKeeper.IsKept(d))
            .FirstOrDefault(d => string.Equals(d.Title, title, StringComparison.OrdinalIgnoreCase));
        if (doc is null) return $"'{title}' is not open in this Revit session.";
        if (app.ActiveUIDocument?.Document.Equals(doc) == true) return null;
        if (RevitTargets.NeverSaved(doc.PathName)) return $"'{title}' has never been saved (a new model or a detached copy), so Revit can't switch to it by itself. Ask the user to click its tab in Revit; nothing else is needed.";
        try
        {
            app.OpenAndActivateDocument(doc.PathName);
            return null;
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException)
        {
            return $"Revit could not switch to '{title}' ({ex.Message}). Ask the user to click into its window in Revit.";
        }
    }

    /// <summary>
    /// Asks the user before a tool runs whose code is new (a learned tool started from the ribbon or a recipe) or that is
    /// always asked about. Call on Revit's main thread. Approving a learned tool also approves its code, so it isn't asked
    /// about again until the code changes. <paramref name="reason"/>: why it is asked.
    /// </summary>
    internal static bool Approve(IRevitTool tool, IReadOnlyDictionary<string, JsonElement> args, string? reason = null) =>
        Approvals.Ask(tool, args, new ApprovalDecision(true, AskKind.Risky,
            reason ?? (tool is LearnedTool ? "This learned tool's code has not been allowed on this PC yet, or it changed since. Read it in the details." : "Check the details before you allow it.")),
            null);

    /// <summary>An unexpected exception, with where it happened so a bug report can be fixed without guessing.</summary>
    internal static string Describe(IRevitTool tool, Exception ex)
    {
        if (ex is System.Reflection.TargetInvocationException { InnerException: { } inner }) ex = inner;
        var expected = ex is ArgumentException and not ArgumentNullException || ex is InvalidOperationException
                       || ex is Autodesk.Revit.Exceptions.ArgumentException || ex is Autodesk.Revit.Exceptions.InvalidOperationException;
        if (expected) return ex.Message;
        var frame = new System.Diagnostics.StackTrace(ex, false).GetFrames()?
            .Select(f => f.GetMethod())
            .FirstOrDefault(m => m?.DeclaringType?.Namespace?.StartsWith("SketchProMax", StringComparison.Ordinal) == true);
        var where = frame is null ? "" : $" in {frame.DeclaringType!.Name}.{frame.Name}";
        return $"{tool.Name} hit an internal error ({ex.GetType().Name}{where}: {ex.Message}). This is a Sketch ProMax bug; " +
               "tell the user, and try another way for now (for example run_revit_code).";
    }

    private const int MaxResultChars = 24000;

    /// <summary>A safety net for any tool: a huge result floods the chat, so it is cut with a note on how to ask for less.</summary>
    private static ToolResult Capped(ToolResult result)
    {
        if (result.Text.Length <= MaxResultChars) return result;
        return result with
        {
            Text = result.Text.Substring(0, MaxResultChars) +
                   $"\n…[cut at {MaxResultChars:N0} of {result.Text.Length:N0} characters. Ask for less: use a filter such as " +
                   "name_contains, category or level, or limit and offset to page through.]",
        };
    }

    private static string Error(string message) => JsonSerializer.Serialize(new { text = message, isError = true });
}
