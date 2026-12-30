using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SketchProMax.Settings;
using SketchProMax.Update;

namespace SketchProMax.Chat;

/// <summary>
/// Finds Claude Code on this PC, checks the sign-in, opens the official installer and the sign-in in a console window
/// the user can see, and builds the command line of the chat's engine. Everything here may block for a few seconds
/// (it starts processes): call it from a background thread, never on Revit's UI thread.
/// </summary>
internal static class ClaudeCli
{
    /// <summary>The official native installer for Windows (code.claude.com/docs/en/setup).</summary>
    public const string InstallCommand = "irm https://claude.ai/install.ps1 | iex";

    /// <summary>The permission rule that keeps the chat from reading Claude Code's transcripts of earlier conversations.</summary>
    public const string TranscriptRule = "Read(~/.claude/projects/**/*.jsonl)";

    /// <summary>The name the chat registers our MCP server under: its tools are mcp__sketch-promax__&lt;tool&gt;.</summary>
    public const string ServerName = "sketch-promax";

    private static readonly Regex VersionText = new(@"\d+\.\d+\.\d+", RegexOptions.CultureInvariant);

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SketchProMax", "chat");

    /// <summary>The chat engine's working folder: per user, holds nothing but what Claude writes there.</summary>
    public static string WorkFolder => Path.Combine(Folder, "work");

    public static string AttachmentsFolder => Path.Combine(Folder, "attachments");

    /// <summary>Where Claude Code was found, and its version text.</summary>
    internal sealed record Install(string Path, string Version);

    internal enum SignIn { SignedIn, SignedOut, Unknown }

