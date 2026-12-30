using System.Text;
using System.Text.RegularExpressions;

namespace SketchProMax.Chat;

/// <summary>A question an autopilot job asked the user on their phone (AskUser): what it assumes until they answer, and the answer.</summary>
internal sealed class UserQuestion
{
    /// <summary>Its number in this Revit session (Q1, Q2, …): how the phone and the run log name it.</summary>
    public int Id { get; set; }
    /// <summary>The job that asked (its key), or "" for the coordinator.</summary>
    public string JobKey { get; set; } = "";
    /// <summary>Who asked ("Job 7: Existing model").</summary>
    public string Asker { get; set; } = "";
    /// <summary>The project's chat on the phone it goes to (PhoneProjects), "" for the main one.</summary>
    public string Topic { get; set; } = "";
    public string Question { get; set; } = "";
    /// <summary>What the job does if no answer comes in time.</summary>
    public string Assumed { get; set; } = "";
    public DateTime Asked { get; set; }
    /// <summary>When it went to the phone (default: not sent yet).</summary>
    public DateTime Sent { get; set; }
    /// <summary>Its message id on the phone (Iris): the answer names it.</summary>
    public long PhoneId { get; set; }
    /// <summary>
    /// Its own id on Iris: sent again (the site didn't answer in time, the phone was switched on again, Revit started
    /// again), Iris keeps the one already there instead of a second copy. A tab question's is its chat, number and version.
    /// </summary>
    public string Cid { get; set; } = "";
    /// <summary>The user's answer (null: none yet), and when it came.</summary>
    public string? Answer { get; set; }
    public DateTime Answered { get; set; }
    /// <summary>The job got the answer itself (ask_user wait): it isn't sent to it again.</summary>
    public bool Taken { get; set; }
    /// <summary>The answer was passed on to the job or the coordinator.</summary>
    public bool Delivered { get; set; }
    /// <summary>
    /// Its number in a chat's Questions tab (ChatQuestions), 0 when a job asked with ask_user. A tab question goes to the
    /// phone while it is on, with its answers as buttons, and the answer comes back to that tab (21 Nov 2026: the owner
    /// switched the phone on and the coordinator's question never reached it, because only ask_user went there).
    /// </summary>
    public int TabNumber { get; set; }
    /// <summary>A tab question's answers to tap on the phone, and the one suggested (-1 none).</summary>
    public List<string> Options { get; set; } = [];
    public int Recommended { get; set; } = -1;
}

/// <summary>
/// Asking the user on their phone while an autopilot runs (Settings › Chat › Autopilot and Your phone): questions go
/// out after a short wait for others asked meanwhile, each with a one-tap button for the answer assumed if none comes in
/// time; progress updates are as short as can be. The rules here need no network, WPF or Revit (the unit tests compile
/// this file); Phone.PhoneLink sends and reads, AskUser runs it.
/// </summary>
internal static class AskRules
{
    /// <summary>
    /// Added to the user's own message while questions are open (bug 167): on 30 Dec the user wrote "carry on without waiting
    /// for my answers ... leave REV and DRAWING NUMBER-LOD as they are", the four questions that message settled stayed open,
    /// went to the phone again after an update, and the user answered them all again. The coordinator closes what the message
    /// answers or overrides. "" when none is open, or when the message is itself the answer to one ("Answered Q2: ...").
    /// </summary>
    public static string OpenQuestionsNote(string text, IEnumerable<UserAsk> open)
    {
        var list = open.Where(q => q.Open).OrderBy(q => q.Number).ToList();
        var t = (text ?? "").TrimStart();
        if (list.Count == 0 || t.StartsWith("Answered Q", StringComparison.OrdinalIgnoreCase)) return "";
        var lines = string.Join("\n", list.Select(q => $"Q{q.Number}: {OneLine(q.Text, 200)}"));
        return "\n\n[Sketch ProMax, not typed by the user: these questions are still open in the Questions tab:\n" + lines +
               "\nWhere this message answers, overrides or makes one moot, act on that and close it (chat_questions action=close " +
               "number=N), telling the job that asked, so it is never shown or asked again. Leave the others open.]";
    }

    private static string OneLine(string text, int max)
    {
        var t = System.Text.RegularExpressions.Regex.Replace(text ?? "", @"\s+", " ").Trim();
        return t.Length > max ? t.Substring(0, max) + "…" : t;
    }

