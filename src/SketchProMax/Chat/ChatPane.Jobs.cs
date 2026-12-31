using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SketchProMax.Settings;
using SketchProMax.UI;

namespace SketchProMax.Chat;

/// <summary>
/// Where the bridge reaches the chats' parallel jobs (chat_jobs calls and a job's change waiting its turn), from its own
/// threads: the shown chat's (the pane sets it when a chat is shown) and, through <see cref="Boards"/>, those of the chats
/// still working in the background, found by the caller's key.
/// </summary>
internal static class ChatJobs
{
    static ChatJobs()
    {
        // The coordinator knows its crew by the names the user sees (Settings > Chat), in list_jobs and job reports.
        JobBoard.WorkerName = slot => CrewStrip.Names.Worker(slot);
        JobBoard.CrewLine = () => CrewStrip.Names.Line();
    }

    private static volatile JobBoard? _board;
    private static volatile Action? _changed;
    private static volatile bool _coordinator = true;

    /// <summary>The key (JobBoard.ChatKey) the shown chat's Claude Code passes with its calls: those are the main chat's.</summary>
    public static volatile string Shown = "";

    /// <summary>Every working chat's board by its chat key (the shown chat's too): a chat in the background keeps its own.</summary>
    public static readonly ChatBoards Boards = new();

    /// <summary>The board, kind and change call a call reaches: the shown chat's for no key or its jobs, else by <see cref="Boards"/>.</summary>
    private static (JobBoard? Board, bool Coordinator, Action? Changed) Route(string? key)
    {
        if (string.IsNullOrEmpty(key) || key == Shown || (!JobBoard.IsChatKey(key) && _board?.FindKey(key) is not null)) return (_board, _coordinator, _changed);
        return Boards.For(key, "") is { } entry ? (entry.Board, entry.Coordinator, entry.Changed) : (null, false, null);
    }

    /// <summary>The board of the chat that made a call (<paramref name="key"/>: the bridge's caller key, null for the shown chat).</summary>
    public static JobBoard? BoardFor(string? key) => Route(key).Board;

    /// <summary>The calling chat is With coordinator (only then may it start or message jobs).</summary>
    public static bool CoordinatorFor(string? key) => Route(key).Coordinator;

    /// <summary>
    /// The chat working in the background on the shown chat's model (its name, "" when none): an Autopilot run or a
    /// coordinator with jobs. Model changes asked in the shown chat are handed to it (ChatWork, ChatPane.HandOffShown).
    /// </summary>
    public static volatile string WorkingElsewhere = "";

    /// <summary>The pane: hands the shown chat's request to the chat working on its model (on its own thread).</summary>
    public static volatile Action? HandOff;

    /// <summary>
    /// The bridge, before a model change: the refusal when it comes from the shown chat (or one of its jobs) while another
    /// chat works on its model; the request is then handed to that chat. Null to run it.
    /// </summary>
    public static string? ChangeRefusal(string? key)
    {
        var elsewhere = WorkingElsewhere;
        if (!ChatWork.RefusesChange(key, key is not null && _board?.FindKey(key) is not null, elsewhere.Length > 0)) return null;
        HandOff?.Invoke();
        return ChatWork.HandoffRefusal(elsewhere);
    }

    /// <summary>After the bridge changed a job of the calling chat: its pane session starts, stops and redraws.</summary>
    public static void ChangedFor(string? key) => Route(key).Changed?.Invoke();

    /// <summary>The open chat is With coordinator (ChatTypes): only then may its main chat start or message jobs.</summary>
    public static bool Coordinator { get => _coordinator; set => _coordinator = value; }

    /// <summary>The open chat's jobs (null before the pane has a chat).</summary>
    public static JobBoard? Board { get => _board; set => _board = value; }

    /// <summary>Called after the bridge changed a job (any thread): the pane starts, stops and redraws on its own thread.</summary>
    public static Action? Changed { get => _changed; set => _changed = value; }

    /// <summary>True when jobs can run: a chat is open and the connector is as new as this add-in.</summary>
    public static bool Available => _board is not null && ClaudeCli.JobsAvailable;

    /// <summary>How many jobs run at once (Settings, Chat tab).</summary>
    public static int Limit => JobBoard.ClampLimit(AgentSettings.Load().ChatJobLimit);

    /// <summary>The open chat's own model and effort choice (ChatAuto: "auto" or what was picked by hand), for new jobs.</summary>
    public static volatile string ChatModel = ChatAuto.Automatic, ChatEffort = ChatAuto.Automatic;

    /// <summary>Automatic's model and effort for each kind of work, from Settings > Chat.</summary>
    public static (Dictionary<string, string> Models, Dictionary<string, string> Efforts) AutoMaps()
    {
        var s = AgentSettings.Load();
        return (new() { [ChatAuto.Simple] = s.ChatModelSimple, [ChatAuto.Everyday] = s.ChatModelEveryday, [ChatAuto.Hard] = s.ChatModelHard, [ChatAuto.Coordinating] = s.ChatModelCoordinator },
                new() { [ChatAuto.Simple] = s.ChatEffortSimple, [ChatAuto.Everyday] = s.ChatEffortEveryday, [ChatAuto.Hard] = s.ChatEffortHard, [ChatAuto.Coordinating] = s.ChatEffortCoordinator });
    }

    /// <summary>The model and effort for a request or job (ChatAuto.Pick with the Settings' maps).</summary>
    public static AutoPick Pick(string text, string? chatModel, string? chatEffort, string? kind = null, bool documents = false, ICollection<string>? refused = null)
    {
        var (models, efforts) = AutoMaps();
        return ChatAuto.Pick(text, chatModel, chatEffort, models, efforts, kind, documents, refused);
    }

    /// <summary>A new job gets its kind, model and effort: the chat's own choice, or Automatic's for its task.</summary>
    public static void Assign(ChatJob job, string? kind)
    {
        var pick = Pick(job.Title + "\n" + job.Task, ChatModel, ChatEffort, kind);
        job.Kind = pick.Kind;
        job.Model = pick.Model;
        job.Effort = pick.Effort;
    }

    /// <summary>The bridge: job <paramref name="key"/>'s call waits its turn (<paramref name="ahead"/>: its place, 1 = next) or got it (null).</summary>
    public static void SetWaiting(string key, int? ahead)
    {
        if (BoardFor(key)?.SetWaiting(key, ahead) == true) ChangedFor(key);
    }

    /// <summary>The bridge, after a job's call: the messages sent to it while it worked, to add to the result (null when none).</summary>
    public static string? TakeAsides(string key, string tool)
    {
        var block = BoardFor(key)?.TakeAsides(key, tool, DateTime.UtcNow);
        if (block is not null) ChangedFor(key);
        return block;
    }

    private static volatile Action<string?, string>? _touched;

    /// <summary>The pane: told when the chat or one of its jobs works on a model (by title), to name it in the header.</summary>
    public static Action<string?, string>? TouchedModel { get => _touched; set => _touched = value; }

    /// <summary>The connection: the chat (<paramref name="key"/>: its key or a job's) works on model <paramref name="title"/> now.</summary>
    public static void Touched(string? key, string title) => _touched?.Invoke(key, title);

    /// <summary>The berths job <paramref name="key"/> works on, from its title, else its task ("B4-6 ladders": 4, 5, 6); empty for none (bug 176).</summary>
    public static List<int> BerthsOf(string key) =>
        JobBoard.IsChatKey(key) || BoardFor(key)?.FindKey(key) is not { } job ? []
        : (SketchProMax.Tools.JobRecipes.BerthsOf(job.Title) ?? SketchProMax.Tools.JobRecipes.BerthsOf(job.Task))?.ToList() ?? [];

    /// <summary>The connection: the model job <paramref name="key"/> was given (chat_jobs start model=…), or null.</summary>
    public static string? ModelOf(string key) => BoardFor(key)?.FindKey(key) is { RevitModel.Length: > 0 } job ? job.RevitModel : null;

    /// <summary>The bridge: job <paramref name="key"/>'s first step while not done yet (JobExample, bug 207), else null.</summary>
    public static SketchProMax.Tools.JobExample.FirstStep? FirstStepOf(string key) =>
        JobBoard.IsChatKey(key) || BoardFor(key)?.FindKey(key) is not { FirstStepDone: false, FirstStep.Length: > 0 } job ? null
        : SketchProMax.Tools.JobExample.FirstStep.FromJson(job.FirstStep);

    /// <summary>The bridge: job <paramref name="key"/> took its first step (or said why the example doesn't fit).</summary>
    public static void FirstStepTaken(string key, string? skipped)
    {
        if (!JobBoard.IsChatKey(key)) BoardFor(key)?.MarkFirstStep(key, skipped);
    }

    /// <summary>The bridge: job <paramref name="key"/> (not a chat) calls a tool that changes the model (JobBoard.MarkChanged).</summary>
    public static void ChangesModel(string key)
    {
        if (!JobBoard.IsChatKey(key)) BoardFor(key)?.MarkChanged(key);
    }

    /// <summary>
    /// The bridge: true when job <paramref name="key"/> may only read: it checks another job's work (JobReview), reviews an
    /// autopilot's goal (GoalReview) or reads before an autopilot's plan is approved. Its changes are refused.
    /// </summary>
    public static bool IsCheck(string key) => BoardFor(key)?.FindKey(key) is { ReviewOf: > 0 } or { ReadOnly: true };

    /// <summary>The pane: the project chat on the phone of the chat or job <paramref name="key"/> (null: the main chat), for ask_user.</summary>
    public static Func<string?, string>? TopicFor { get; set; }

    /// <summary>Who asks the user on their phone (ask_user): "Job 7: Existing model", or the coordinator for the main chat.</summary>
    public static string AskerName(string? key) => key is not null && BoardFor(key)?.FindKey(key) is { } job ? $"Job {job.Number}: {job.Title}" : "the coordinator";

    /// <summary>The bridge: what job <paramref name="key"/> does in Revit now (JobBoard.SetActivity), for its card and animation.</summary>
    public static void SetActivity(string key, string activity, int ahead = 0)
    {
        if (BoardFor(key)?.SetActivity(key, activity, ahead) == true) ChangedFor(key);
    }
}

/// <summary>
/// The chat as coordinator of parallel jobs (JobBoard): the main chat starts jobs with chat_jobs, each runs as its own
/// hidden Claude Code session (ClaudeCli.JobStart, its session in the chat's jobs folder, sessions.json) with a card in
/// the conversation ("pjob" item) and its own view: selecting a job (its card's Open job, or the switcher above the
/// conversation) shows the job's whole conversation in place of the main chat's, and the message box then talks to that
/// job, attachments included; Back to coordinator (or Esc) returns. Up to the Settings' number run at once; the rest wait
/// to start. A job that finishes reports back: its summary goes to the main chat as its next turn.
/// </summary>
internal sealed partial class ChatPane
{
    /// <summary>One job's run: its Claude Code process and what the run has said so far.</summary>
    private sealed class JobRun
    {
        public ChatJob Job = null!;
        public ChatEngine Engine = null!;
        /// <summary>The message the run started with (sent again from the task when its session is gone).</summary>
        public JobMessage Message = new("", []);
        public bool Resumed, Retried;
        public string LastText = "";
        public readonly Dictionary<string, ChatItem> Steps = new();
        /// <summary>When this run (or its carrying on with new messages) started, and the dollars its process reported so far: for CrewStats.</summary>
        public DateTime RunStart = DateTime.UtcNow;
        public double CostSeen;
        /// <summary>The whole input of each plan step under way (the item keeps a shortened copy), for JobPlan.</summary>
        public readonly Dictionary<string, string> PlanInputs = new();
        /// <summary>Where the current answer's time goes, for the activity log's answer_time line.</summary>
        public readonly AnswerTiming Timing = new(DateTime.UtcNow);
        /// <summary>Revit jobs its calls left running (JobHandover.Track), and the latest steps' answers, for the handover.</summary>
        public readonly HashSet<string> RevitJobs = new(StringComparer.Ordinal);
        public readonly Dictionary<string, (string Text, bool Failed)> Answers = new(StringComparer.Ordinal);
        public bool HandingOver;
        /// <summary>How much the job's latest request held (tokens, from the stream), and its first in this conversation (bug 181).</summary>
        public long Context, FirstContext;
    }