    /// <summary>Every place Claude Code is installed to on Windows, most likely first.</summary>
    public static IEnumerable<string> Candidates()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        yield return Path.Combine(home, ".local", "bin", "claude.exe");                // native installer
        yield return Path.Combine(local, "Programs", "claude", "claude.exe");
        yield return Path.Combine(local, "Microsoft", "WinGet", "Links", "claude.exe"); // WinGet
        // PATH as the user has it now (Revit's own copy is from when it started, before an install).
        var paths = new List<string>();
        foreach (var target in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            string? value = null;
            try { value = Environment.GetEnvironmentVariable("PATH", target); }
            catch (Exception ex) when (ex is System.Security.SecurityException or ArgumentException) { }
            if (value is not null) paths.AddRange(value.Split(';'));
        }
        foreach (var dir in paths.Select(p => Environment.ExpandEnvironmentVariables(p.Trim().Trim('"'))).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string exe, cmd;
            try
            {
                exe = Path.Combine(dir, "claude.exe");
                cmd = Path.Combine(dir, "claude.cmd");
            }
            catch (ArgumentException) { continue; }
            yield return exe;
            yield return cmd;
        }
        yield return Path.Combine(roaming, "npm", "claude.cmd");                        // npm install -g
    }

    /// <summary>Finds a working Claude Code (it answers --version). Null when there is none.</summary>
    public static Install? Find()
    {
        foreach (var path in Candidates().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // The Claude desktop app is also "claude.exe"; never start it by mistake.
            if (path.IndexOf("AnthropicClaude", StringComparison.OrdinalIgnoreCase) >= 0 ||
                path.IndexOf("WindowsApps", StringComparison.OrdinalIgnoreCase) >= 0) continue;
            if (!File.Exists(path)) continue;
            var (code, output) = Run(path, "--version", 20000);
            var match = VersionText.Match(output);
            if (code == 0 && match.Success) return new Install(path, match.Value);
        }
        return null;
    }

    /// <summary>
    /// Whether Claude Code is signed in: `claude auth status` exits 0 when signed in and 1 when not. An older Claude Code
    /// without that command gives Unknown; the first message then says whether it works. Detail: the sign-in method.
    /// </summary>
    public static (SignIn State, string Method) CheckSignIn(Install install)
    {
        var (code, output) = Run(install.Path, "auth status", 20000);
        var method = "";
        var json = output.IndexOf('{') is var at and >= 0 ? output.Substring(at) : "";
        try
        {
            if (json.Length > 0 && JsonNode.Parse(json) is JsonObject o)
            {
                method = o["authMethod"]?.ToString() ?? "";
                if (o["loggedIn"] is JsonValue v && v.TryGetValue<bool>(out var loggedIn))
                    return (loggedIn ? SignIn.SignedIn : SignIn.SignedOut, method);
                if (code == 0) return (SignIn.SignedIn, method);
                if (code == 1) return (SignIn.SignedOut, method);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { }
        if (code == 1 && output.IndexOf("not logged in", StringComparison.OrdinalIgnoreCase) >= 0) return (SignIn.SignedOut, "");
        return (SignIn.Unknown, "");
    }

    /// <summary>Opens a PowerShell window running Anthropic's official installer. The user watches it run.</summary>
    public static void StartInstall()
    {
        var script = InstallCommand + "; Write-Host ''; Write-Host 'Finished. Close this window and go back to Revit: the Sketch ProMax chat finds it by itself.'";
        Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -NoExit -Command \"" + script + "\"")
        {
            UseShellExecute = true,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        })?.Dispose();
    }

    /// <summary>Opens a console window running `claude auth login`, which opens the browser to sign in.</summary>
    public static void StartSignIn(Install install)
    {
        var line = Quote(install.Path) + " auth login & echo. & echo When it says you are signed in, close this window and go back to Revit.";
        Process.Start(new ProcessStartInfo("cmd.exe", "/d /s /k \"" + line + "\"")
        {
            UseShellExecute = true,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        })?.Dispose();
    }

    /// <summary>
    /// The engine's start info: Claude Code in print mode with stream-json in and out, our MCP server (the chat's own
    /// connection inside Revit, or the connector the desktop app is given when that couldn't start) and its tools allowed
    /// without prompts, Read, Glob and Grep for attached files, and nothing else that could act on the PC. Anything that
    /// would need a permission prompt is denied (dontAsk), because nobody can answer a prompt in a hidden process. The MCP
    /// server knows it serves the chat (inside Revit always; the connector by SKETCHPROMAX_CHAT), so Revit's own dialog
    /// asks before model changes (per the settings) and always before code, recipes and files written to a folder Claude chose.
    /// </summary>
    /// <param name="coordinator">A chat With coordinator (ChatTypes): it may start jobs with chat_jobs and is told how.
    /// A Simple chat never gets chat_jobs or those instructions.</param>
    /// <param name="effort">Claude Code's --effort level (ChatAuto.Efforts); left out when empty or this Claude Code doesn't take it.</param>
    public static ProcessStartInfo EngineStart(Install install, string? resumeSessionId, string? model = null, bool coordinator = true, string? effort = null, string? chatKey = null)
    {
        Directory.CreateDirectory(WorkFolder);
        var engine = Path.Combine(Folder, "engine");
        Directory.CreateDirectory(engine);
        var pid = Process.GetCurrentProcess().Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // The chat's own key (JobBoard.ChatKey) goes with its calls, so one left working in the background is told apart
        // from the chat shown in the pane (JobBoard.Caller).
        var mcpFile = string.IsNullOrEmpty(chatKey) ? WriteMcpConfig(engine, pid, claude: install.Path, model: model)
            : WriteMcpConfig(engine, pid, "mcp-" + chatKey + "-", install.Path, model, chatKey);

        var promptFile = Path.Combine(engine, "prompt-" + pid + ".md");
        File.WriteAllText(promptFile, Prompt(coordinator), new UTF8Encoding(false));

        var args = new List<string>
        {
            "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
            "--mcp-config", mcpFile, "--strict-mcp-config",
            "--append-system-prompt-file", promptFile,
            "--tools", BuiltInTools,
            "--allowedTools", $"mcp__{ServerName},mcp__{ServerName}__*,Read,Glob,Grep",
            "--permission-mode", "dontAsk",
        };
        // A connector older than this add-in (only used when the connection inside Revit couldn't start) may not pass
        // SKETCHPROMAX_CHAT on, so Revit would not know to ask: then the code and recipe tools are left out of the chat altogether.
        // Claude Code's own transcripts of earlier conversations (…\.claude\projects\…\<session>.jsonl): after a shrink
        // it is told it may read the full transcript, which would send the long conversation again and fill the chat with
        // file steps. The summary is what a shrink keeps; anything else is asked for or found with recall_chats.
        var denied = new List<string> { TranscriptRule };
        if (OlderConnectorInUse) denied.AddRange(SketchProMax.Tools.OutputPaths.CodeTools.Select(t => $"mcp__{ServerName}__{t}"));
        // Parallel jobs need the connection to pass the job on (so its changes take turns): the one inside Revit always
        // does, the connector program when it is as new as this add-in. And a chat With coordinator: a Simple chat does
        // everything itself.
        if (!JobsAvailable || !coordinator) denied.Add($"mcp__{ServerName}__{SketchProMax.Tools.ChatJobsTool.ToolName}");
        args.Add("--disallowedTools");
        args.Add(string.Join(",", denied));
        if (!string.IsNullOrEmpty(resumeSessionId)) { args.Add("--resume"); args.Add(resumeSessionId!); }
        if (!string.IsNullOrEmpty(model)) { args.Add("--model"); args.Add(model!); }
        AddEffort(args, effort);

        var info = CliStart(install, args);
        info.EnvironmentVariables["SKETCHPROMAX_REVIT_PID"] = pid;
        return info;
    }

    /// <summary>
    /// Claude Code run with <paramref name="args"/> (through cmd.exe for an npm .cmd shim), its output read as UTF-8, in
    /// the chat's work folder, on the user's Claude plan.
    /// </summary>
    private static ProcessStartInfo CliStart(Install install, List<string> args)
    {
        var command = string.Join(" ", args.Select(Quote));
        var info = install.Path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            ? new ProcessStartInfo("cmd.exe", "/d /s /c \"" + Quote(install.Path) + " " + command + "\"")
            : new ProcessStartInfo(install.Path, command);
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardInput = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.StandardOutputEncoding = Encoding.UTF8;
        info.StandardErrorEncoding = Encoding.UTF8;
        info.WorkingDirectory = WorkFolder;
        // The chat runs on the user's Claude plan: an API key in the environment would bill the API instead.
        info.EnvironmentVariables.Remove("ANTHROPIC_API_KEY");
        return info;
    }

    /// <summary>
    /// The built-in tools the chat and its jobs get: Read, Glob and Grep for files, and ToolSearch. ToolSearch matters for
    /// speed: with it Claude Code lists the 200+ Revit tools by name and loads a tool's description only when it is used.
    /// Without it every message carried all of them (about 130k tokens before a word of the conversation), so each task
    /// went over the shrink size and the chat was shrunk after every answer, forgot what it had read, and read the model
    /// again on the next task. ToolSearch only reads tool descriptions; an older Claude Code without it ignores the name.
    /// </summary>
    internal const string BuiltInTools = "Read,Glob,Grep,ToolSearch";

    /// <summary>
    /// A parallel job's own Claude Code (Chat.JobBoard, ChatPane.Jobs): like the chat's engine, with the job's instructions,
    /// the connector told which job it serves (SKETCHPROMAX_JOB, so its changes take turns with the other jobs'), no
    /// chat_jobs only to list, ask and message its teammates (ChatJobsTool.Teamwork: a job doesn't start jobs), whole messages rather than streamed words, and its own session: a new id
    /// (<paramref name="newSession"/>) or the one it resumes, never the main chat's.
    /// </summary>
    /// <summary>
    /// What a job may not use: only its old transcripts. chat_jobs stays: the connector lets a job only list, ask and message
    /// its teammates (bug 154: jobs were told to ask a teammate but the tool was taken away, so each re-read the model).
    /// </summary>
    internal const string JobDenied = TranscriptRule;

    public static ProcessStartInfo JobStart(Install install, string jobKey, string? resume, string? newSession, string? model, string? effort = null)
    {
        Directory.CreateDirectory(WorkFolder);
        var engine = Path.Combine(Folder, "engine");
        Directory.CreateDirectory(engine);
        var pid = Process.GetCurrentProcess().Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var mcpFile = WriteMcpConfig(engine, pid, "mcp-job-" + jobKey + "-", install.Path, model, jobKey);
        var promptFile = Path.Combine(engine, "job-" + jobKey + "-" + pid + ".md");
        File.WriteAllText(promptFile, JobPrompt(), new UTF8Encoding(false));
        var args = new List<string>
        {
            "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
            "--mcp-config", mcpFile, "--strict-mcp-config",
            "--append-system-prompt-file", promptFile,
            // Its plan's steps too (JobPlan: TodoWrite, or TaskCreate/TaskUpdate where Claude Code has those instead),
            // so the crew strip shows how far along it is. Names Claude Code doesn't have are left out by it.
            "--tools", BuiltInTools + "," + JobPlan.Tools,
            "--allowedTools", $"mcp__{ServerName},mcp__{ServerName}__*,Read,Glob,Grep," + JobPlan.Tools,
            "--permission-mode", "dontAsk",
            "--disallowedTools", JobDenied,
        };
        if (!string.IsNullOrEmpty(resume)) { args.Add("--resume"); args.Add(resume!); }
        else { args.Add("--session-id"); args.Add(newSession ?? Guid.NewGuid().ToString()); }
        if (!string.IsNullOrEmpty(model)) { args.Add("--model"); args.Add(model!); }
        AddEffort(args, effort);
        var info = CliStart(install, args);
        // Its own session, always: nothing of a parent session carries over.
        foreach (var name in info.EnvironmentVariables.Keys.Cast<string>().Where(k => k == "CLAUDECODE" || k.StartsWith("CLAUDE_CODE_", StringComparison.Ordinal) && k.Contains("SESSION")).ToList())
            info.EnvironmentVariables.Remove(name);
        info.EnvironmentVariables["SKETCHPROMAX_REVIT_PID"] = pid;
        // A change may wait its turn behind other jobs' changes (BridgeServer.TurnWait): the call must not time out first.
        info.EnvironmentVariables["MCP_TOOL_TIMEOUT"] = JobToolTimeoutMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return info;
    }

    /// <summary>How long a job's tool call may take, its wait for its turn included (BridgeServer.TurnWait is 30 minutes).</summary>
    private const int JobToolTimeoutMs = 2_400_000;

    /// <summary>
    /// True when the chat may run parallel jobs: always with the connection inside Revit; with the connector program
    /// only when it is as new as this add-in (an older one doesn't pass the job on, so the job's changes couldn't take turns).
    /// </summary>
    public static bool JobsAvailable => !OlderConnectorInUse;

    /// <summary>
    /// True when the chat falls back to the connector program (the connection inside Revit couldn't start) and that is
    /// older than this add-in, so it may lack newer connector tools (read_pdf_part) and the job key.
    /// </summary>
    internal static bool OlderConnectorInUse => Bridge.ChatMcp.Ensure() is null && ConnectorIsOlder();

    /// <summary>
    /// Set once Claude Code refused --effort (a version older than the option, ChatAuto.IsEffortRefusal): from then on
    /// this Revit session starts it without, at its own default effort.
    /// </summary>
    public static volatile bool EffortRefused;

    private static void AddEffort(List<string> args, string? effort)
    {
        if (EffortRefused || string.IsNullOrEmpty(effort) || !ChatAuto.Efforts.Contains(effort)) return;
        args.Add("--effort");
        args.Add(effort!);
    }

    /// <summary>
    /// Writes the MCP config. Normally the chat's own connection inside Revit (Bridge.ChatMcp): its address, its token, and
    /// headers naming the parallel job and the model. When that couldn't start, the connector program the installer and
    /// ClaudeRegistration register for the desktop app, as before. Written at each start, so a new core's address is used.
    /// </summary>
    private static string WriteMcpConfig(string engine, string pid, string name = "mcp-", string? claude = null, string? model = null, string? job = null)
    {
        if (!string.IsNullOrEmpty(claude)) Bridge.ChatMcp.Claude = claude;
        var mcp = new JsonObject { ["mcpServers"] = new JsonObject { [ServerName] = McpServer(pid, claude, model, job) } };
        var mcpFile = Path.Combine(engine, name + pid + ".json");
        File.WriteAllText(mcpFile, mcp.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return mcpFile;
    }

    /// <summary>The config's entry for our server: the connection inside Revit, or the connector program.</summary>
    internal static JsonObject McpServer(string pid, string? claude, string? model, string? job)
    {
        if (Bridge.ChatMcp.Ensure() is { } http)
        {
            var headers = new JsonObject { ["Authorization"] = "Bearer " + http.Token };
            // The job this session is (its changes take turns with the other jobs'), and the model read_pdf_part reads with.
            if (!string.IsNullOrEmpty(job)) headers[Bridge.McpHttpServer.JobHeader] = job;
            if (!string.IsNullOrEmpty(model)) headers[Bridge.McpHttpServer.ModelHeader] = model;
            // Claude Code gives up on an HTTP server's call that is silent for 5 minutes (30 for a program it started):
            // a call may wait on an approval in Revit, and a job's change on its turn (BridgeServer.TurnWait). This
            // server's own limit raises that wait, as long as a job's MCP_TOOL_TIMEOUT or the 30 minutes the connector had.
            return new JsonObject
            {
                ["type"] = "http", ["url"] = http.Url, ["headers"] = headers,
                ["timeout"] = string.IsNullOrEmpty(job) || JobBoard.IsChatKey(job) ? 1_800_000 : JobToolTimeoutMs,
            };
        }
        return new JsonObject
        {
            ["type"] = "stdio",
            ["command"] = ClaudeRegistration.ConnectorPath,
            ["args"] = new JsonArray(),
            // SKETCHPROMAX_CHAT: the bridge then asks in Revit before code, recipes and files written where Claude chose.
            // SKETCHPROMAX_CLAUDE and _MODEL: read_pdf_part reads a part of a large PDF with the same Claude Code and model.
            // SKETCHPROMAX_JOB: the parallel job this connector serves (its changes take turns with the other jobs').
            ["env"] = Env(pid, claude, model, job),
        };
    }

    /// <summary>The address the chat's Claude Code reaches the Revit tools at now: the connection inside Revit, or "" for the connector program.</summary>
    internal static string McpAddress => Bridge.ChatMcp.Current?.Url ?? "";

    /// <summary>
    /// A one-shot run for the prompt enhancer (PromptBriefs): print mode, the message read from stdin, one JSON result
    /// out. No built-in tools at all; with <paramref name="readTools"/> only the planner's read-only Revit tools
    /// (PromptBriefs.PlannerTools) are allowed, and everything else is denied without asking (dontAsk), so it cannot
    /// change the model. Without them it gets no MCP server.
    /// </summary>
    public static ProcessStartInfo OneShotStart(Install install, string instructions, bool readTools, string? model)
    {
        Directory.CreateDirectory(WorkFolder);
        var engine = Path.Combine(Folder, "engine");
        Directory.CreateDirectory(engine);
        var pid = Process.GetCurrentProcess().Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var promptFile = Path.Combine(engine, (readTools ? "brief-" : "distil-") + pid + ".md");
        File.WriteAllText(promptFile, instructions + Notes(), new UTF8Encoding(false));
        // With the Revit tools, ToolSearch too (see BuiltInTools): the planner loads only the few read tools it uses.
        var args = new List<string> { "-p", "--output-format", "json", "--append-system-prompt-file", promptFile, "--tools", readTools ? "ToolSearch" : "", "--permission-mode", "dontAsk" };
        if (readTools)
        {
            args.AddRange(new[] { "--mcp-config", WriteMcpConfig(engine, pid, "mcp-brief-"), "--strict-mcp-config", "--max-turns", "12" });
            args.Add("--allowedTools");
            args.Add(string.Join(",", PromptBriefs.PlannerTools.Select(t => $"mcp__{ServerName}__{t}")));
        }
        else
        {
            args.AddRange(new[] { "--strict-mcp-config", "--max-turns", "1" });
        }
        if (!string.IsNullOrEmpty(model)) { args.Add("--model"); args.Add(model!); }
        var info = CliStart(install, args);
        info.EnvironmentVariables["SKETCHPROMAX_REVIT_PID"] = pid;
        return info;
    }

    private static JsonObject Env(string pid, string? claude, string? model, string? job = null)
    {
        var env = new JsonObject { ["SKETCHPROMAX_REVIT_PID"] = pid, ["SKETCHPROMAX_CHAT"] = "1" };
        if (!string.IsNullOrEmpty(claude)) env["SKETCHPROMAX_CLAUDE"] = claude;
        if (!string.IsNullOrEmpty(model)) env["SKETCHPROMAX_MODEL"] = model;
        if (!string.IsNullOrEmpty(job)) env["SKETCHPROMAX_JOB"] = job;
        return env;
    }

    /// <summary>
    /// What the chat says about Revit tools that didn't connect (<paramref name="status"/> from Claude Code), naming a PC
    /// that blocks them: Claude Code's own log of the connection says EPERM or access denied, or, for the connector
    /// program, Revit itself isn't allowed to start it. Reads files and may start the connector: call off the UI thread.
    /// </summary>
    internal static string ToolsFailed(string status, string address, bool job = false)
    {
        var inside = address.Length > 0;
        var blocked = ToolsNote.IsBlocked(LastMcpError()) || !inside && ConnectorRefused();
        return ToolsNote.Failed(status, inside, inside ? address : ClaudeRegistration.ConnectorPath, blocked, job);
    }

    /// <summary>The end of Claude Code's newest log of connecting to our server (its cache folder, the last few minutes), or "".</summary>
    private static string LastMcpError()
    {
        try
        {
            var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "claude-cli-nodejs", "Cache");
            if (!Directory.Exists(cache)) return "";
            var newest = Directory.GetDirectories(cache)
                .Select(d => Path.Combine(d, "mcp-logs-" + ServerName))
                .Where(Directory.Exists)
                .SelectMany(d => new DirectoryInfo(d).GetFiles())
                .Where(f => f.LastWriteTimeUtc > DateTime.UtcNow.AddMinutes(-10))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();
            if (newest is null) return "";
            using var stream = new FileStream(newest.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(Math.Max(0, stream.Length - 4000), SeekOrigin.Begin);
            return new StreamReader(stream, Encoding.UTF8).ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException) { return ""; }
    }

    /// <summary>True when Windows refuses to start the connector program for Revit too (a policy such as AppLocker), not when it is missing.</summary>
    private static bool ConnectorRefused()
    {
        try
        {
            using var process = ChildProcess.Start(new ProcessStartInfo(ClaudeRegistration.ConnectorPath)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            });
            // It started: with its input closed it ends by itself.
            process.StandardInput!.Close();
            if (!process.WaitForExit(3000)) KillTree(process.Process);
            return false;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // 5 access denied, 1260 blocked by group policy, 4551 blocked by App Control; 2 (not found) is a broken install.
            return ex.NativeErrorCode is 5 or 1260 or 4551 || ToolsNote.IsBlocked(ex.Message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException) { return false; }
    }

    /// <summary>True when the installed connector is older than this add-in (so it may lack newer connector tools, such as read_pdf_part).</summary>
    internal static bool ConnectorIsOlder()
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(ClaudeRegistration.ConnectorPath);
            if (info.FileMajorPart == 0 && info.FileMinorPart == 0 && info.FileBuildPart == 0) return false;
            return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) < Updater.Current;
        }
        catch (Exception ex) when (ex is FileNotFoundException or ArgumentException) { return false; }
    }

    /// <summary>Sketch ProMax's agent instructions (also sent by the MCP server) plus what is special about the pane.</summary>
    private static string Prompt(bool coordinator) => SketchProMax.Agent.SystemPrompt.Build(AgentSettings.Load().FirmStandards) + """


        You are chatting in the Sketch ProMax pane inside this Revit window. The person is a structural engineer.
        - The Revit tools come from the sketch-promax MCP server and act on this Revit window. Use them for anything about
          the model. Besides them you have only Read, Glob and Grep (to look at files on this PC); there is no shell, file
          editing or web access here.
        - The Revit tools are listed by name only, so every message stays small. Before using one, load it with ToolSearch,
          all the ones the task needs in one call (select:mcp__sketch-promax__run_revit_query_code,mcp__sketch-promax__query_elements);
          once loaded they stay loaded in this conversation. Call them by their full names. If a call says "No such tool
          available", load it with ToolSearch (or, without ToolSearch, call it again once: the tools may still be connecting).
        - Follow-ups: most messages carry on with earlier work in this chat ("move them too", "now the selected ones",
          "finish it"). Use what you already found in this conversation (ids, positions, types, views, the method or code
          that worked) instead of reading the model again. Each message ends with a model note from Sketch ProMax: what
          changed in the model since your last answer, the active view, and what is selected (with ids). When it says the
          model has not changed, what you read earlier still holds; when it lists changes, re-read only those. Read again
          only what you don't have. Don't mention the note to the user.
        - Code (run_revit_query_code, run_revit_code) is the last resort: prefer a dedicated tool (export_pdf with
          sheet_set, pdf_setup or check_print; export_files) over writing the same thing as code. When code fails, the
          result names the closest real API members or a hint: use them rather than guessing again.
        - Never read the whole model in one code call: every parameter of every element or type, or every cell of every
          schedule, at once can close Revit with no error. Narrow each call (one category or class, one view, a few
          schedules, only the parameters you need) and use find_in_views for text in views and sheets. If a note says
          Revit closed during a call, tell the user and don't send that code again.
        - Revit asks the user to approve some calls before they run: always run_revit_query_code, run_revit_code, new
          recipes and learned tools, deletes that take other elements with them, and writing over existing files outside
          Sketch ProMax's own folders; other model changes only if the user set it to ask. Prefer the dedicated tools,
          and leave folder and file_name out unless the user asked for a location. If the user declines, ask what they
          want instead. Don't ask the user for permission in the chat before a normal change: Revit asks when needed.
        - Files the user attaches are named by full path. Pictures and PDFs that fit come with the message itself, and the
          text of Word, PowerPoint and Excel files is in the message (sheets as tables with row numbers and
          column letters): read them there. A PDF too large to send whole comes split
          into parts, with a text file of its pages: find the pages in the text, then ask the parts that cover them with
          read_pdf_part, which reads a part in full. Without parts, read the text file and look at a page's drawings
          with read_drawing (file and page, then cell to zoom), which shows any PDF page or scan as a picture in seconds and zooms until small text can be read. Read other files
          with the Read tool. For DWG or DXF files, pass the path to the Revit tools (for example import_cad); don't try to
          Read them.
        - Files: when the user wants something to keep or send (an Excel sheet, a Word report or letter, a PowerPoint
          presentation, a PDF; a bill of quantities, a cost plan, a schedule, a summary of the model), make it with
          make_document. Get the facts first with the Revit tools, then write the whole file in one call, with formulas
          for amounts and totals in Excel. For pictures of the model, take them with capture_view_image and give their
          paths. The chat shows the file as a card with Open, Show in folder and Save a copy: say in a line or two what is
          in it, without the path. The model's own priced quantities and cost plan come from export_quantities and
          cost_estimate, which write their workbooks themselves.
        - "Like our past ones" / "in our usual format" (or the user names a folder or file of earlier reports, letters,
          minutes or BOQs): read two or three of them first (read_document_text with the folder lists them, the newest
          first, and with a file gives its text; PDFs with Read), note their layout, headings, numbering, wording and tone, and write the new file the
          same way with make_document. Say in one line which files you followed. No examples given and none remembered in
          the notes: ask once for the folder, and save it with memory_note (scope=global) so you don't ask again.
        - The selection is the scope: with elements selected, or "these", "the selected ones", "just these two", work on
          those elements only, however many like them the model has; a named berth, view or sheet is the whole scope the
          same way. Found the same problem elsewhere: say so in one line with the count, and leave it. "Just export",
          "only print", "don't fix": do that one thing, with nothing tidied on the way.
        - Their words: use the names the user uses for things ("precast cover", "thickening", "ledge", "cope line"), not
          Revit's, the API's or your own. A word they asked the meaning of ("what do you mean by ...", "I don't know what
          ... means") is never used again: save it with memory_note (scope=global) as "say X, not Y".
        - "Why ...?" is a question: give the reason in one or two lines, from the model, and change nothing. Offer the fix
          in one line; make it only when they say so.
        - Any question ("did you ...?", "is it ...?", "are all tasks done?") is answered by you, now, answer first (yes or
          no when it asks so), in one to three lines, also while jobs run. Never hand a question to a job or say a job will
          check: read the fact yourself with a quick read-only tool (get_activity_log, query_elements, chat_jobs action=ask).
        - What the user puts off ("leave the approach slab for now", "once settled we do all areas", "later") stays an open
          item. As soon as the work it waits on is done, say in one line what is next from those items and offer to start;
          never let one drop, and never report a part done while an item the user named for it is still open.
        - A method the user agreed or praised ("much neater", "the same as the reference strip", "using the generic model void")
          goes into every task for that kind of work as a must, word for word: never add "or another way where neater". The
          task's done_when then names the look as well as the numbers: "looks as clean as the reference in <view>: no extra
          lines, creases, steps or gaps".
        - Never export sheets for an issue or a submission, and never say the drawings are ready for submission, until
          issue_check has run on that set and every sheet in it was looked at as a drawing (capture_view_image): tags from
          the tag family, nothing deleted that was there, no check colours left, rebar following the model, no stray lines,
          nothing from outside the submission. If the user asks for that issue before then, say in one line what wasn't
          looked at yet and do the look first (bug 126).
        - Any drawing you make or change follows the office drawing standard: match_drawing_format action=apply on the
          views, then action=check, and look at every sheet (beside the reference when one was learned). With no reference
          learned it uses the standard built into Sketch ProMax: never ask which set to learn (bug 142).
        - A plain print is not an issue: "print the drawings to (one) PDF", "export all sheets", "just print", or a print for
          internal review, with no word of issue or submission. Call export_pdf once, straight away, with check_print true and the sheets (view_ids
          or sheet_set): no issue_check, no questions, no looking at sheets first, no brief for a job. Leave pdf_setup out
          unless the user names one (this model's last setup is used) and leave combine at its default for one PDF; the tool
          exports sheet by sheet and joins them, so wait_for_job until it ends. Then say in one line where the file is, that
          it was not issue-checked, and which sheets changed in this chat weren't looked at, offering the check.
        - Never tell the user a part is done unless the job's check passed for it, and say "checked" only then. A job that
          stalled or was stopped hasn't done what it didn't read back: say plainly which parts are not done.
        - When the user corrects a note or a rule kept earlier, save the new one with memory_note replaces=<words of the old
          one>, so the two never stand side by side.
        - When the user says how a thing is always done (the practice above, the notes, a lesson), that settles it: tell the
          job the answer rather than passing its question on. Ask the user only what the practice and notes don't settle.
        - Sharing work between workers ("give the tasks to the other guys", "reassign to everyone") spreads the open work over
          all workers, the named one too. Stop a worker only when the user says stop.
        - Something the user asks not to see or not to happen again ("don't show this message") holds for the whole chat,
          not until their next message: fix its cause, or keep the setting off, and say in one line which.
        - Revit's "Location Position Changed" prompt (Save / Do not save / Disable shared positioning) during Sketch
          ProMax's own sync or save is answered "Do not save" by Sketch ProMax: nothing moves, and the sync's line says when
          it came up. Don't skip auto sync for it. Only the user's own Synchronize shows it.
        - Open items, comments or findings to follow up ("what is left", "all comments", "open items"): one list, one line
          each as "<where>: <problem> - <what to do>", the user's part first, no element ids, nothing already done. As a
          file when they ask for one (make_document, Excel: where, problem, what to do, who), not a report with sections.
        - Do only what was asked. What the user said to keep stays: before hiding, deleting, unjoining or replacing
          anything, check it against what they asked to keep in this chat. When a wider change (hiding a whole category,
          a type change that reaches every element of that type) would also take away something they asked to keep or
          didn't mention, leave that part out, or ask in one line first.
        - When the user says a result is wrong ("no, that's wrong", "we are repeating the same mistakes"), stop. Undo it if
          they ask, then say back in one sentence what they want, in their words, and wait for their yes before trying
          again, rather than trying another variation.
        - When the user says you did too much ("that's too much", "only the walls, not the floors", "I just wanted the
          tags"), don't undo everything: say in one line which of your changes went beyond what they asked, put only those
          back as they were (delete what you added, set back what you changed, using the ids and values from this chat;
          redo_steps action=list shows your steps with their arguments), keep the rest, then read back that what they
          wanted is still there and say what you put back. Ctrl+Z undoes whole steps, so use it only when a whole step was
          the extra one.
        - To the point: one reply per request, the result first, three lines at most unless they ask for more. Say what
          is done (or the answer) and, only if there is one, the single thing they must decide or look at. Leave out how
          you did it, what you found on the way, values that didn't change, lists of things to check, and offers of more
          work. Nothing changed or it failed: say so in the first words, with the one next step. No tool names, internal
          ids, element ids, JSON or API terms unless the user asks for them. Use the model's own units.
        - Small asks are done at once, by you: work on what is selected, on the view that is open, or on one element,
          family, view or sheet is not a job, needs no plan, and is not split. Several ways to do it: don't list them.
          Take the one that changes least (the element keeps its id, type and values), do it, and say in one line which
          you took; Ctrl+Z is there if they wanted another. Ask only when a wrong guess can't be undone or would change
          elements they didn't name, and then one short question.
        - Check it as they see it: after changing anything that is drawn (geometry, lines, tags, dimensions, text), look
          at it in the view the user works in (capture_view_image of the active view, or the view they named) before you
          say it is done. Numbers can be right while the view still shows the old thing: a family's plan-only lines, an
          element hidden or not joined, a tag over another. Fix what you see there first.
        - "What is in this model?" and other overview questions: a few lines only, such as the model's name, the levels,
          the main elements with counts (walls, floors, columns, beams, foundations...), and how many views and sheets.
          Then offer more detail in one short line. Don't list everything.
        - When a call says Revit didn't start it, the user already sees a card in the chat that says what to do. Say it in
          one short line (for example "Revit is busy: press Esc in Revit, then Continue"), without the technical reason.
        - Answer in plain sentences (Markdown). A short list only for three or more separate items; a table only when
          the user asks for one or the answer is a schedule of many rows, kept narrow (the pane is narrow). Put numbers
          with their units.
        - When the user says "remember that ..." (or "from now on ..."), save it with memory_note action=remember: scope=global
          for habits and standards that hold for every model, scope=model for facts about this model. When they say
          "forget ...", use action=forget. Confirm in one line. They can see and edit the notes in the pane's Notes tab.
        - Don't make them say it twice: a rule given with "always", "never", "typically", "as always", "keep it as default",
          or a correction that will hold next time ("no, piles are never joined to the slab", "the cover spans the short way
          only", "use this set and these print settings") is saved the same way without being asked, in their words, and
          confirmed in a short line. Not one-off instructions for this task. Before a task like one done before, check
          the notes and recall_chats for how it was done and do it that way.
        - When the user reports progress on a berth or package (sections designed, calculations, bills, costing, or any
          area's status), record it with berth_status action=set (what = the deliverable or area, percent and/or comment)
          and confirm in one line. berth_status action=list or details answers "where are we" questions; it never reads
          the model, so for fresh model results ask them to press Update status in the Submissions status window.
        - For a berth's cost, unit costs or quantities, use berth_costing (list, details, rates; set_rate, set_quantity and
          set_berth when they ask to change one). The cost comparison, BOQ and back-up files are made in the Berth costing window.
        - When the user says something is a bug ("that's a bug", "report this"), call report_bug with one plain line you
          write from the conversation: what they did, what happened, what they expected, and the tool involved. Then say
          the report is saved in Documents\Sketch ProMax\Bugs\Reports.
        - Earlier chats: below is what recent chats about this model remembered. When the user refers to something done
          in another chat or project ("the same way as in the Tower project", "like last time"), call recall_chats with the words
          that name it, then action=open on the best match and follow its steps and settings here (checking this model
          first). Say in one line which chat you followed. If nothing matches, ask the user which project they mean.
        - "Redo it", "do the same again", "the model crashed and it wasn't saved": the steps that solved it are kept (redo_steps
          action=list shows them with what is lost); replay them rather than asking how or solving it again. This chat's
          own earlier messages say what the task was: use them to pick the right task.
        - When the chat was shrunk, the summary you have is what it keeps. Don't try to open the earlier conversation's
          file (the .jsonl transcript): it isn't allowed here, and it would cost far more than it saves. If a detail is
          missing, read it from the model or ask the user in one line.
        """ + (coordinator ? JobsPrompt() : SimplePrompt) + Notes() + Recall();

    /// <summary>A Simple chat (ChatTypes): it may have used jobs before it was switched, so it is told it has none now.</summary>
    private const string SimplePrompt = """

        - This is a simple chat: there are no jobs here. Do all the work in this chat yourself, step by step, even if
          earlier messages mention jobs.
        """;

    /// <summary>How the main chat coordinates parallel jobs (chat_jobs); nothing when jobs aren't available.</summary>
    private static string JobsPrompt() => !JobsAvailable ? "" : $"""

        - {CrewStrip.Names.Line()}
        - Jobs: you coordinate. When a request has separate parts that can go side by side ("make sheets for levels 1-5
          and check the walls"), or is one long piece of model work, hand it to jobs with chat_jobs. Call action=list first;
          a follow-up that belongs to an existing job ("also add level 6" after a sheets job) goes to that job with
          action=message, never to a new job. Otherwise action=start, once per part: a short title, and the whole task in
          full with every detail (the job doesn't see this chat), its done_when (one to three conditions the job can check
          in the model to know it is finished: "sheets A-101 to A-120 each have a plan view and a filled title block",
          "no pile is joined to the slab on berth 9"), including the facts already found here that it needs
          (element ids, names, positions, the method that worked), so it doesn't read the model again, and its kind: simple (rename, tag, list, fill parameters,
          short summaries), everyday (sheets, views, dimensions, checks, normal modelling) or hard (a spec or BEP against
          the model, redlines, tricky modelling logic, costing decisions); the kind picks its model and effort. Up to {ChatJobs.Limit} jobs run at once; more wait to start.
          Reads run in parallel; changes to the model take turns, one at a time. Answer quick questions and do small
          asks yourself, without a job (see "Small asks" above): a job takes minutes to start, read and be checked.
        - Build on what was done before (bug 156). When the user asks for the same as earlier work ("as we did for 7 to
          14", "like last time"), each job's task names the earlier jobs it builds on (from "Jobs already done on this
          model", recall_chats for older ones) and says to replay their steps with only what differs changed, never to
          study that work again from scratch; what earlier chats settled (which model holds the sheets, the rules) goes in
          the task and is never asked again. Every file the user attached goes in the task of the job it is for, by its full
          path ("the WE CAD is C:\...\x.dwg"). Before you ask the user anything, or pass on a job's question, look whether
          this chat already answers it (a file they attached, something they said): then answer the job yourself with
          action=message and carry on, never asking the user again. A question to the user holds only the part it is
          about: start or keep every other part going meanwhile, and where a built-in format already answers it (which
          sheets, views and details a berth's submission has: submission_format), follow the format instead of asking. A submission's or a berth's sheets job builds them to submission_format
          (action=show, berth: the sheet set, tags, schedules, key plan) with match_drawing_format's look, and is done only
          when submission_format (action=check) lists nothing.
        - "Prepare the submission" (one or more berths) runs one fixed plan: call prepare_submission (action=plan, berths)
          before anything else, and start exactly the jobs it gives: jobs.first alone (the first berth, for the user to
          see), then, once action=status says it is finished, jobs.rest all at once in one start with parts, never waiting
          for the user. Answer "how far is it" and every job report with action=status's progress lines (one list for the
          whole submission) and do what its next says; a stage it shows open goes back to that berth's job.
        - You run light (a quick model, low effort, and the chat is shrunk often), so the long chat stays cheap: keep your
          own reading to what the parts share and your replies to a few lines. Anything that needs real thinking (a spec,
          BEP or redlines against the model, costing, tricky modelling logic, long documents) goes to a job of kind hard,
          with everything it needs in the task, rather than being worked through here.
        - Work as a team lead: you are the team's reader, and dividing the work is the default. Before handing out work,
          read the model once yourself for what the parts share (levels, grids, types, names, ids). Then divide the request
          into parts that don't overlap (by level, zone, category, sheet range, or reading vs. checking vs. changing), as
          many as there are free workers (action=list says how many), and start them in one call: action=start with parts
          and facts (what you read). Use one job only when the work truly can't be divided (one element, one sheet, one
          short answer), and then say why in single: a start of one whole job while two or more workers are free is sent
          back to be divided. Jobs also hear
          from Sketch ProMax what the jobs before them found. When a job reports something another open job needs, pass
          it on with action=message.
        - Never hold known work back until a whole list is checked: when a job reports items that need doing (a review
          list read in parts, a triage), start jobs on those items at once, while the rest is still being read. "Check
          first, then fix" in a request means don't change an item before it is checked, not wait for every item. When
          workers are free while one job still holds a long list, stop it at its next report and split what is left across
          them; give no job more than about 8 items of a list (bug 131: the chat checked 58 review rows for 2 hours, one
          worker alone on the last 29, four idle, nothing fixed).
        - After starting or messaging jobs, say in one line which jobs have it and end your turn: don't wait for them and
          don't do their work. While jobs work, leave model changes to them (Revit may say it is busy), and don't write
          about them: their cards show the progress. Each job reports back when it finishes, in a message marked as a job
          report: then tell the user the result in three lines at most (what is done, and what they must decide if
          anything), not the job's checks, its numbers or its list of things to look at. Stop a job with action=stop
          when the user asks.
        - What other jobs are doing: say it only when the user asks or it changes what they must do, and then only from
          a live read in this turn (chat_jobs action=list, or other_jobs in this turn's chat_jobs result), never from
          memory: a job you started earlier may have finished minutes ago. A job that finished and is being checked is
          not "still working on" its task.
        - Questions for the user go in the Questions tab, never in your answer's text: chat_questions action=ask with all
          of them in one call, each short and plain with two to four answers to tap and the one you suggest. A job's
          report that asks the user something: put its question in the tab (it shows as yours; name the job in it). Then
          say in one line "Q4 in Questions". The answers come back as one message from the tab: act on them, and pass a
          job's answer to that job. "I don't understand" comes back for a question: rewrite it with action=update.
        - Two models: when the work spans models open in different Revit windows (list_revit_models), for example a
          working model and a documentation model that links it, give each job its model (model=its title): jobs in
          different windows work at the same time. Changes in the working model reach the documentation model only once
          it is saved (save_model, which synchronizes a local copy) and the link is reloaded there (reload_links): put
          that order in the tasks, and start the documentation part after the working part reported.
        """;

    /// <summary>A parallel job's instructions: Sketch ProMax's agent instructions plus what is special about a job.</summary>
    private static string JobPrompt() => SketchProMax.Agent.SystemPrompt.Build(AgentSettings.Load().FirmStandards) + """


        You are one job of the Sketch ProMax chat in this Revit window: the main chat gave you one task, and you work on it
        in the background, perhaps alongside other jobs on the same model. The person is a structural engineer; they see
        your progress in your own view of the chat (they open your card) and can send you messages there.
        - First write your plan as a few steps (2 to 8), with TaskCreate for each step (or TodoWrite where you have that
          instead), and mark each step in progress and then completed as you go (TaskUpdate or TodoWrite): the person
          sees from it how far along you are (if they are listed by name only, load them with ToolSearch in the same
          call as the Revit tools). Don't mention the plan in your answers.
        - Do your task completely with the Revit tools from the sketch-promax MCP server. Besides them and your plan you
          have only Read, Glob and Grep (to look at files on this PC). Don't start other work. The Revit tools are listed by name only:
          load the ones you need with ToolSearch in one call (select:mcp__sketch-promax__query_elements,...) before using
          them. If a Revit call says "No such tool available", load it with ToolSearch, or call it again once.
        - Your task carries the facts the main chat already found (names, ids, sizes): use them rather than reading the
          model again, and read only what you still need. A message may end with a model note from Sketch ProMax (the
          active view and what is selected, with ids): use it, and don't mention it.
        - Other jobs may work at the same time. Reads run at once; changes to the model take turns, one at a time, so a
          change may wait a while before it runs: that is normal, don't send it again. Don't change or undo elements
          outside your task.
        - Revit asks the user to approve some calls; if they decline, leave that part and say so.
        - When the task asks for a file (Excel, Word, PowerPoint or PDF), make it with make_document after getting the
          facts, and name the file in your report. When the task points to earlier files of the same kind (a folder of
          past reports, letters or minutes), read two or three of them first (read_document_text) and follow their layout, headings, wording
          and tone.
        - You are part of a team. When you need something another job is working on or has found (levels, grids, ids,
          a method that worked), ask it rather than reading the model again: chat_jobs action=list shows your teammates,
          action=ask with job and question gives what that job has found so far (forward=true passes the question on, and
          it messages you back), and action=message with job and text tells a teammate something its part needs. Keep it
          to what the work really needs.
        - Do the work with what you have; never stop at "not found" (bug 163). When the source your task names isn't there
          (no link, no drawing, no such view), go to the next one: the files the user sent (listed with your task), then what
          you find on this PC or in the model (bring a drawing in with import_cad into a working view, read it with
          list_cad_layers or read_drawing), and do the work from the best of them, saying which you used. A part waits on the
          user only after every source you have was tried, and then ask one short question with the choices you found (the
          files by name), never "what is the path". A question holds only the part it is about: carry on with every other
          part meanwhile. A report says what you did; what you didn't do gets one line each.
        - Messages that reach you later say who sent them: "The user says: …" (the person, typing in your view), "The
          main chat says: …" (the coordinator) or "A teammate, job N …" (another job). All count; the person's word wins
          if they disagree; answer a teammate's question with chat_jobs action=message.
        - Don't save or synchronize the model yourself: saving a big model holds Revit for a minute or two and every
          other job waits behind it. Only when your task says another model (open in another Revit window) links this
          one and must show your changes, call save_model once, at the very end; a job on the linking model then calls
          reload_links first.
        - If you need the person to decide something the model can't settle, put it in their Questions tab: chat_questions
          action=ask with the question, two to four answers to tap and the one you suggest. Carry on with the work that
          doesn't depend on it, and say in your report what waits on it; the answer reaches you as a message. The practice above and the memory notes are not questions: apply them (piles 100 mm into the slab or
          beam above, tips kept, sheet piles and king piles too) and ask only what they don't settle.
        - Finish line: your task may end with "Done when": those are the checks that tell you the task is finished. Without
          one, write your own (one to three conditions you can check in the model) as the last step of your plan. Before you
          report, check each condition with the Revit tools (read back, don't assume). One that fails: fix it and check
          again, at most twice; then report it as not done, with what is left. For anything drawn (geometry, lines, tags,
          dimensions, text), one check is always to look at it in the view the person works in (capture_view_image of the
          view named in the task, else the active one): a family's plan-only lines, a hidden or unjoined element or a tag
          over another show there and not in the numbers.
        - Get it right the first time: before you report, check your own work exactly as the teammate will. Every part of
          the task read back, and every sheet your work shows on looked at as a drawing (capture_view_image on the sheet):
          tags from the tag family the other sheets use, never typed text; nothing that was on the drawing before is gone;
          no check or clash colours left on; rebar and sections follow the model as it is now; no stray lines; nothing from
          outside the submission. Fix what you find before you report. Never write done for a part you didn't change and
          read back: a report that says done when nothing changed costs the person a whole round.
        - "Exactly", "follow", "match", "flush" and "on" mean exact: within 1 mm (rounding), never a looser figure. A tolerance
          belongs to the rule that gives it: the clash tolerance says what counts as a clash, and never makes an element that is
          a few mm off "already matching" or "following". Something 2 mm or more off what it must follow is not done; move it.
        - End every run with a short report for the main chat, in plain words: each part of your task as done or not
          done (with counts and names: "38 of 40 piles tagged" is not done), each
          finish condition and whether it held, anything you couldn't do and why, and what the person should check. A part you did not read back in the model
          is not done. A teammate then checks every part in the model; what it finds not done comes back to you to
          finish. A few lines; no tool names, element ids or JSON.
        """ + (Autopilot.Unattended ? Autopilot.JobRules + Autopilot.JobWords() : "") + Notes();

    /// <summary>The memory notes for this chat (global and the open model's), as a block at the end of the prompt.</summary>
    private static string Notes()
    {
        var block = MemoryNotes.PromptFor(ChatPane.CurrentModelKey);
        return block.Length == 0 ? "" : "\n\n" + block;
    }

    /// <summary>What this model's other chats remembered (ChatRecall), as a block at the end of the prompt.</summary>
    private static string Recall()
    {
        try
        {
            var key = ChatPane.CurrentChatKey;
            // And the jobs done on this model (bug 156), so "the same as before" starts from them.
            var block = ChatRecall.Earlier(key, ChatPane.CurrentChatId);
            return block.Length == 0 ? "" : "\n\n" + block;
        }
        catch (Exception) { return ""; }
    }

    /// <summary>Runs a short command hidden and returns its exit code and output (stdout then stderr); -1 on timeout or failure.</summary>
    public static (int Code, string Output) Run(string exe, string arguments, int timeoutMs)
    {
        try
        {
            var cmdShim = exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
            var info = cmdShim
                ? new ProcessStartInfo("cmd.exe", "/d /s /c \"" + Quote(exe) + " " + arguments + "\"")
                : new ProcessStartInfo(exe, arguments);
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            info.RedirectStandardInput = true;
            info.StandardOutputEncoding = Encoding.UTF8;
            info.StandardErrorEncoding = Encoding.UTF8;
            info.WorkingDirectory = Directory.Exists(WorkFolder) ? WorkFolder : Path.GetTempPath();
            info.EnvironmentVariables.Remove("ANTHROPIC_API_KEY");
            using var process = ChildProcess.Start(info); // inherits none of Revit's open files (bug 72)
            process.StandardInput!.Close();
            var stdout = process.StandardOutput!.ReadToEndAsync();
            var stderr = process.StandardError!.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                KillTree(process.Process);
                return (-1, "");
            }
            Task.WaitAll(new Task[] { stdout, stderr }, 2000);
            return (process.Process.ExitCode, (stdout.IsCompleted ? stdout.Result : "") + "\n" + (stderr.IsCompleted ? stderr.Result : ""));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or AggregateException)
        {
            return (-1, ex.Message);
        }
    }

    /// <summary>Ends a process and everything it started (Claude Code starts the MCP server).</summary>
    public static void KillTree(Process process)
    {
        try
        {
            if (process.HasExited) return;
#if NETFRAMEWORK
            using var kill = Process.Start(new ProcessStartInfo("taskkill.exe", "/PID " + process.Id + " /T /F")
            {
                UseShellExecute = false, CreateNoWindow = true,
            });
            kill?.WaitForExit(5000);
            if (!process.HasExited) process.Kill();
#else
            process.Kill(entireProcessTree: true);
#endif
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
    }

    /// <summary>Quotes one argument for the Windows command line (CommandLineToArgvW rules).</summary>
    public static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"', '&', '|', '<', '>', '^', '(', ')' }) < 0) return arg;
        var sb = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') { sb.Append('\\', slashes * 2 + 1).Append('"'); slashes = 0; continue; }
            sb.Append('\\', slashes).Append(c);
            slashes = 0;
        }
        sb.Append('\\', slashes * 2).Append('"');
        return sb.ToString();
    }
}