    /// <summary>A question waits this long for others to go out with it.</summary>
    public static readonly TimeSpan Gather = TimeSpan.FromSeconds(30);

    /// <summary>The default wait for an answer before the job carries on with its assumption (Settings: 0 asks nothing).</summary>
    public const int DefaultWaitMinutes = 10;
    public static readonly int[] WaitChoices = [0, 5, 10, 15, 20, 30];

    /// <summary>The longest one ask_user wait call holds (a job calls again to keep waiting).</summary>
    public const int WaitCallSeconds = 45;

    /// <summary>
    /// How often the phone is read: every 30 s while a job may be waiting on an answer (within the wait after its question
    /// went), else every minute (a message started on the phone, Stop/Resume, or an answer coming late): the phone says a
    /// message is taken in "within a minute".
    /// </summary>
    public static TimeSpan ReadEvery(IEnumerable<UserQuestion> open, DateTime nowUtc, int waitMinutes) =>
        open.Any(q => q.Sent != default && nowUtc < q.Sent.AddMinutes(Math.Max(1, waitMinutes))) ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(1);

    /// <summary>After the user wrote from the phone, it is read this often for this long (their next message, or a reply to the chat's answer).</summary>
    public static readonly TimeSpan ChatReadEvery = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ChatFor = TimeSpan.FromMinutes(10);

    /// <summary>The longest chat answer sent back to the phone; the rest is in the chat on the PC.</summary>
    public const int ReplyMax = 1500;

    /// <summary>
    /// The chat's answer to a message written from the phone, as the phone shows it: the answer's text, cut at
    /// <see cref="ReplyMax"/> with a pointer to the chat on the PC; a stop or failure in one line.
    /// </summary>
    public static string PhoneReply(string answer, string outcome)
    {
        var text = Regex.Replace(answer ?? "", @"\n{3,}", "\n\n").Trim();
        if (outcome != "done")
            return text.Length > 0 ? Cut(text) + "\n\n(Stopped before it finished. The rest is in the chat on the PC.)" : "It stopped before it finished. The details are in the chat on the PC.";
        return text.Length > 0 ? Cut(text) : "Done. The details are in the chat on the PC.";

        static string Cut(string t) => t.Length <= ReplyMax ? t : t.Substring(0, ReplyMax - 1).TrimEnd() + "… (the rest is in the chat on the PC)";
    }

    /// <summary>The questions to send now: every one not sent yet, once the oldest has waited <see cref="Gather"/> for others to join.</summary>
    public static List<UserQuestion> Due(IEnumerable<UserQuestion> questions, DateTime now)
    {
        var waiting = questions.Where(q => q.Sent == default && q.Answer is null).OrderBy(q => q.Id).ToList();
        return waiting.Count > 0 && now - waiting.Min(q => q.Asked) >= Gather ? waiting : [];
    }

    /// <summary>How the phone and the PC name the question: a tab question by its number in the Questions tab (Q4), so both say the same.</summary>
    /// <summary>
    /// How long phone answers wait before they go to the coordinator, given how many of the chat's questions are still
    /// unanswered on the phone: none, at once (with the rest of the same read); some, up to a minute for the user to answer
    /// them too. 21 Nov 2026: four answers from one read went one by one, the coordinator answered the first saying "Q94 to
    /// Q96 are still waiting for you", and then asked them again.
    /// </summary>
    public static TimeSpan PhoneDeliverAfter(int stillOnPhone) => stillOnPhone <= 0 ? TimeSpan.Zero : PhoneAnswerGather;

    /// <summary>The longest phone answers wait for the rest of their batch.</summary>
    public static readonly TimeSpan PhoneAnswerGather = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Iris's id for tab question <paramref name="number"/> of chat <paramref name="chatKey"/> as written at
    /// <paramref name="version"/> (asked or written again): the same question sent twice is one message on the phone
    /// (21 Nov 2026: the site didn't answer in time, and Q60 showed twice while Q61 to Q65 never showed).
    /// </summary>
    public static string TabCid(string chatKey, int number, DateTime version)
    {
        uint h = 2166136261;
        foreach (var c in chatKey) h = (h ^ c) * 16777619;
        return $"tab-{h:x8}-{number}-{version.ToUniversalTime().Ticks:x}";
    }