    private JobBoard? _board { get => _s.Board; set => _s.Board = value; }
    private List<ChatJob>? _boardJobs { get => _s.BoardJobs; set => _s.BoardJobs = value; }
    private Dictionary<string, JobRun> _runs => _s.Runs;
    private readonly Dictionary<int, ParallelJobCard> _jobCards = new();
    private List<int> _reports => _s.Reports;
    private DispatcherTimer? _reportTimer { get => _s.ReportTimer; set => _s.ReportTimer = value; }
    private DispatcherTimer? _jobClock { get => _s.JobClock; set => _s.JobClock = value; }
    private bool _jobsQueued { get => _s.JobsQueued; set => _s.JobsQueued = value; }

    // The job view: which job is shown (null: the main chat), its drawn items, the switcher and the job's bar.
    private int? _viewJob { get => _s.ViewJob; set => _s.ViewJob = value; }
    private readonly StackPanel _jobMessages = new();
    private readonly List<ChatItem> _jobDrawn = [];
    private ScrollViewer? _jobScroll;
    private readonly Border _switcher = new() { Visibility = Visibility.Collapsed };
    private readonly WrapPanel _switchList = new();
    private string _switchShown = "";
    private readonly Border _jobBar = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _jobBarTitle = new() { FontSize = ChatUi.SmallSize, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _jobBarState = new() { FontSize = ChatUi.SmallSize, TextWrapping = TextWrapping.Wrap };
    private Button? _jobBack, _jobStop, _jobTake;

    /// <summary>True while any of the chat's jobs runs or waits to start.</summary>
    private bool JobsOpen => _board is { } board && (board.OpenCount > 0 || _runs.Count > 0);

    /// <summary>The shown chat is With coordinator (ChatTypes).</summary>
    private bool IsCoordinator => ChatTypes.Of(_conv) == ChatTypes.Coordinator;

    internal static string JobsFolder(Conversation conv) => Path.Combine(ClaudeCli.Folder, "jobs", conv.Id.Length > 0 ? conv.Id : "chat");

    /// <summary>The shown chat's jobs: a chat opened from disk has none running (those saved running are stopped).</summary>
    private void AttachJobs()
    {
        // A chat saved before kinds existed gets its kind now (ChatTypes.Of), so it keeps it.
        _conv.Jobs ??= [];
        _conv.Type = ChatTypes.Of(_conv);
        ChatJobs.Coordinator = IsCoordinator;
        // The cards drawn were the chat shown before's.
        _jobCards.Clear();
        // A chat left working and opened again keeps its board, its running jobs and their reports.
        if (_board is not null && ReferenceEquals(_boardJobs, _conv.Jobs))
        {
            HookJobs();
            QuestionsChanged();
            return;
        }
        EndRuns("the chat was left while it worked");
        _boardJobs = _conv.Jobs;
        _conv.Questions ??= [];
        _board = new JobBoard(_conv.Jobs, _conv.Questions);
        _board.AfterReload(DateTime.UtcNow, afterUpdate: _afterUpdate);
        _reports.Clear();
        HookJobs();
        ResumeLeftPaused();
        QuestionsChanged();
    }

    /// <summary>True while the pane opens the chat a version switch handed over (AttachJobs keeps its jobs as they were).</summary>
    private bool _afterUpdate;

    /// <summary>
    /// This chat's jobs paused for an update that went in while the chat wasn't open (or the pause ended before it was), or
    /// cut off when Revit or the chat closed (bug 169): they carry on now. Never while anything is paused (Continue, or the update's own carry-on, sends them), and never a
    /// job the user paused.
    /// </summary>
    private void ResumeLeftPaused()
    {
        if (_sample || _board is not { } board || JobPause.On) return;
        if (!HoldsChat()) return; // the other Revit window with this chat open carries them on (bug 166)
        var now = DateTime.UtcNow;
        var jobs = board.LeftPausedByUpdate(now);
        if (jobs.Count == 0) return;
        var cut = jobs.Count(j => j.PausedBy == JobPause.ForCutOff);
        foreach (var job in jobs) board.Message(job.Number, job.PausedBy == JobPause.ForCutOff ? JobPause.CutOffCarryOn : JobPause.CarryOn, now);
        Tools.ActivityLog.Note("jobs_continued", cut == 0 ? $"update (chat opened): {jobs.Count} job(s)" : $"cut off (chat opened): {jobs.Count} job(s), {cut} cut off");
        if (cut > 0) Note(cut == 1 ? "A job was cut off when the chat closed; it carries on by itself from where it was." : $"{cut} jobs were cut off when the chat closed; they carry on by themselves from where they were.");
        JobsChanged();
    }

    /// <summary>
    /// This version hands over to a newer one: each job still at work is paused for the update (its session and what it
    /// wrote are kept), so the next version sends it on by itself; its process ends.
    /// </summary>
    private void PauseRunsForUpdate(bool now)
    {
        foreach (var key in _parked.Keys.ToList()) DropParked(key);
        var at = DateTime.UtcNow;
        foreach (var run in _runs.Values.ToList())
        {
            _board?.Pause(run.Job.Number, at, JobPause.ForUpdate);
            if (now) run.Engine.KillNow();
            else run.Engine.Kill();
        }
        _runs.Clear();
        _jobClock?.Stop();
    }

    /// <summary>The bridge reaches this chat's jobs (again, when a failed version switch revived this pane).</summary>
    private void HookJobs()
    {
        if (_sample || _board is null) return;
        ChatJobs.Board = _board;
        ChatJobs.Coordinator = IsCoordinator;
        var s = _s;
        ChatJobs.Changed = () => Dispatcher.BeginInvoke(new Action(() => In(s, JobsChanged)));
        RegisterBoard();
        // A model change asked here while another chat works on this model goes to that chat (ChatPane.HandOffShown).
        ChatJobs.HandOff = () => Dispatcher.BeginInvoke(new Action(() => In(_shown, HandOffShown)));
        // Each chat's own calls name its models, the shown chat's or one working in the background.
        ChatJobs.TouchedModel = (key, title) => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (SessionOf(key) is { } of) In(of, () => ModelTouched(key, title));
        }));
    }

    /// <summary>This chat's board in ChatJobs.Boards, under its chat key (again when its kind changes).</summary>
    private void RegisterBoard()
    {
        if (_sample || _board is null) return;
        var key = JobBoard.ChatKey(_conv.Id);
        if (_boardChat.Length > 0 && _boardChat != key) ChatJobs.Boards.Remove(_boardChat);
        _boardChat = key;
        var s = _s;
        ChatJobs.Boards.Set(key, _board, IsCoordinator, () => Dispatcher.BeginInvoke(new Action(() => In(s, JobsChanged))));
    }

    private string _boardChat { get => _s.BoardChat; set => _s.BoardChat = value; }

    /// <summary>The chat or one of its jobs works on another model: the header names it with the chat's own.</summary>
    private void ModelTouched(string? key, string title)
    {
        if (_sample || title.Trim().Length == 0 || string.Equals(title, _conv.Title, StringComparison.OrdinalIgnoreCase)) return;
        // Only this chat's own calls: its main chat or one of its jobs (a chat left in the background keeps its own).
        if (key is not null && key != JobBoard.ChatKey(_conv.Id) && _board?.FindKey(key) is null) return;
        if (Hidden)
        {
            _conv.Models ??= [];
            if (!_conv.Models.Any(m => string.Equals(m, title, StringComparison.OrdinalIgnoreCase))) _conv.Models.Add(title);
            SaveSoon();
            return;
        }
        _conv.Models ??= [];
        if (_conv.Models.Any(m => string.Equals(m, title, StringComparison.OrdinalIgnoreCase))) return;
        _conv.Models.Add(title);
        ShowTitle();
        SaveSoon();
    }

    /// <summary>Ends every running job's process (the chat is left, Revit closes, the core switches versions).</summary>
    // ---- Warm engines: a finished job's Claude Code stays up a while, for the fix or next part sent to it ----------------

    private sealed class ParkedEngine
    {
        public ChatEngine Engine = null!;
        public string Model = "", Effort = "", Address = "";
        public DispatcherTimer? Timer;
    }

    private Dictionary<string, ParkedEngine> _parked => _s.Parked;

    /// <summary>How long a finished job's process stays up for a message to it (a review's fix, the next part).</summary>
    internal static readonly TimeSpan ParkFor = TimeSpan.FromMinutes(10);

    /// <summary>At most this many finished jobs' processes stay up (each holds memory).</summary>
    internal const int MaxParked = 2;

    /// <summary>
    /// A job finished well: its Claude Code process is kept running for <see cref="ParkFor"/>, so a message to the job (the
    /// coordinator's fix, the review team's gap, the next part) goes straight in, with no start and no reopening of its
    /// conversation. False when it can't be kept (the caller ends it).
    /// </summary>
    private bool Park(JobRun run)
    {
        if (!run.Engine.IsAlive || _stopped) return false;
        DropParked(run.Job.Key);
        while (_parked.Count >= MaxParked) DropParked(_parked.First().Key);
        var parked = new ParkedEngine { Engine = run.Engine, Model = run.Engine.Model, Effort = run.Engine.Effort, Address = run.Engine.McpAddress };
        var key = run.Job.Key;
        parked.Timer = SessionTimer(ParkFor, () =>
        {
            if (_parked.TryGetValue(key, out var p) && p == parked) DropParked(key);
            else parked.Timer?.Stop();
        });
        parked.Timer.Start();
        _parked[key] = parked;
        return true;
    }

    /// <summary>The job's kept process, when it still runs the model and effort the job now needs; null otherwise (and it ends).</summary>
    private ChatEngine? TakeParked(string key, string model, string effort)
    {
        if (!_parked.TryGetValue(key, out var p)) return null;
        _parked.Remove(key);
        p.Timer?.Stop();
        if (p.Engine.IsAlive && p.Model == model && p.Effort == effort && p.Address == ClaudeCli.McpAddress) return p.Engine;
        p.Engine.Dispose();
        return null;
    }

    private void DropParked(string key)
    {
        if (!_parked.TryGetValue(key, out var p)) return;
        _parked.Remove(key);
        p.Timer?.Stop();
        p.Engine.Dispose();
    }

    /// <summary>
    /// The chat's runs end for something nobody asked for (Revit closes, the chat is left): each job still at work is cut off
    /// (JobBoard.CutOff, its session and what it wrote are kept), so it carries on by itself from where it was when this chat
    /// is open again (bug 169); <paramref name="why"/> is said on its card. Its process ends.
    /// </summary>
    private void EndRuns(string why, bool now = false)
    {
        foreach (var key in _parked.Keys.ToList()) DropParked(key);
        foreach (var run in _runs.Values.ToList())
        {
            if (_board is { } board && !board.CutOff(run.Job.Number, DateTime.UtcNow, why)) board.Stop(run.Job.Number, DateTime.UtcNow, why);
            if (now) run.Engine.KillNow();
            else run.Engine.Kill();
        }
        _runs.Clear();
        _jobClock?.Stop();
    }

    /// <summary>Something changed (a chat_jobs call, a turn waiting in Revit, Stop): start, stop and redraw, once per moment.</summary>
    private void JobsChanged()
    {
        if (_jobsQueued) return;
        _jobsQueued = true;
        Later(() =>
        {
            _jobsQueued = false;
            if (_board is null || _stopped) return;
            // Stopped from the main chat or a card: its process ends now.
            foreach (var run in _runs.Values.Where(r => r.Job.State == JobBoard.Stopped).ToList()) EndRun(run, kill: true);
            PumpJobs();
            ShowJobCards();
            RefreshJobView();
            QuestionsChanged();
            SaveSoon();
            ShowElsewhere();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// This Revit window holds the shown or worked-in chat (ChatLease): taken when free, renewed when already its own.
    /// False while another running Revit window holds it; then this window starts and carries on none of its jobs, so the
    /// same work isn't done twice on the model (bug 166, 30 Dec 2026: two windows on one central both ran jobs 2
    /// and 3). The chat says so once.
    /// </summary>
    private bool HoldsChat()
    {
        if (_sample) return true;
        var file = ChatStore.PathOf(_conv);
        if (ChatLease.Take(file))
        {
            _s.HeldNoted = false;
            if (_s.Elsewhere) TookOver();
            return true;
        }
        _s.Elsewhere = true;
        if (!_s.HeldNoted)
        {
            _s.HeldNoted = true;
            Note("Another Revit window has this chat open, so its jobs run there and not here too. Follow them in that window. " +
                "If that window closes, they carry on here within a few minutes.");
            Tools.ActivityLog.Note("chat_held_elsewhere", $"{_conv.Title}: jobs left to Revit process {ChatLease.Holder(file)}");
        }
        return false;
    }

    /// <summary>Every minute: this window says again that it holds each chat it has open (ChatLease.Fresh).</summary>
    private void RenewLeases()
    {
        if (_sample || _handedOver) return;
        foreach (var s in Sessions)
        {
            if (!ChatLease.Take(ChatStore.PathOf(s.Conv))) s.Elsewhere = true;
            else if (s.Elsewhere) In(s, TookOver);
        }
    }

    /// <summary>
    /// This window has just taken a chat another Revit window held (that window closed, or let go of it while its version
    /// was switched): the holder's jobs, as it saved them, become this window's, and the ones it paused for the update or
    /// cut off carry on here (bug 178, 30 Dec 2026: two windows on one chat; while one switched versions the other took the
    /// chat and jobs 6, 7 and 11 stayed paused for the update, as neither window sent them on). Once: the lease lets only
    /// one window take it, and a job sent on is no longer paused.
    /// </summary>
    private void TookOver()
    {
        _s.Elsewhere = false;
        _s.HeldNoted = false;
        if (_sample) return;
        try
        {
            var file = _conv.File;
            // Always the newest saved list, also when this window saved over it in between (bug 189).
            if (file.Length > 0 && System.IO.File.Exists(file) && ChatStore.Read(file) is { } theirs)
                ChatStore.MergeNewer(_conv, theirs, jobsHeldByThem: true);
        }
        catch (Exception) { /* this window's copy of the jobs stands */ }
        Tools.ActivityLog.Note("chat_taken_over", $"{_conv.Title}: this Revit window runs its jobs now");
        ResumeLeftPaused();
        JobsChanged();
    }

    /// <summary>Revit closing: another window may run these chats' jobs at once.</summary>
    private void ReleaseLeases()
    {
        if (_sample) return;
        foreach (var s in Sessions) ChatLease.Release(ChatStore.PathOf(s.Conv));
    }

    /// <summary>Starts the jobs waiting to start, while fewer than the Settings' number run (never in a Simple chat).</summary>
    private void PumpJobs()
    {
        if (_board is null || _sample || _stopped || _setup != Setup.Ready || _install is null || !IsCoordinator) return;
        if (Run is { State: AutopilotRun.Paused }) return; // an autopilot paused at a usage limit starts nothing new
        if (Run is { Updating.Length: > 0 }) return; // nor one waiting for an update to go in
        if (_s.UpdateHold.Length > 0) return; // nor a chat whose jobs let a newer version go in (UpdateTick)
        if (JobPause.On) return; // nor while paused (Pause all, or for an update)
        if (!HoldsChat()) return; // nor a chat another Revit window has open and runs the jobs of (bug 166)
        if (Run is { State: AutopilotRun.Planning or AutopilotRun.Approval }) _board.ReadOnlyUntilStarted(); // reading before the plan is approved
        foreach (var (job, message) in _board.ToStart(ChatJobs.Limit, DateTime.UtcNow)) _ = StartRun(job, message);
        if (_runs.Count > 0) StartJobClock();
    }

    /// <summary>The stream-json line for a job's message: its text, and its attached files the way the main chat sends them.</summary>
    private static string JobLine(JobMessage message)
    {
        var files = message.Files.Where(File.Exists).Select(f => new Attachment { Path = f, Name = Path.GetFileName(f) }).ToList();
        // The active view and the selection (a job keeps no count of changes since an answer: its task says what is known).
        var text = message.Text + Revit.ChatModelWatch.Note(CurrentModelKey, changes: false);
        if (files.Count == 0) return StreamInput.UserMessage(text, []);
        try { return BuildMessage(text, files, new AttachedSoFar()); }
        catch (Exception ex)
        {
            return StreamInput.UserMessage(message.Text + $"\n\n(The attached files couldn't be read here: {ex.Message} Their paths: " + string.Join("; ", message.Files) + ")", []);
        }
    }

    /// <summary>
    /// A new job's first step (bug 207): for a check, the copy its job started from, now as the one check; else the closest
    /// finished example of its work (a finished sheet, a saved tool, an earlier job's steps). Null when there is none.
    /// </summary>
    private SketchProMax.Tools.JobExample.FirstStep? ExampleFor(ChatJob job)
    {
        try
        {
            if (job.ReviewOf > 0)
            {
                var checkedJob = _board?.Find(job.ReviewOf);
                if (SketchProMax.Tools.JobExample.FirstStep.FromJson(checkedJob?.FirstStep) is { Tool: SketchProMax.Tools.JobExample.FromBerth or SketchProMax.Tools.JobExample.Like } copy)
                    return copy with { Why = "the job you check started from this finished example: run it once, with check_only, and its list is your check" };
                return checkedJob is null ? null : SketchProMax.Tools.JobExample.For(checkedJob.Title, checkedJob.Task, null, null, check: true);
            }
            if (job.GoalCheck != 0 || job.ReadOnly) return null;
            return SketchProMax.Tools.JobExample.For(job.Title, job.Task, ReadyTools(), SketchProMax.Tools.JobRecipes.FirstOf(job.Title, job.Task, job.Key, _conv.Key));
        }
        catch (Exception) { return null; }
    }

    /// <summary>The ready-made tools on this PC, for a new job's hints (bug 128).</summary>
    private static List<SketchProMax.Tools.WorkedCode.ReadyTool> ReadyTools() => SketchProMax.Tools.LearnedTools.Ready();

    private async Task StartRun(ChatJob job, JobMessage message, bool fresh = false, bool handover = false)
    {
        var folder = JobsFolder(_conv);
        JobPause.TookRefusal(job.Key); // a refusal from an earlier run doesn't count for this one
        // A handover's message started again (its session couldn't be reopened): it still has everything.
        handover |= fresh && message.Text.StartsWith(JobHandover.Mark, StringComparison.Ordinal);
        var resume = job.HasSession && !fresh && !handover ? JobSessions.Get(folder, job.Key) : null;
        if (job.HasSession && resume is null && !handover) message = _board!.Restart(job, message);
        string? session = null;
        if (resume is null && handover)
        {
            // A handover (bug 174): its message already has the task, rules, files and hints, word for word.
            session = Guid.NewGuid().ToString();
            JobSessions.Set(folder, job.Key, session);
            job.SessionSteps = 0;
        }
        else if (resume is null)
        {
            // A new session: it gets the chat's agreed rules with its task, the same rules its check judges by (bug 115).
            if (job.ReviewOf == 0 && JobReview.RulesForJob(_conv.Recall, ChatRecall.Earlier(_conv.Key, _conv.Id)) is { Length: > 0 } rules) message = message with { Text = message.Text + rules };
            // And the files the user attached in this chat, with what they were for (bug 163), the job's check too.
            if (ChatRecall.SentFiles([_conv]) is { Length: > 0 } sent) message = message with { Text = message.Text + "\n\n" + sent };
            // And the kept code that did its kind of work, so it starts from that rather than writing it again (bug 127).
            // A job like one done before (in any chat) replays its steps (bug 135).
            if (SketchProMax.Tools.JobRecipes.HintFor(job.Title, job.Task, job.Key, _conv.Key) is { Length: > 0 } replay) message = message with { Text = message.Text + replay };
            // And its first step: the closest finished example, which the bridge holds it to (bug 207).
            if (ExampleFor(job) is { } first)
            {
                job.FirstStep = first.ToJson();
                job.FirstStepDone = false;
                message = message with { Text = message.Text + SketchProMax.Tools.JobExample.TaskLine(first) };
            }
            if (SketchProMax.Tools.WorkedCode.JobHintFor(job.Title + " " + job.Task, ReadyTools()) is { Length: > 0 } kept) message = message with { Text = message.Text + kept };
            session = Guid.NewGuid().ToString();
            JobSessions.Set(folder, job.Key, session);
            job.HasSession = true;
            job.SessionSteps = 0;
        }
        if (job.Model.Length == 0) ChatJobs.Assign(job, null); // a job saved before the pickers
        var install = _install!;
        var model = job.Model;
        var effort = ClaudeCli.EffortRefused ? "" : job.Effort;
        var key = job.Key;
        // A job that finished a few minutes ago still has its process (Park): the message goes straight in.
        var warm = resume is not null ? TakeParked(key, model, effort) : null;
        if (warm is null) DropParked(key);
        var engine = warm ?? new ChatEngine(Dispatcher, install, resume, model, () => ClaudeCli.JobStart(install, key, resume, session, model, effort), effort: effort, job: key);
        var run = new JobRun { Job = job, Engine = engine, Message = message, Resumed = resume is not null };
        _runs[key] = run;
        // Its events are handled in its chat, shown or working in the background.
        var s = _s;
        engine.Event += e => In(s, () => { if (_runs.TryGetValue(key, out var r) && r == run) OnJobEvent(run, e); });
        engine.Exited += tail => In(s, () => { if (_runs.TryGetValue(key, out var r) && r == run) OnJobExited(run, tail); });
        ShowJobCards();
        ShowSwitcher();
        try
        {
            var line = await On(Task.Run(() => JobLine(message)));
            if (!_runs.TryGetValue(key, out var still) || still != run) return; // stopped meanwhile
            if (warm is not null) await On(engine.SendAsync(line));
            else await On(engine.StartAsync(line));
        }
        catch (Exception ex)
        {
            if (!_runs.TryGetValue(key, out var r) || r != run) return;
            if (ex is IOException && await On(Task.Run(() => engine.WaitForExit(500)))) return; // Exited says why
            EndRun(run, kill: true);
            _board?.RunEnded(job, false, $"It couldn't start ({ex.Message}). Send it a message to try again.", DateTime.UtcNow);
            ShowJobCards();
        }
    }

    private void OnJobEvent(JobRun run, ChatEvent e)
    {
        var board = _board;
        if (board is null) return;
        var now = DateTime.UtcNow;
        switch (e)
        {
            case ContextEvent context:
                // How big the conversation is: past JobHandover.TooBig it is handed over at the end of the step (bug 181).
                run.Context = context.Tokens;
                if (run.FirstContext == 0) run.FirstContext = context.Tokens;
                return;
            case InitEvent init:
                if (init.SessionId.Length > 0) JobSessions.Set(JobsFolder(_conv), run.Job.Key, init.SessionId);
                var address = run.Engine.McpAddress;
                var server = init.Servers.FirstOrDefault(s => s.Name == ClaudeCli.ServerName);
                if (server.Name is null)
                    board.AddNote(run.Job, ToolsNote.Missing(inside: address.Length > 0, job: true), now);
                else if (server.Status is not ("connected" or "pending" or ""))
                {
                    var status = server.Status;
                    _ = Task.Run(() => ClaudeCli.ToolsFailed(status, address, job: true)).ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { board.AddNote(run.Job, t.Result, DateTime.UtcNow); }
                        catch (Exception) { /* on Revit's UI thread: a note that can't be added must not escape */ }
                    })), TaskContinuationOptions.OnlyOnRanToCompletion);
                }
                break;
            case AssistantTextEvent text when text.Text.Trim().Length > 0:
                run.LastText = text.Text.Trim();
                board.AddItem(run.Job, new ChatItem { Kind = "assistant", Text = run.LastText }, now);
                break;
            case ToolUseEvent tool when !run.Steps.ContainsKey(tool.Id):
            {
                var name = StreamParser.ShortName(tool.Name);
                var summary = StepNames.Describe(name, tool.InputJson);
                run.Steps[tool.Id] = board.AddItem(run.Job, new ChatItem
                {
                    Kind = "tool", Name = name, State = "running", Text = summary, Input = tool.InputJson.Length > 0 ? Pretty(tool.InputJson) : "",
                }, now);
                run.Job.Now = JobBoard.OneLine(StepNames.Line(name, summary), 120);
                run.Timing.ToolStarted(tool.Id, name, now);
                if (JobPlan.IsPlanTool(name)) run.PlanInputs[tool.Id] = tool.InputJson;
                break;
            }
            case ToolResultEvent result when run.Steps.TryGetValue(result.ToolUseId, out var step):
            {
                var state = result.IsError ? "failed" : "done";
                run.Timing.ToolEnded(result.ToolUseId, now);
                if (_viewJob == run.Job.Number && _rows.TryGetValue(step, out var row)) SetTool(row, state, step.Text, result.Text);
                else
                {
                    step.State = state;
                    if (result.Text.Length > 0) step.Result = result.Text.Length > MaxResult ? result.Text.Substring(0, MaxResult) + "…" : result.Text;
                }
                if (!result.IsError && FilesItem(step.Name, result.Text) is { } files) board.AddItem(run.Job, files, now);
                // The plan moved on: the worker's progress in the crew strip follows.
                if (run.PlanInputs.TryGetValue(result.ToolUseId, out var planInput))
                {
                    run.PlanInputs.Remove(result.ToolUseId);
                    if (!result.IsError && board.UpdatePlan(run.Job, step.Name, planInput, result.Text)) ShowSwitcher();
                }
                // A long conversation is handed over to a fresh one at the end of a step (bug 174).
                run.Job.SessionSteps++;
                JobHandover.Track(run.RevitJobs, step.Name, result.Text);
                if (run.Answers.Count >= 40) run.Answers.Clear(); // only the latest steps' answers are needed
                run.Answers[result.ToolUseId] = (result.Text, result.IsError);
                if (HandOverDue(run)) HandOverSoon(run);
                break;
            }
            case ResultEvent end:
                OnJobResult(run, end);
                return;
            case UsageEvent usage:
                OnUsage(usage.Usage, run.Job.Key); // a job's answers report the plan's usage too, and count to its budget
                return;
            default:
                return;
        }
        ShowJobCard(run.Job.Number);
        RefreshJobView();
        SaveSoon();
    }

    private void OnJobResult(JobRun run, ResultEvent end)
    {
        var board = _board!;
        var now = DateTime.UtcNow;
        if (end.SessionId.Length > 0) JobSessions.Set(JobsFolder(_conv), run.Job.Key, end.SessionId);
        // The worker's numbers: this run's time, tokens and dollars.
        CrewStats.Add(new CrewRecord
        {
            Start = run.RunStart, End = now, Role = CrewRecord.Worker, Slot = run.Job.Worker, Chat = _conv.Id, Job = run.Job.Number,
            In = end.InputTokens, Out = end.OutputTokens, Usd = CrewStats.Rise(ref run.CostSeen, end.CostUsd), Ok = !end.IsError,
        });
        run.RunStart = now;
        Tools.ActivityLog.Note("answer_time", run.Timing.Line($"Job {run.Job.Number}", now, run.Engine.ThinkingMs(end.ApiMs)));
        run.Timing.Restart(now);
        var message = end.Text.Trim().Length > 0 ? end.Text.Trim() : string.Join(" ", end.Errors);
        if (end.IsError && run.Resumed && !run.Retried && message.IndexOf("No conversation found", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            Restart(run);
            return;
        }
        // "Prompt is too long": sending it a message again only fails again (job 11, 30 Dec 2026: two tries, then it stopped).
        // It is handed over to a fresh conversation instead, twice at most; if that can't be done it ends as before (bug 181).
        if (end.IsError && JobHandover.IsTooLong(message) && !run.HandingOver && run.Job.TooLongHandovers < JobHandover.MaxTooLong)
        {
            run.Job.TooLongHandovers++;
            _ = TooLongAsync(run, end);
            return;
        }
        string summary;
        if (!end.IsError) summary = message.Length > 0 ? message : run.LastText;
        else if (System.Text.RegularExpressions.Regex.IsMatch(message, @"usage limit|rate limit|limit reached|out of (extra )?usage", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            summary = $"Your plan's usage limit is reached: {message}. Send it a message to carry on when the limit resets.";
        else if (SignInHealth.LooksBlocked(message)) summary = SignInHealth.JobNetBlocked(message);
        else if (LooksSignedOut(message))
        {
            SignInLost();
            summary = JobSignInError;
        }
        else summary = (message.Length > 0 ? message : "It reported an error.") + " Send it a message to try again.";
        // It stopped because Pause all refused its call (bug 111): set aside as paused, not finished, so Continue sends
        // it on. Continue already pressed meanwhile: it carries on now.
        // Taken over by the user (Take over): whatever made its turn end, it waits for Hand back.
        var held = JobPause.IsHeld(run.Job.Key);
        if (!end.IsError && (JobPause.TookRefusal(run.Job.Key) | held) && board.Pause(run.Job.Number, now, held ? JobPause.ForTakeover : null))
        {
            Tools.ActivityLog.Note("job_paused_at_stop", $"job {run.Job.Number}" + (held ? " (taken over)" : ""));
            EndRun(run, kill: false, park: true);
            if (!JobPause.On && !held)
            {
                board.Message(run.Job.Number, JobPause.CarryOn, now);
                JobsChanged();
                PumpJobs();
            }
            Save();
            return;
        }
        // Messages sent while it ran: it carries on with them in the same process.
        if (board.RunEnded(run.Job, !end.IsError, summary, now) is { } next)
        {
            run.Steps.Clear();
            run.Message = next;
            _ = Task.Run(() => JobLine(next)).ContinueWith(t => run.Engine.SendAsync(t.Result), TaskScheduler.Default).Unwrap().ContinueWith(_ => { }, TaskScheduler.Default);
            ShowJobCard(run.Job.Number);
            RefreshJobView();
            SaveSoon();
            return;
        }
        if (end.IsError) board.AddItem(run.Job, new ChatItem { Kind = "error", Text = summary }, now);
        if (end.IsError && held) TakeoverEnded(run.Job);
        if (end.IsError && Autopilot.LostAccess(message)) AutopilotLostAccess(message);
        EndRun(run, kill: false, park: !end.IsError);
        Report(run.Job);
    }

    private void OnJobExited(JobRun run, string tail)
    {
        if (_board is not { } board) return;
        if (!run.Engine.Initialized && run.Resumed && !run.Retried)
        {
            Restart(run); // its session couldn't be reopened (deleted, or from another PC)
            return;
        }
        EndRun(run, kill: false);
        if (run.Job.State == JobBoard.Stopped) return;
        // Taken over by the user: its process ending is what Take over waits for.
        if (JobPause.IsHeld(run.Job.Key) && board.Pause(run.Job.Number, DateTime.UtcNow, JobPause.ForTakeover))
        {
            JobPause.TookRefusal(run.Job.Key);
            RefreshJobView();
            SaveSoon();
            return;
        }
        if (!run.Engine.Initialized && run.Engine.Effort.Length > 0 && ChatAuto.IsEffortRefusal(tail))
        {
            // An older Claude Code without --effort: the same run again without it.
            ClaudeCli.EffortRefused = true;
            board.AddNote(run.Job, "This Claude Code doesn't take an effort setting, so the job runs at its default effort.", DateTime.UtcNow);
            _ = StartRun(run.Job, run.Message, fresh: !run.Resumed).ContinueWith(_ => { }, TaskScheduler.Default);
            return;
        }
        var detail = Last(tail, 300);
        var lost = LooksSignedOut(tail);
        if (lost) SignInLost();
        var why = lost ? JobSignInError
            : SignInHealth.LooksBlocked(tail) ? SignInHealth.JobNetBlocked(tail)
            : "It stopped unexpectedly." + (detail.Length > 0 ? " " + detail : "") + " Send it a message to try again.";
        board.RunEnded(run.Job, false, why, DateTime.UtcNow);
        board.AddItem(run.Job, new ChatItem { Kind = "error", Text = why }, DateTime.UtcNow);
        if (Autopilot.LostAccess(tail)) AutopilotLostAccess(tail);
        RefreshJobView();
        Report(run.Job);
    }

    /// <summary>
    /// True when the job's conversation reached the handover steps (Settings > Chat) and nothing of it is under way: no
    /// step of its own is running, the bridge has no call of it, and no Revit job it started is still running. So it is
    /// never cut in the middle of a change.
    /// </summary>
    private bool HandOverDue(JobRun run)
    {
        if (run.HandingOver || run.Job.ReviewOf != 0 || run.Job.State == JobBoard.Stopped || JobPause.IsHeld(run.Job.Key)) return false;
        int limit;
        try { limit = AgentSettings.Load().ChatJobHandoverSteps; }
        catch (Exception) { limit = JobHandover.DefaultSteps; }
        // By size as well as by steps (bug 181): a few steps with big answers can fill a conversation long before 40.
        var due = (limit > 0 && run.Job.SessionSteps >= limit) || (run.Job.SessionSteps >= JobHandover.MinSteps && JobHandover.TooBig(run.Context, run.FirstContext));
        return due && SafeToHandOver(run);
    }

    private static bool SafeToHandOver(JobRun run) =>
        run.Steps.Values.All(s => s.State != "running") && run.RevitJobs.Count == 0 && !JobPause.Calling(run.Job.Key);

    /// <summary>
    /// The job carries on in a fresh conversation (bug 174): its process ends at the end of a step, and a new one starts
    /// with everything that matters from the old conversation (JobHandover.Build). The transcript is read off Revit's
    /// thread. When it can't be read, the job simply carries on where it is.
    /// </summary>
    private void HandOverSoon(JobRun run) => _ = HandOverAsync(run, "").ContinueWith(t => Tools.ActivityLog.Note("job_handover_failed",
        $"job {run.Job.Number}: {t.Exception?.GetBaseException().Message}"), TaskContinuationOptions.OnlyOnFaulted);

    private async Task<bool> HandOverAsync(JobRun run, string why)
    {
        run.HandingOver = true;
        var key = run.Job.Key;
        var session = JobSessions.Get(JobsFolder(_conv), key);
        var steps = run.Job.SessionSteps;
        var read = session is null ? null : await On(Task.Run(() => HistoryArchive.Find(session)));
        // It moved on meanwhile (it ended or was stopped): nothing to hand over.
        if (!_runs.TryGetValue(key, out var still) || still != run) return false;
        if (read is null)
        {
            Tools.ActivityLog.Note("job_handover_skipped", $"job {run.Job.Number}: its conversation's transcript wasn't found");
            run.Job.SessionSteps = 0; // asked again after as many steps more
            run.HandingOver = false;
            return false;
        }
        // Built while it thinks on: it is handed over only if no new step started meanwhile (else at the end of a later step).
        var answers = new Dictionary<string, (string Text, bool Failed)>(run.Answers);
        var job = run.Job;
        string text;
        try { text = await On(Task.Run(() => JobHandover.Build(read(), job.Number, job.Title, steps, tool => !StepNames.ReadOnly(tool), answers))); }
        catch (Exception ex)
        {
            // It couldn't be built: the job carries on in its own conversation.
            Tools.ActivityLog.Note("job_handover_failed", $"job {job.Number}: {ex.GetBaseException().Message}");
            job.SessionSteps = 0;
            run.HandingOver = false;
            return false;
        }
        if (!_runs.TryGetValue(key, out still) || still != run || _board is not { } board || job.State == JobBoard.Stopped) return false;
        if (!SafeToHandOver(run) || run.Answers.Keys.Any(id => !answers.ContainsKey(id)))
        {
            run.HandingOver = false;
            return false;
        }
        // Ended and started again at once, so its place among the jobs running is kept.
        var files = run.Message.Files;
        EndRun(run, kill: true);
        Tools.ActivityLog.Note("job_handover", $"job {job.Number}: after {steps} steps, {text.Length:N0} characters" + (run.Context > 0 ? $", {run.Context:N0} tokens" : "") + why);
        board.AddNote(job, why.Length > 0
            ? "Its conversation grew too long for one request, so it carries on in a fresh one with your messages, what it did and what is left."
            : $"Carries on in a fresh conversation after {steps} steps, with your messages, what it did and what is left, so each step is quicker.", DateTime.UtcNow);
        await StartRun(job, new JobMessage(text, files), handover: true);
        return true;
    }

    private async Task TooLongAsync(JobRun run, ResultEvent end)
    {
        bool moved;
        try { moved = await HandOverAsync(run, " (its conversation was too long for one request)"); }
        catch (Exception ex) { moved = false; Tools.ActivityLog.Note("job_handover_failed", $"job {run.Job.Number}: {ex.GetBaseException().Message}"); }
        if (moved) return;
        run.Job.TooLongHandovers = JobHandover.MaxTooLong; // not again: it ends the usual way
        if (_runs.TryGetValue(run.Job.Key, out var still) && still == run) OnJobResult(run, end);
    }

    /// <summary>The job's session is gone: the same run starts again from its task in a new session.</summary>
    private void Restart(JobRun run)
    {
        EndRun(run, kill: true);
        _board!.AddNote(run.Job, "Its earlier session couldn't be reopened, so it starts again from its task.", DateTime.UtcNow);
        _ = StartRun(run.Job, run.Message, fresh: true).ContinueWith(_ => { }, TaskScheduler.Default);
        if (_runs.TryGetValue(run.Job.Key, out var again)) again.Retried = true;
    }

    /// <summary>The run is over (its process ends): the next waiting job may start.</summary>
    private void EndRun(JobRun run, bool kill, bool park = false)
    {
        if (_runs.TryGetValue(run.Job.Key, out var r) && r == run) _runs.Remove(run.Job.Key);
        if (kill) run.Engine.Kill();
        else if (!park || !Park(run)) run.Engine.Dispose();
        // Steps still turning when the run ended: they won't finish now.
        foreach (var step in run.Steps.Values.Where(s => s.State == "running"))
        {
            if (_viewJob == run.Job.Number && _rows.TryGetValue(step, out var row)) SetTool(row, "stopped", step.Text, "");
            else step.State = "stopped";
        }
        ShowJobCard(run.Job.Number);
        RefreshJobView();
        ShowSwitcher();
        SaveSoon();
        if (_runs.Count == 0) _jobClock?.Stop();
        Later(() =>
        {
            PumpJobs();
            // A chat in the background with nothing left to do is marked finished.
            if (Hidden) AwayCheck();
            // A model switch held while jobs ran happens once they all ended.
            In(_shown, TryPendingModel);
        }, DispatcherPriority.Background);
    }

    /// <summary>The 5-hour limit rose with job <paramref name="key"/>'s request: counted to it, and over its budget it pauses (JobBudget).</summary>
    private void ChargeJob(string key, double rise)
    {
        double budget;
        // An autopilot's jobs have their own budget (Settings > Chat > Autopilot).
        try { budget = JobBudget.Share(Run is { Active: true } ? AgentSettings.Load().AutopilotJobBudget : AgentSettings.Load().ChatJobBudget); }
        catch (Exception) { budget = JobBudget.Share(JobBudget.DefaultPercent); }
        if (_board?.Charge(key, rise, budget, DateTime.UtcNow) is not { } job) return;
        if (_runs.TryGetValue(key, out var run)) EndRun(run, kill: true);
        var text = $"Job {job.Number} paused: it used {JobBudget.Percent(job.Spent - job.BudgetFrom)} of your 5-hour limit, its budget (Settings > Chat). " +
                   "Send it a message to let it carry on.";
        Note(text);
        Status(text, spin: false);
        Report(job);
    }

    // ---- Reporting back to the main chat ----------------------------------------------------------------------------

    /// <summary>A job finished (or failed): its summary goes to the main chat soon, several at once when they end together.</summary>
    private void Report(ChatJob job)
    {
        var now = DateTime.UtcNow;
        // A job done is remembered so a job like it later replays its steps (bug 135); a check's verdict marks it passed.
        if (job.State == JobBoard.Done && job.GoalCheck == 0)
            SketchProMax.Tools.JobRecipes.Remember(job.Key, job.Title, job.Task, JobSessions.Get(JobsFolder(_conv), job.Key), job.PassedAt > DateTime.MinValue, now, _conv.Key);
        if (job.State == JobBoard.Done)
        {
            job.NetRetries = 0;
            job.AutoRetries = 0;
        }
        // The network blocked it (an office web filter, a dropped connection; bug 137): the sign-in is fine, so it waits
        // a little and carries on by itself, a few times, instead of stopping for a sign-in that never expired.
        if (job.State == JobBoard.Failed && SignInHealth.IsNetBlocked(job.Summary) && job.NetRetries < SignInHealth.NetRetries && _board is { } net)
        {
            job.NetRetries++;
            var wait = SignInHealth.NetRetryWait(job.NetRetries);
            var number = job.Number;
            Tools.ActivityLog.Note("job_net_retry", $"job {number} try {job.NetRetries} in {wait.TotalSeconds:0} s: {JobBoard.OneLine(job.Summary, 200)}");
            net.AddNote(job, $"The network blocked it, so it tries again by itself in {(wait.TotalMinutes >= 1 ? $"{wait.TotalMinutes:0} min" : $"{wait.TotalSeconds:0} s")} " +
                             $"(try {job.NetRetries} of {SignInHealth.NetRetries}).", now);
            DispatcherTimer? once = null;
            once = SessionTimer(wait, () =>
            {
                once?.Stop();
                // Sent a message meanwhile, or stopped: nothing to do.
                if (job.State != JobBoard.Failed || _board is not { } b) return;
                b.Message(number, SignInHealth.NetCarryOn, DateTime.UtcNow);
                JobsChanged();
                PumpJobs();
                SaveSoon();
            });
            once.Start();
            RefreshJobView();
            SaveSoon();
            return;
        }
        // Nobody is there to press "try again" (an autopilot run, or the user away; 30 Dec 2026 the owner: jobs must not
        // depend on me): a job that ended with a problem nobody chose (its process ended, no progress for 20 minutes, a
        // tool kept failing) is started again by itself, twice at most, before it counts as failed (bug 169). Not the usage
        // limit or a lost sign-in (those wait for the limit or the sign-in), nor a job the user or a stop ended.
        var autopilot = Run is { State: AutopilotRun.Running };
        if ((autopilot || Run is null) && _board is { } retry && Autopilot.RetryMessage(job, autopilot) is { } again)
        {
            job.AutoRetries++;
            Tools.ActivityLog.Note("job_retry", $"job {job.Number} try {job.AutoRetries}: {JobBoard.OneLine(job.Summary, 200)}");
            retry.AddNote(job, $"It ended with a problem, so it carries on by itself (try {job.AutoRetries} of {Autopilot.MaxRetries}).", now);
            retry.Message(job.Number, again, now);
            JobsChanged();
            SaveSoon();
            return;
        }
        // A goal reviewer's report goes to the run (GoalReview), not to the coordinator's chat.
        if (job.GoalCheck > 0)
        {
            if (!job.Open) GoalCheckEnded(job);
            return;
        }
        // A teammate's check ended: the job it checked is reported now, with the verdict.
        if (job.ReviewOf > 0)
        {
            if (_board?.ReviewEnded(job, now) is { } checkedJob)
            {
                // Parts found not done: the job goes back to finish exactly those by itself, and is checked again.
                if (JobReview.SendBack(checkedJob))
                {
                    Tools.ActivityLog.Note("job_sent_back", $"job {checkedJob.Number} after check {checkedJob.Reviews}: {JobBoard.OneLine(checkedJob.Review, 200)}");
                    _board.Message(checkedJob.Number, JobReview.FixMessage(checkedJob), now);
                    // From here the model's changes are kept for its next check, so that check reads only what changed (bug 204).
                    if (JobModelTitle(checkedJob) is { Length: > 0 } watched) Revit.ChangeTracker.WatchTitle(watched, "check:" + checkedJob.Key);
                    JobsChanged();
                    PumpJobs();
                    SaveSoon();
                }
                else Report(checkedJob);
            }
            return;
        }
        if (job.State is not (JobBoard.Done or JobBoard.Failed) && !job.OverBudget || job.Review == JobReview.Pending) return;
        // Finished: a second worker checks the work in the model first (Settings > Chat).
        if (job.State == JobBoard.Done && _board is { } board && JobReview.Wanted(AgentSettings.Load().ChatJobReview, Run is { Active: true }, job)
            && board.StartReview(job.Number, now, AskedWords(job.Created), ChatRecall.Join(_conv.Recall, ChatRecall.Earlier(_conv.Key, _conv.Id)), ChangedSinceCheck(job)) is { } check)
        {
            ChatJobs.Assign(check, ChatAuto.Everyday);
            ShowJobCards();
            PumpJobs();
            SaveSoon();
            return;
        }
        RoutineEnded(job);
        if (!_reports.Contains(job.Number)) _reports.Add(job.Number);
        _reportTimer ??= SessionTimer(TimeSpan.FromSeconds(1.5), () => OnReportTick(null, EventArgs.Empty));
        _reportTimer.Stop();
        _reportTimer.Start();
    }

    /// <summary>
    /// What the user asked, in their own words, for a check (JobReview.Task): their last three messages before the job was
    /// made (its task was written from those; a later message about other work isn't this job's part; what the job was
    /// told later is read from the job itself).
    /// </summary>
    private string AskedWords(DateTime before)
    {
        var said = _conv.Items.Where(i => i.Kind == "user" && i.Text.Trim().Length > 0 && !i.Text.TrimStart().StartsWith("[", StringComparison.Ordinal)
                && (before == default || i.Time == default || i.Time <= before.AddSeconds(5)))
            .Select(i => i.Text.Trim()).ToList();
        var text = string.Join("\n", said.Skip(Math.Max(0, said.Count - 3)));
        return text.Length > 3000 ? text.Substring(text.Length - 3000) : text;
    }

    private void OnReportTick(object? sender, EventArgs e)
    {
        _reportTimer?.Stop();
        FlushReports();
    }

    /// <summary>Sends the finished jobs' reports as the main chat's next turn, once it is free (EndTurn calls this again).</summary>
    private void FlushReports()
    {
        if (_reports.Count == 0 || _board is null || _turn is not null || _stopped || _setup != Setup.Ready || _sample) return;
        if (Run is { State: AutopilotRun.Paused }) return; // reviewed when the run carries on
        var jobs = _board.Snapshot();
        var done = _reports.Select(n => jobs.FirstOrDefault(j => j.Number == n)).OfType<ChatJob>().Where(j => j.State is JobBoard.Done or JobBoard.Failed || j.OverBudget).ToList();
        _reports.Clear();
        if (done.Count == 0) return;
        var open = jobs.Count(j => j.Active || j.State == JobBoard.Queued);
        Note(done.Count == 1 ? $"Job {done[0].Number} finished and reported back." : $"Jobs {string.Join(", ", done.Select(j => j.Number))} finished and reported back.");
        var report = JobBoard.Report(done, open);
        // An autopilot reviews the reports and carries on instead of telling the user.
        if (Run is { State: AutopilotRun.Running } run && report.LastIndexOf("Tell the user", StringComparison.Ordinal) is var cut and > 0)
        {
            report = report.Substring(0, cut) + Autopilot.Review(run);
            run.Idle = 0;
        }
        // Reading before the plan: the plan comes once every reading job has reported.
        else if (Run is { State: AutopilotRun.Planning } && report.LastIndexOf("Tell the user", StringComparison.Ordinal) is var at and > 0)
            report = report.Substring(0, at) + Autopilot.PlanReports(open);
        _ = RunTurn(report, [], "");
    }

    private DateTime _watchedAt { get => _s.WatchedAt; set => _s.WatchedAt = value; }

    /// <summary>The longest new jobs wait for a newer version to go in before the work carries on without it.</summary>
    internal static TimeSpan UpdateHoldMax => JobPause.UpdateHoldMax;

    /// <summary>
    /// A newer Sketch ProMax waits to go in while jobs work. It never cuts a job off any more (bug 169, 30 Dec 2026: eight
    /// versions went in that day, and every one paused all the jobs mid-work, so the owner saw jobs "stopping although
    /// nothing is stopping them"): the jobs at work carry on, only jobs waiting to start wait for it (ChatSession.UpdateHold,
    /// PumpJobs), and it goes in at the first moment no job is at work (ChatPane.IsBusy). After
    /// <see cref="JobPause.UpdateHoldMax"/> the waiting jobs start without it, and it is tried again in an hour. Pause jobs and
    /// update now (the update window) still pauses them at once, because the user asks for it. Every 30 s while jobs work;
    /// an Autopilot run has its own.
    /// </summary>
    private void UpdateTick(JobBoard board)
    {
        if (Run is not null || _sample || !Update.Updater.CanSwitchLive) return;
        var now = DateTime.UtcNow;
        string? staged;
        try { staged = Update.Updater.Staged; }
        catch (Exception) { staged = null; }
        if (_s.UpdateHold.Length > 0)
        {
            var release = JobPause.UpdateHoldEnds(staged, _s.UpdateHeldSince, now);
            // Waited a few minutes for the jobs at work: they pause at the end of their current step by themselves, the
            // update goes in, and they carry on from there (bug 182: nobody has to hunt for a free moment).
            if (release == JobPause.HoldGoes.Wait && JobPause.UpdatePausesNow(JobPause.On, _runs.Count, _s.UpdateHeldSince, now, JobPause.UpdateAskedAt))
            {
                Tools.ActivityLog.Note("update_pauses_jobs", $"{_s.UpdateHold}: waited {(int)(now - _s.UpdateHeldSince).TotalMinutes} min for {_runs.Count} job(s); they pause at their next step end");
                Note($"Sketch ProMax {_s.UpdateHold} goes in now: the jobs pause as each finishes its current step in Revit and carry on by themselves right after. Nothing is lost.");
                _s.UpdateHold = "";
                _s.UpdateHeldSince = default;
                PauseAll(JobPause.ForUpdate);
                return;
            }
            if (release == JobPause.HoldGoes.Wait) return;
            if (release == JobPause.HoldGoes.GaveUp)
            {
                Note($"Sketch ProMax {_s.UpdateHold} waited {UpdateHoldMax.TotalMinutes:0} minutes for the jobs to finish their work, so the jobs waiting to start begin now without it; it is tried again in an hour.");
                _updateRetryAt = now.AddHours(1);
            }
            Tools.ActivityLog.Note("update_waits", $"{_s.UpdateHold}: {(release == JobPause.HoldGoes.GaveUp ? "gave up after " + UpdateHoldMax.TotalMinutes.ToString("0") + " min" : "no longer waiting")}");
            _s.UpdateHold = "";
            _s.UpdateHeldSince = default;
            JobsChanged();
            PumpJobs();
            return;
        }
        if (now < _updateRetryAt || JobPause.On || staged is not { } ready || _runs.Count == 0 && board.OpenCount == 0) return;
        _s.UpdateHold = ready;
        _s.UpdateHeldSince = now;
        Tools.ActivityLog.Note("update_waits", $"{ready}: waits for {_runs.Count} job(s) at work; nothing is paused");
        Note($"Sketch ProMax {ready} is ready. It goes in once no job is at work, or in {JobPause.UpdatePauseAfter.TotalMinutes:0} minutes: then the jobs " +
             "pause as each finishes its current step and carry on by themselves right after. Nothing is lost.");
        Save();
    }

    /// <summary>Every minute: a chat holding its waiting jobs for an update while none works (no 30 s job clock) checks it too.</summary>
    private void UpdateHoldCheckAll()
    {
        if (_stopped || _sample) return;
        foreach (var s in Sessions.ToList())
            In(s, () =>
            {
                if (_s.UpdateHold.Length > 0 && _board is { } board) UpdateTick(board);
            });
    }


    private static DateTime _heldSaid;

    /// <summary>
    /// The bridge: Revit takes no work from the jobs (BridgeServer.WaitWhileHeldAsync). The shown chat says once (again
    /// after 10 minutes at most) what holds Revit and how to free it; the jobs wait and carry on by themselves. Any thread.
    /// </summary>
    public static void RevitHeld(string line)
    {
        if (_instance is not { } pane || line.Length == 0) return;
        pane.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (DateTime.UtcNow - _heldSaid < TimeSpan.FromMinutes(10)) return;
            _heldSaid = DateTime.UtcNow;
            pane.Note(line);
            pane.ShowStatus(line);
            pane.Save();
        }));
    }

    /// <summary>
    /// Every 30 s while jobs run (JobWatch): a job that wrote its report but never ended is finished with it, and one with
    /// no step for 20 minutes is stopped and reported, so the coordinator hands its work out again and nothing waits on it.
    /// </summary>
    private void WatchJobs()
    {
        _watchedAt = DateTime.UtcNow;
        if (_board is not { } board) return;
        UpdateTick(board);
        ShareWithFreeWorkers(board);
        foreach (var run in _runs.Values.ToList())
        {
            var now = DateTime.UtcNow;
            var verdict = JobWatch.Judge(run.Job, now);
            if (verdict == JobWatch.Fine) continue;
            EndRun(run, kill: true);
            if (verdict == JobWatch.Finished)
            {
                var report = run.Job.Items.Last(i => i.Kind == "assistant").Text.Trim();
                board.AddNote(run.Job, JobWatch.FinishedNote, now);
                board.RunEnded(run.Job, true, report, now);
            }
            else
            {
                var why = JobWatch.StuckReport(run.Job);
                board.RunEnded(run.Job, false, why, now);
                board.AddItem(run.Job, new ChatItem { Kind = "error", Text = $"No progress for {JobWatch.Stuck.TotalMinutes:0} minutes, so it was stopped." }, now);
            }
            Tools.ActivityLog.Note("job_watch", $"job {run.Job.Number} {verdict}");
            Report(run.Job);
        }
    }

    // ---- Jobs nothing works on (bug 189) ---------------------------------------------------------------------------

    /// <summary>Every 30 s, off Revit's thread: wakes <see cref="JobLifeCheck"/> on the pane's dispatcher.</summary>
    private System.Threading.Timer? _lifeTimer;

    private void StartJobLife()
    {
        if (_sample || _lifeTimer is not null) return;
        _lifeTimer = new System.Threading.Timer(_ =>
        {
            try { Dispatcher.BeginInvoke(new Action(JobLifeCheck)); }
            catch (Exception) { /* the pane is gone */ }
        }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    private void StopJobLife()
    {
        _lifeTimer?.Dispose();
        _lifeTimer = null;
    }

    /// <summary>
    /// In every chat this window holds: a job marked as at work with no run here, or whose AI process has ended, is carried
    /// on from where it was (or, after JobLife.MaxRevives tries in an hour, its place is freed), so the jobs waiting
    /// behind it start. Logged as job_revived / job_freed.
    /// </summary>
    private void JobLifeCheck()
    {
        if (_sample || _stopped || _handedOver) return;
        try
        {
            foreach (var s in Sessions.ToList())
                In(s, () =>
                {
                    if (_board is not { } board || JobPause.On) return;
                    var now = DateTime.UtcNow;
                    var active = board.Snapshot().Where(j => j.Active && !j.Paused).ToList();
                    if (active.Count == 0) { _s.DeadSince.Clear(); return; }
                    if (!HoldsChat()) return; // the window that holds the chat runs its jobs (bug 166)
                    var changed = false;
                    foreach (var job in active)
                    {
                        var run = _runs.Values.FirstOrDefault(r => r.Job.Number == job.Number);
                        var alive = run?.Engine.IsAlive ?? false;
                        if (run is null || alive) _s.DeadSince.Remove(job.Number);
                        else if (!_s.DeadSince.ContainsKey(job.Number)) _s.DeadSince[job.Number] = now;
                        var verdict = JobLife.Verdict(job, run is not null, alive, _s.DeadSince.TryGetValue(job.Number, out var since) ? since : null, now);
                        if (verdict == JobLife.Fine) continue;
                        _s.DeadSince.Remove(job.Number);
                        if (run is not null) EndRun(run, kill: true);
                        if (!_s.Revived.TryGetValue(job.Number, out var tries)) _s.Revived[job.Number] = tries = [];
                        if (JobLife.GiveUp(tries, now))
                        {
                            if (board.Find(job.Number) is { } mine)
                            {
                                board.RunEnded(mine, false, JobLife.GaveUpReport(verdict), now);
                                Report(mine);
                            }
                            Tools.ActivityLog.Note("job_freed", $"job {job.Number}: {JobLife.Why(verdict)}; place freed after {JobLife.MaxRevives} tries");
                        }
                        else
                        {
                            tries.Add(now);
                            if (board.CutOff(job.Number, now, JobLife.Why(verdict))) board.Message(job.Number, JobPause.CutOffCarryOn, now);
                            Tools.ActivityLog.Note("job_revived", $"job {job.Number}: {JobLife.Why(verdict)}; carried on from where it was");
                        }
                        changed = true;
                    }
                    if (changed) { JobsChanged(); Save(); }
                });
        }
        catch (Exception) { /* tried again in 30 s */ }
    }

    private HashSet<int> _shareOffered => _s.ShareOffered;

    /// <summary>
    /// A worker is free while a running job has steps it hasn't started (FreeWorkers): the coordinator is told to hand
    /// some to the free worker, once per job. Not while the coordinator is answering, nor in a paused or planning run.
    /// </summary>
    private void ShareWithFreeWorkers(JobBoard board)
    {
        if (_turn is not null || _reports.Count > 0 || _stopped || _sample || !IsCoordinator) return;
        if (Run is { State: not AutopilotRun.Running and not AutopilotRun.Done and not AutopilotRun.Stopped }) return;
        var jobs = board.Snapshot();
        if (FreeWorkers.ToShare(jobs, ChatJobs.Limit, _shareOffered) is not { } job) return;
        _shareOffered.Add(job.Number);
        _ = RunTurn(FreeWorkers.Nudge(job, FreeWorkers.Free(jobs, ChatJobs.Limit)), [], "", quiet: true);
    }

    // ---- Cards ------------------------------------------------------------------------------------------------------

    /// <summary>The element for a "pjob" item: the job's card, drawn from the board.</summary>
    private UIElement ParallelJobCardFor(ChatItem item)
    {
        int.TryParse(item.Name, out var number);
        var card = new ParallelJobCard(number);
        card.StopPressed += n => StopJob(n, ByStop);
        card.TakeOverPressed += TakeOverJob;
        card.HandBackPressed += HandBackJob;
        card.Opened += OpenJobView;
        _jobCards[number] = card;
        if (_board?.Snapshot().FirstOrDefault(j => j.Number == number) is { } job) card.Render(job, DateTime.UtcNow, ChatJobs.Limit);
        return card;
    }

    /// <summary>
    /// A new job gets its card in the chat (where it was started), and every card shows its job as it is now. Only open
    /// jobs get one: a finished job's card that a long chat let go of doesn't come back at the end.
    /// </summary>
    private void ShowJobCards()
    {
        if (_board is null) return;
        var jobs = _board.Snapshot();
        // A new job's card goes in the conversation also while its chat is in the background (drawn when opened).
        foreach (var job in jobs.Where(j => j.Active || j.State == JobBoard.Queued))
            if (!_conv.Items.Any(i => i.Kind == "pjob" && i.Name == job.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                Add(new ChatItem { Kind = "pjob", Name = job.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), Text = job.Title });
        if (Hidden) return;
        var limit = ChatJobs.Limit;
        foreach (var job in jobs)
            if (_jobCards.TryGetValue(job.Number, out var card)) card.Render(job, DateTime.UtcNow, limit);
        ShowSwitcher();
        ShowJobBar();
    }

    private void ShowJobCard(int number)
    {
        if (Hidden) return;
        if (_board is null) return;
        if (_jobCards.TryGetValue(number, out var card) && _board.Snapshot().FirstOrDefault(j => j.Number == number) is { } job)
            card.Render(job, DateTime.UtcNow, ChatJobs.Limit);
        if (_viewJob == number) ShowJobBar();
    }

    /// <summary>While jobs run, their cards' clocks move.</summary>
    private void StartJobClock()
    {
        _jobClock ??= SessionTimer(TimeSpan.FromSeconds(1), () => OnJobClock(null, EventArgs.Empty));
        _jobClock.Start();
    }

    private void OnJobClock(object? sender, EventArgs e)
    {
        if (_runs.Count == 0) { _jobClock?.Stop(); return; }
        if (DateTime.UtcNow - _watchedAt > TimeSpan.FromSeconds(30)) WatchJobs();
        foreach (var run in _runs.Values) ShowJobCard(run.Job.Number);
        ShowSwitcher();
    }

    /// <summary>
    /// Stop on a card or in the job's view (<paramref name="why"/>: "you pressed Stop"), or an autopilot run ending. Only the
    /// user's own Stop ends a job's work for good; what stopped it is said on its card (bug 169).
    /// </summary>
    private void StopJob(int number, string why)
    {
        if (_board?.Stop(number, DateTime.UtcNow, why) is null) return;
        Tools.ActivityLog.Note("job_stopped", $"job {number}: {why}");
        if (_board.Find(number) is { } mine) TakeoverEnded(mine);
        if (_runs.Values.FirstOrDefault(r => r.Job.Number == number) is { } run) EndRun(run, kill: true);
        if (_board.Find(number) is { } stopped)
        {
            // A stopped check: the job it checked is reported without it. A stopped routine run: its history says so.
            if (stopped.ReviewOf > 0 && _board.ReviewEnded(stopped, DateTime.UtcNow) is { } checkedJob) Report(checkedJob);
            // A stopped goal reviewer: its round is judged without it (it counts as not able to tell).
            if (stopped.GoalCheck > 0) GoalCheckEnded(stopped);
            RoutineEnded(stopped);
        }
        ShowJobCard(number);
        RefreshJobView();
        ShowSwitcher();
        Status($"Job {number} stopped. A change it had already started in Revit finishes on its own.", spin: false);
        SaveSoon();
    }

    /// <summary>What a job stopped with its Stop button says on its card.</summary>
    internal const string ByStop = "you pressed Stop";

    // ---- The job view and the switcher ------------------------------------------------------------------------------

    /// <summary>
    /// Builds the switcher (Coordinator and one button per job, with its state) and the job's bar (Back to coordinator, the
    /// job's name and state, Stop), docked over the conversation, and the job view's own scrolling list in the centre.
    /// </summary>
    private UIElement BuildJobView()
    {
        var top = new StackPanel { Margin = new Thickness(ChatUi.S3, 0, ChatUi.S3, ChatUi.S1) };
        KeyboardNavigation.SetTabNavigation(top, KeyboardNavigationMode.Local);

        // The switcher: one row of pills that wraps.
        _switchList.Margin = new Thickness(0);
        AutomationProperties.SetName(_switchList, "Chats of this chat: the coordinator and its jobs");
        _switcher.Child = _switchList;
        _switcher.Padding = new Thickness(0, 0, 0, ChatUi.S1);
        top.Children.Add(_switcher);
        _switcherHome = top; // the large window moves it into its jobs column (ShowBig)

        // The job's bar: Back to coordinator, the job's name and state, Stop.
        var bar = new DockPanel();
        _jobBack = new Button { Content = ChatUiRow(ChatUi.Icon(ChatUi.Paths.Back, 14), "Back to coordinator"), Margin = new Thickness(0, 0, ChatUi.S2, 0), VerticalAlignment = VerticalAlignment.Center };
        _jobBack.SetResourceReference(StyleProperty, "SpmChatPill");
        _jobBack.ToolTip = "Back to the main chat that hands out the jobs (Esc). The job keeps working.";
        AutomationProperties.SetName(_jobBack, "Back to coordinator");
        AutomationProperties.SetHelpText(_jobBack, (string)_jobBack.ToolTip);
        _jobBack.Click += (_, _) => ShowCoordinator(focus: true);
        DockPanel.SetDock(_jobBack, Dock.Left);
        bar.Children.Add(_jobBack);
        _jobStop = new Button { Content = "Stop job", MinWidth = 64, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(ChatUi.S2, 0, 0, 0) };
        _jobStop.SetResourceReference(StyleProperty, "SpmChatDanger");
        _jobStop.ToolTip = "Stops this job. A change it already started in Revit finishes on its own; send it a message later to carry on.";
        AutomationProperties.SetHelpText(_jobStop, (string)_jobStop.ToolTip);
        _jobStop.Click += (_, _) => { if (_viewJob is { } n) StopJob(n, ByStop); };
        DockPanel.SetDock(_jobStop, Dock.Right);
        bar.Children.Add(_jobStop);
        // Take over / Hand back (ChatPane.Takeover): the same as on the job's card.
        _jobTake = new Button { Content = ParallelJobCard.TakeOverText, MinWidth = 64, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(ChatUi.S2, 0, 0, 0) };
        _jobTake.SetResourceReference(StyleProperty, "SpmChatPill");
        _jobTake.Click += (_, _) =>
        {
            if (_viewJob is not { } n || _board?.Find(n) is not { } shown) return;
            if (JobBoard.TakenOver(shown) || JobPause.IsHeld(shown.Key)) HandBackJob(n);
            else TakeOverJob(n);
        };
        DockPanel.SetDock(_jobTake, Dock.Right);
        bar.Children.Add(_jobTake);
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Brand.Fg(_jobBarTitle, Brand.K.Text);
        names.Children.Add(_jobBarTitle);
        AutomationProperties.SetLiveSetting(_jobBarState, AutomationLiveSetting.Polite);
        names.Children.Add(_jobBarState);
        bar.Children.Add(names);
        var card = new Border { Child = bar, Padding = new Thickness(ChatUi.S2), CornerRadius = new CornerRadius(ChatUi.RadiusSmall), BorderThickness = new Thickness(1) };
        card.SetResourceReference(Border.BackgroundProperty, Brand.K.AccentSoft);
        card.SetResourceReference(Border.BorderBrushProperty, Brand.K.BorderSubtle);
        _jobBar.Child = card;
        top.Children.Add(_jobBar);

        // The job's conversation scrolls on its own, in the conversation's place.
        _jobMessages.Margin = new Thickness(ChatUi.S4, 0, ChatUi.S4, ChatUi.S8);
        _jobScroll = new ScrollViewer
        {
            Content = _jobMessages, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = true, IsTabStop = true, Visibility = Visibility.Collapsed,
        };
        _jobScroll.SetResourceReference(FocusVisualStyleProperty, "SpmChatFocus");
        AutomationProperties.SetHelpText(_jobScroll, "Arrow keys and Page Up/Down scroll. Escape goes back to the coordinator.");
        return top;
    }

    private static StackPanel ChatUiRow(UIElement icon, string text)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        if (icon is FrameworkElement f) f.Margin = new Thickness(0, 0, ChatUi.S1, 0);
        row.Children.Add(icon);
        row.Children.Add(new TextBlock { Text = text, FontSize = ChatUi.SmallSize, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    /// <summary>The colour of a job's state, as its card shows it.</summary>
    private static string StateColor(ChatJob job) => job.State switch
    {
        JobBoard.Done => Brand.K.SuccessText,
        JobBoard.Failed => Brand.K.DangerText,
        JobBoard.Waiting => Brand.K.WarningText,
        JobBoard.Running => Brand.K.Text,
        _ => Brand.K.Muted,
    };

    /// <summary>
    /// The switcher shows while the chat has jobs: Coordinator first, then each job with its state; the one shown is
    /// marked. Rebuilt only when something on it changed, so the keyboard stays where it was.
    /// </summary>
    private void ShowSwitcher()
    {
        if (Hidden) return;
        var jobs = _board?.Snapshot() ?? [];
        if (_viewJob is { } shownJob && jobs.All(j => j.Number != shownJob)) ShowCoordinator(focus: false);
        // The side pane lists only the open jobs; the large window's column lists the finished ones too, under them.
        var (listed, open) = JobBoard.ForSwitcher(jobs, _jobsSide, _viewJob);
        _switcher.Visibility = listed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowSideEmpty(jobs.Count);
        ShowCrew(jobs);
        var key = (_viewJob?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "c") + "|" + string.Join("|", listed.Select(j => j.Number + j.Title + JobBoard.StateLabel(j) + j.Ahead + CrewWorker(j)));
        if (key == _switchShown) return;
        _switchShown = key;
        var focused = _switchList.Children.OfType<Button>().FirstOrDefault(b => b.IsKeyboardFocused) is { } had ? AutomationProperties.GetAutomationId(had) : null;
        _switchList.Children.Clear();
        if (listed.Count == 0) return;
        Button Pill(string id, UIElement content, string name, string help, bool selected, Action click)
        {
            var b = new Button { Content = content, Margin = new Thickness(0, 0, ChatUi.S1, ChatUi.S1), Padding = new Thickness(ChatUi.S2, 2, ChatUi.S2, 2), ToolTip = help };
            // In the large window's jobs column: one full-width row each.
            if (_jobsSide)
            {
                b.Width = SideWidth - 2 * ChatUi.S3 - ChatUi.S1;
                b.HorizontalContentAlignment = HorizontalAlignment.Left;
                b.Padding = new Thickness(ChatUi.S2, ChatUi.S1, ChatUi.S2, ChatUi.S1);
            }
            b.SetResourceReference(StyleProperty, "SpmChatPill");
            b.SetResourceReference(BackgroundProperty, selected ? Brand.K.AccentSoft : Brand.K.Raised);
            AutomationProperties.SetAutomationId(b, id);
            AutomationProperties.SetName(b, name + (selected ? ", shown" : ""));
            AutomationProperties.SetHelpText(b, help);
            b.Click += (_, _) => click();
            _switchList.Children.Add(b);
            return b;
        }
        var coordinator = new TextBlock { Text = CrewShown ? CrewStrip.Names.Coordinator + " · Coordinator" : "Coordinator", FontSize = ChatUi.SmallSize, FontWeight = _viewJob is null ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center };
        Brand.Fg(coordinator, Brand.K.Text);
        Pill("switch-coordinator", coordinator, "Coordinator", "The main chat: it hands out the jobs and hears back from them.", _viewJob is null, () => ShowCoordinator(focus: true));
        for (var i = 0; i < listed.Count; i++)
        {
            var job = listed[i];
            if (i == open && _jobsSide)
            {
                var finished = Brand.Text("Finished", Brand.K.Muted, ChatUi.SmallSize);
                finished.Width = SideWidth - 2 * ChatUi.S3 - ChatUi.S1;
                finished.Margin = new Thickness(ChatUi.S1, ChatUi.S2, 0, ChatUi.S1);
                _switchList.Children.Add(finished);
            }
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var dot = ChatUi.Glyph(job.State switch { JobBoard.Done => ChatUi.GlyphCheck, JobBoard.Failed => ChatUi.GlyphError, JobBoard.Stopped => ChatUi.GlyphStop, _ => "●" }, StateColor(job), 10);
            dot.Margin = new Thickness(0, 0, ChatUi.S1, 0);
            if (!job.Active && job.State != JobBoard.Done && job.State != JobBoard.Failed && job.State != JobBoard.Stopped) dot.Text = "○";
            row.Children.Add(dot);
            var worker = CrewWorker(job) is { } who ? who + " · " : "";
            var title = new TextBlock { Text = $"{worker}Job {job.Number} · {JobBoard.OneLine(job.Title, _jobsSide ? 60 : 24)}", FontSize = ChatUi.SmallSize, VerticalAlignment = VerticalAlignment.Center, FontWeight = _viewJob == job.Number ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis };
            Brand.Fg(title, Brand.K.Text);
            row.Children.Add(title);
            var state = JobBoard.StateLabel(job);
            UIElement content = row;
            if (_jobsSide)
            {
                // The column has room for the state under the title.
                var lines = new StackPanel();
                lines.Children.Add(row);
                var said = Brand.Text(state, StateColor(job), ChatUi.SmallSize);
                said.Margin = new Thickness(14, 1, 0, 0);
                said.TextTrimming = TextTrimming.CharacterEllipsis;
                said.TextWrapping = TextWrapping.NoWrap;
                lines.Children.Add(said);
                content = lines;
            }
            var number = job.Number;
            Pill("switch-job-" + number, content, $"Job {number}: {job.Title}, {state}", $"Job {number}, {state.ToLowerInvariant()}. Opens its own chat: everything it did, and what you send goes to it.",
                _viewJob == number, () => OpenJobView(number));
        }
        if (focused is not null && _switchList.Children.OfType<Button>().FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == focused) is { } again) again.Focus();
    }

    /// <summary>Shows job <paramref name="number"/>'s own chat in the conversation's place; the message box talks to it.</summary>
    private void OpenJobView(int number)
    {
        if (_board?.Find(number) is null || _jobScroll is null) return;
        if (_questionsShown) HideQuestions(focus: false);
        CloseDrawer();
        if (_viewJob != number)
        {
            LeaveJobItems();
            _viewJob = number;
        }
        RefreshJobView(rebuild: true);
        _scroll.Visibility = Visibility.Collapsed;
        _jump.Visibility = Visibility.Collapsed;
        _jobScroll.Visibility = Visibility.Visible;
        AutomationProperties.SetName(_jobScroll, $"Job {number}'s conversation");
        _hint.Text = $"Message job {number}…";
        AutomationProperties.SetName(_input, $"Message to job {number}");
        AutomationProperties.SetHelpText(_input, $"What you type goes to job {number}. Enter sends, Shift+Enter starts a new line, Escape goes back to the coordinator.");
        ShowSwitcher();
        ShowJobBar();
        ShowStatus();
        Status(IsCoordinator ? $"You're in job {number}. What you send goes to this job; Back to coordinator (or Esc) returns."
            : $"You're in job {number}. This is a simple chat now, so its jobs don't run; switch it to With coordinator to carry on with this job.", spin: false);
        _jobScroll.ScrollToEnd();
        _input.Focus();
    }

    /// <summary>Back to the main chat (the coordinator) from a job's view.</summary>
    private void ShowCoordinator(bool focus)
    {
        if (_viewJob is null) return;
        LeaveJobItems();
        _viewJob = null;
        if (_jobScroll is not null) _jobScroll.Visibility = Visibility.Collapsed;
        _scroll.Visibility = Visibility.Visible;
        _jobBar.Visibility = Visibility.Collapsed;
        _hint.Text = ChatStyles.ComposerHint;
        AutomationProperties.SetName(_input, "Message to Sketch ProMax");
        AutomationProperties.SetHelpText(_input, "Type your question or request here. Enter sends, Shift+Enter starts a new line, Escape stops the answer. Paste a picture or a file to attach it.");
        ShowSwitcher();
        ShowStatus();
        UpdateJump();
        ScrollToEnd(force: true, instant: true);
        if (focus) _input.Focus();
    }

    /// <summary>The job view's drawn items are let go (their rows and text views).</summary>
    private void LeaveJobItems()
    {
        foreach (var item in _jobDrawn)
        {
            _rows.Remove(item);
            _views.Remove(item);
        }
        _jobDrawn.Clear();
        _jobMessages.Children.Clear();
    }

    /// <summary>Draws what the shown job added since (or all of it, when items were let go at the start or it is new).</summary>
    private void RefreshJobView(bool rebuild = false)
    {
        if (_viewJob is not { } number || _board is null || _jobScroll is null) return;
        var items = _board.ItemsOf(number);
        var appendable = !rebuild && _jobDrawn.Count <= items.Count && (_jobDrawn.Count == 0 || ReferenceEquals(items[0], _jobDrawn[0]))
            && (_jobDrawn.Count == 0 || ReferenceEquals(items[_jobDrawn.Count - 1], _jobDrawn[^1]));
        if (!appendable || _jobDrawn.Count == 0) LeaveJobItems(); // also clears "Nothing here yet."
        var atEnd = _jobScroll.VerticalOffset >= _jobScroll.ScrollableHeight - 8;
        for (var k = _jobDrawn.Count; k < items.Count; k++)
        {
            var element = BuildJobItem(items, k);
            _jobMessages.Children.Add(element);
            _jobDrawn.Add(items[k]);
            if (appendable && _jobDrawn.Count > 1) ChatUi.Arrive(element, ChatUi.S2);
        }
        // A message on its way that has since arrived (or was kept for after): its line says so, without the buttons.
        foreach (var (item, text, actions) in _asideLines)
            if (text.Text != item.Text)
            {
                text.Text = item.Text;
                actions.Visibility = Visibility.Collapsed;
            }
        if (items.Count == 0 && _jobMessages.Children.Count == 0)
            _jobMessages.Children.Add(NoteLine(new ChatItem { Kind = "note", Text = "Nothing here yet." }));
        ShowJobBar();
        if (atEnd || rebuild) Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => _jobScroll.ScrollToEnd()));
    }

    /// <summary>One item of a job's conversation, drawn like the main chat's.</summary>
    private UIElement BuildJobItem(List<ChatItem> items, int index)
    {
        var item = items[index];
        var first = index == 0 || items[index - 1].Kind is not ("assistant" or "tool" or "file");
        return item.Kind switch
        {
            "user" => UserMessage(item),
            "assistant" => AssistantMessage(item, first),
            "tool" => ToolCard(item, first),
            "file" => FileCard(item),
            "error" => ErrorBox(item),
            "note" when item.Name.StartsWith(JobBoard.AsidePrefix, StringComparison.Ordinal) => AsideLine(item),
            _ => NoteLine(item),
        };
    }

    /// <summary>
    /// A message on its way to a busy job: the line says how it will be taken, with Apply now and After this job while
    /// it hasn't arrived (the worker's own call otherwise).
    /// </summary>
    private readonly List<(ChatItem Item, TextBlock Text, WrapPanel Actions)> _asideLines = [];

    private UIElement AsideLine(ChatItem item)
    {
        var panel = new StackPanel();
        var line = (DockPanel)NoteLine(item);
        panel.Children.Add(line);
        if (item.Text != JobBoard.AsideWaits || _viewJob is not { } number || line.Children.OfType<TextBlock>().LastOrDefault() is not { } said) return panel;
        var id = item.Name.Substring(JobBoard.AsidePrefix.Length);
        var actions = new WrapPanel { Margin = new Thickness(ChatUi.S4, ChatUi.S1, 0, 0) };
        _asideLines.RemoveAll(a => !a.Actions.IsVisible && a.Actions.Visibility == Visibility.Collapsed);
        _asideLines.Add((item, said, actions));
        void Pick(bool now)
        {
            if (_board?.SetAside(number, id, now, DateTime.UtcNow) != true)
            {
                Status("It already has this message.", spin: false);
                return;
            }
            actions.Visibility = Visibility.Collapsed;
            said.Text = item.Text;
            Status(now ? "It applies this with its next step." : "Kept for after its current work.", spin: false);
            JobsChanged();
        }
        var apply = ChatUi.Ghost(ChatUi.GlyphRight, "Apply now", "Apply now", "It changes the work in hand: the job fixes what it affects with its next step.");
        apply.Click += (_, _) => Pick(true);
        var after = ChatUi.Ghost(ChatUi.GlyphDown, "After this job", "After this job", "New work: the job does it once its current work is finished.");
        after.Margin = new Thickness(ChatUi.S2, 0, 0, 0);
        after.Click += (_, _) => Pick(false);
        actions.Children.Add(apply);
        actions.Children.Add(after);
        panel.Children.Add(actions);
        return panel;
    }

    /// <summary>The job's bar: its number, title and state (what it does now), and Stop while it is open.</summary>
    private void ShowJobBar()
    {
        if (_viewJob is not { } number || _board?.Snapshot().FirstOrDefault(j => j.Number == number) is not { } job)
        {
            _jobBar.Visibility = Visibility.Collapsed;
            return;
        }
        _jobBar.Visibility = Visibility.Visible;
        var title = $"Job {job.Number} · {job.Title}";
        if (_jobBarTitle.Text != title) _jobBarTitle.Text = title;
        _jobBarTitle.ToolTip = job.Title;
        var state = JobBoard.StateLabel(job);
        var line = job.State switch
        {
            JobBoard.Running or JobBoard.Waiting when JobPause.IsHeld(job.Key) => state + ". " + ParallelJobCard.HandingOverLine,
            JobBoard.Running when job.Now.Length > 0 => state + ". Now: " + job.Now,
            JobBoard.Waiting => state + ": its change waits for Revit to finish another job's change.",
            JobBoard.Queued => state + $" (up to {ChatJobs.Limit} jobs run at once).",
            JobBoard.Stopped when JobBoard.TakenOver(job) => state + ". " + ParallelJobCard.TakenOverLine + " Notes you type here go with it.",
            JobBoard.Stopped => state + ". " + JobBoard.StoppedLine(job),
            JobBoard.Done or JobBoard.Failed => state + ". Send it a message to carry on.",
            _ => state,
        };
        if (job.Model.Length > 0) line += $" Runs on {ParallelJobCard.RunsOn(job)}.";
        if (_jobBarState.Text != line) _jobBarState.Text = line;
        Brand.Fg(_jobBarState, StateColor(job) == Brand.K.Text ? Brand.K.Muted : StateColor(job));
        AutomationProperties.SetName(_jobBar, $"Job {job.Number}: {job.Title}, {state}");
        if (_jobStop is not null)
        {
            _jobStop.Visibility = job.Active || job.State == JobBoard.Queued ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(_jobStop, $"Stop job {job.Number}");
        }
        if (_jobTake is not null)
        {
            var mine = JobBoard.TakenOver(job) || JobPause.IsHeld(job.Key);
            _jobTake.Visibility = mine || JobBoard.CanTakeOver(job) ? Visibility.Visible : Visibility.Collapsed;
            _jobTake.Content = mine ? ParallelJobCard.HandBackText : ParallelJobCard.TakeOverText;
            _jobTake.SetResourceReference(StyleProperty, mine ? "SpmChatPrimary" : "SpmChatPill");
            var tip = mine
                ? "Gives the job back: it first reads what you changed by hand in Revit, keeps it, and carries on with what is left."
                : "Pauses only this job, after its current step in Revit, so you can do this part yourself; the other jobs keep working.";
            _jobTake.ToolTip = tip;
            AutomationProperties.SetName(_jobTake, (mine ? "Hand back job " : "Take over job ") + job.Number);
            AutomationProperties.SetHelpText(_jobTake, tip);
        }
    }

    /// <summary>Send in a job's view: the message (and attachments) go to that job, which carries on with them.</summary>
    private void SendToJob(int number)
    {
        if (_board is null) return;
        if (_setup != Setup.Ready)
        {
            ShowSetup();
            Status(_setup == Setup.Checking ? "Still checking the chat setup; try again in a moment." : "Finish the step above first, then send.", spin: false);
            return;
        }
        if (!IsCoordinator)
        {
            Status("This is a simple chat now, so its jobs don't run. Switch it to With coordinator (under the chat's name) to carry on with this job.", spin: false);
            return;
        }
        if (!ClaudeCli.JobsAvailable)
        {
            Status("Jobs need the Sketch ProMax connector as new as the add-in. Run Install.cmd again, then send again.", spin: false);
            return;
        }
        var text = _input.Text.Trim();
        var files = _pending.Select(a => a.Path).ToList();
        if (text.Length == 0 && files.Count == 0)
        {
            Status("Type a message first.", spin: false);
            _input.Focus();
            return;
        }
        var sent = _board.Message(number, text, DateTime.UtcNow, fromUser: true, files);
        if (sent == JobBoard.Delivery.NotFound)
        {
            Status("This job is no longer in the chat.", spin: false);
            return;
        }
        _input.Clear();
        _pending.Clear();
        ShowChips();
        RefreshJobView();
        _jobScroll?.ScrollToEnd();
        JobsChanged();
        Status(sent == JobBoard.Delivery.Soon ? $"Sent to job {number}. It gets it with its next step: a correction is fixed now, new work is done after."
            : sent == JobBoard.Delivery.Reopened ? $"Sent to job {number}. It carries on with it."
            : $"Sent to job {number}. It reads it as soon as it finishes what it is doing now.", spin: false);
    }

    /// <summary>The model a job works on, by its title (its own model, else its chat's).</summary>
    private string JobModelTitle(ChatJob job) => job.RevitModel.Length > 0 ? job.RevitModel : _conv.Title ?? "";

    /// <summary>What changed in the model since this job's last check sent it back (bug 204); "" for a first check or unknown.</summary>
    private string ChangedSinceCheck(ChatJob job)
    {
        if (job.Reviews == 0 || JobModelTitle(job) is not { Length: > 0 } model) return "";
        try { return Revit.ChangeTracker.TakeForTitle(model, "check:" + job.Key) is { } c ? JobReview.ChangedLine(c.Changed, c.Deleted) : ""; }
        catch (Exception) { return ""; }
    }
}