    public static string Label(UserQuestion q) => "Q" + (q.TabNumber > 0 ? q.TabNumber : q.Id);

    /// <summary>The question as the phone shows it: its number, who asks, the question (a tab question: its answers and the one suggested).</summary>
    public static string PhoneText(UserQuestion q)
    {
        var text = q.Asker.Length > 0 ? $"{Label(q)} ({q.Asker}): {q.Question.Trim()}" : $"{Label(q)}: {q.Question.Trim()}";
        if (q.TabNumber > 0 && q.Recommended >= 0 && q.Recommended < q.Options.Count) text += $"\nSuggested: {q.Options[q.Recommended]}";
        return text;
    }

    /// <summary>The buttons the phone shows: a tab question's answers, else the assumed answer.</summary>
    public static List<string> PhoneOptions(UserQuestion q) =>
        q.TabNumber > 0 ? q.Options.Where(o => o.Trim().Length > 0).ToList() : q.Assumed.Trim().Length > 0 ? [q.Assumed.Trim()] : [];

    /// <summary>
    /// "ok", "yes", "fine", "go ahead" typed as the answer: the assumption stands, said in full so the job can't mistake it.
    /// A tab question's answer is kept as written (it has no assumption; the tab picks an option from "2" or "b").
    /// </summary>
    public static string Keep(string answer, UserQuestion q) =>
        q.TabNumber == 0 && Regex.IsMatch(answer.Trim(), @"^(ok(ay)?|yes|yep|fine|agreed|go ahead|correct|good|as assumed|proceed)[.! ]*$", RegexOptions.IgnoreCase)
            ? $"Keep your assumption ({q.Assumed.Trim()})." : answer.Trim();

    // ---- Progress updates ---------------------------------------------------------------------------------------------

    /// <summary>The progress update's interval by default, and the choices (Settings: 0 sends none).</summary>
    public const int DefaultUpdateMinutes = 60;
    public static readonly int[] UpdateChoices = [0, 30, 60, 120, 180];

    /// <summary>True when the next progress update is due.</summary>
    public static bool UpdateDue(DateTime last, DateTime now, int everyMinutes) => everyMinutes > 0 && now - last >= TimeSpan.FromMinutes(everyMinutes);

    /// <summary>
    /// The progress update, short (the user asked, 2026-10-30): how many jobs finished in the interval, how many are left
    /// and how many work now, then one line per worker on what they are doing now; the questions waiting for the user's
    /// answer, when there are some; a pause or what the review team found still open, in one line each.
    /// </summary>
    public static string UpdateBody(AutopilotRun run, IReadOnlyList<ChatJob> jobs, DateTime since, IReadOnlyList<UserQuestion> waiting, DateTime nowUtc,
        Func<int, string>? worker = null)
    {
        var own = jobs.Where(j => j.Number > run.JobsBefore && j.GoalCheck == 0).ToList();
        var done = own.Count(j => j.State == JobBoard.Done && j.Ended >= since);
        var working = own.Count(j => j.Active);
        var queued = own.Count(j => j.State == JobBoard.Queued);
        var sb = new StringBuilder();
        sb.Append(done).Append(done == 1 ? " job" : " jobs").Append(" finished in the last ").Append(Span(nowUtc - since)).Append(". ");
        sb.Append(working + queued).Append(" left: ").Append(working).Append(" working now");
        if (queued > 0) sb.Append(", ").Append(queued).Append(" waiting");
        sb.Append(".\n");
        // What each worker is on now (the user asked, 31 Oct 2026: "I need updates from what the guys are doing").
        foreach (var job in own.Where(j => j.Active).OrderBy(j => j.Number).Take(6))
        {
            var who = worker is not null && job.Worker >= 0 ? worker(job.Worker) : "Job " + job.Number;
            var doing = job.Now.Trim().Length > 0 ? job.Now : job.Title;
            sb.Append("• ").Append(who).Append(": ").Append(Short(doing, 90).TrimEnd('.')).Append('\n');
        }
        if (run.State == AutopilotRun.Paused) sb.Append("Paused: ").Append(Short(run.PauseWhy, 120).TrimEnd('.')).Append(".\n");
        var gaps = run.Gaps.Split('\n').Count(l => l.TrimStart().StartsWith("- ", StringComparison.Ordinal));
        if (gaps > 0) sb.Append("The review team found ").Append(gaps).Append(gaps == 1 ? " item" : " items").Append(" not done yet.\n");
        if (waiting.Count > 0)
        {
            sb.Append("\nWe need your input on:\n");
            foreach (var q in waiting.OrderBy(q => q.Id)) sb.Append(Label(q)).Append(": ").Append(Short(q.Question, 200)).Append('\n');
        }
        return sb.ToString().Trim();
    }

    /// <summary>"hour", "2 hours", "30 min".</summary>
    internal static string Span(TimeSpan span)
    {
        var minutes = Math.Max(1, (int)Math.Round(span.TotalMinutes));
        if (minutes % 60 == 0) return minutes == 60 ? "hour" : minutes / 60 + " hours";
        return minutes + " min";
    }

    /// <summary>What the coordinator gets when the user wrote from the phone (with the phone conversation so far).</summary>
    public static string FromPhone(string text, string coordinator = "", string history = "") =>
        "[The user, from their phone, while the autopilot runs] " + text.Trim() + "\n\nTake this in as the user's message: fit it into the " +
        "work (hand it out, or change what is planned) and carry on. " + PhoneVoice(coordinator) + Conversation(history);

    /// <summary>Lines of the phone conversation kept for the coordinator.</summary>
    public const int PhoneHistoryMax = 16;

    /// <summary>
    /// The phone conversation so far, given with every message from the phone: what was asked and sent there (by you or a
    /// worker, as "Qn (asker)") is yours to explain; never say a question or update didn't come from you.
    /// </summary>
    public static string Conversation(string history) => history.Trim().Length == 0 ? "" :
        "\n\nThe conversation on their phone so far (oldest first; everything \"You\" asked or sent there came from you or your workers, so " +
        "explain it from this, never say it didn't come from you):\n" + history.Trim();

    /// <summary>One line, cut to <paramref name="max"/> characters.</summary>
    public static string Clip(string text, int max) => Short(text, max);

    /// <summary>
    /// How an answer that goes to the phone reads: the coordinator by name, as a friendly colleague texting back (the user
    /// asked, 31 Oct 2026: "I am talking to <coordinator>, so it should be way more friendly"). The name is the user's own, from
    /// Settings › Chat (crew names).
    /// </summary>
    public static string PhoneVoice(string coordinator) =>
        "Your answer is sent to their phone as a chat message" + (coordinator.Length > 0 ? $" from you, {coordinator}" : "") + ": write like a " +
        "friendly colleague texting back. Warm and short (a few sentences), first person, plain words, no headings or tables, at most one " +
        "emoji. Say what you did or are doing and what the workers are on; the autopilot's jobs and workers are yours, never \"another chat\".";

    /// <summary>A message from the phone when no autopilot runs: done as if typed here, answered for the phone.</summary>
    public static string PhoneTurn(string text, string coordinator = "", string history = "") =>
        "[The user wrote this from their phone, away from the PC: do it as if typed here. " + PhoneVoice(coordinator) + "] " + text + Conversation(history);

    /// <summary>What ask_user answers once an answer came.</summary>
    public static string AnswerLine(UserQuestion q) => $"The user answered Q{q.Id} from their phone: \"{q.Answer}\". Go by it (you assumed: {q.Assumed}).";

    /// <summary>What ask_user says once the wait is over without an answer.</summary>
    public static string NoReplyLine(UserQuestion q, int waitMinutes) =>
        $"No reply to Q{q.Id} in {waitMinutes} minutes: carry on with your assumption ({q.Assumed}) and list it under the decisions you made. " +
        "If the user answers later, you'll be told, to put the work right.";

    /// <summary>The message a job (or the coordinator) gets when an answer comes after it stopped waiting.</summary>
    public static string LateLine(UserQuestion q) =>
        $"The user answered your question Q{q.Id} from their phone: \"{q.Answer}\". You went on assuming: {q.Assumed}. If the answer differs, put right " +
        "what you did on the assumption (check the model first), then carry on.";

    private static string Short(string text, int max)
    {
        var line = Regex.Replace(text ?? "", @"\s+", " ").Trim();
        return line.Length <= max ? line : line.Substring(0, max - 1).TrimEnd() + "…";
    }
}
