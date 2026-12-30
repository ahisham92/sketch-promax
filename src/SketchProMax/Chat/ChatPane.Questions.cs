using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SketchProMax.UI;

namespace SketchProMax.Chat;

/// <summary>
/// The Questions tab (Chat.ChatQuestions; the owner, 19 Nov 2026): a pill under the message box, "Questions (3)", opens a
/// view in the conversation's place with nothing but the open questions, numbered. Each has its answers to tap and Other
/// to type; "4 yes" typed in the message box answers too. An answered question leaves the tab. The answers are gathered for
/// a moment and go to the coordinator as one message (with the next step while it works); one the user didn't understand
/// goes back to be written again and stays in the tab.
/// </summary>
internal sealed partial class ChatPane
{
    private readonly StackPanel _questionList = new() { Margin = new Thickness(ChatUi.S3, ChatUi.S2, ChatUi.S3, ChatUi.S4) };
    private readonly TextBlock _questionsLabel = new() { FontSize = ChatUi.SmallSize, VerticalAlignment = VerticalAlignment.Center };
    private ScrollViewer? _questionsScroll;
    private Button? _questionsPill;
    private bool _questionsShown;
    private DateTime _lastAnswer;
    private int _otherOpen;
    private string _questionsDrawn = "";
    private readonly Dictionary<int, string> _drafts = new();
    private DispatcherTimer? _questionsTimer;

    /// <summary>How long answers are gathered before they go to the coordinator together.</summary>
    private static readonly TimeSpan AnswerGather = TimeSpan.FromSeconds(4);

    private Button QuestionsPill()
    {
        var pill = new Button { Content = _questionsLabel, Padding = new Thickness(ChatUi.S1, 0, ChatUi.S1, 0), Margin = new Thickness(0, 0, ChatUi.S2, 0), VerticalAlignment = VerticalAlignment.Center };
        pill.SetResourceReference(StyleProperty, "SpmChatGhost");
        pill.Click += (_, _) =>
        {
            if (_questionsShown) HideQuestions(focus: true);
            else ShowQuestions();
        };
        _questionsPill = pill;
        _questionsTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _questionsTimer.Tick += (_, _) => DeliverAnswers(now: false);
        _questionsTimer.Start();
        ShowQuestionsPill();
        return pill;
    }

    /// <summary>The view in the conversation's place: the heading with Back, then the open questions.</summary>
    private ScrollViewer BuildQuestionsView()
    {
        _questionsScroll = new ScrollViewer
        {
            Content = _questionList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Visibility = Visibility.Collapsed, Focusable = false,
        };
        AutomationProperties.SetName(_questionsScroll, "Questions for you");
        return _questionsScroll;
    }

    /// <summary>
    /// Another Revit window with this chat open (two locals of one central) answered or closed questions since this one read
    /// the chat: they leave this window's Questions tab and phone too, so the user isn't asked twice (bug 167). Never throws.
    /// </summary>
    private void PickUpOtherWindow()
    {
        try
        {
            if (_sample || _conv.File.Length == 0 || _conv.SavedStamp == default || !System.IO.File.Exists(_conv.File)) return;
            if (System.IO.File.GetLastWriteTimeUtc(_conv.File) <= _conv.SavedStamp) return;
            if (ChatStore.Read(_conv.File) is not { } theirs || ChatStore.MergeAnswers(_conv, theirs) == 0) return;
            ShowQuestionsPill();
            if (_questionsShown) RenderQuestions();
            SyncPhoneQuestions();
        }
        catch (Exception) { /* tried again at the next tick */ }
    }

    private void ShowQuestionsPill()
    {
        if (_questionsPill is null) return;
        var open = _board?.Questions.OpenCount ?? 0;
        _questionsLabel.Text = _questionsShown ? "Back to the chat" : open > 0 ? $"Questions ({open})" : "Questions";
        Brand.Fg(_questionsLabel, open > 0 && !_questionsShown ? Brand.K.Link : Brand.K.Muted);
        _questionsLabel.FontWeight = open > 0 && !_questionsShown ? FontWeights.SemiBold : FontWeights.Normal;
        // Always there in a chat With coordinator, so the tab can be found before the first question.
        _questionsPill.Visibility = open > 0 || _questionsShown || IsCoordinator ? Visibility.Visible : Visibility.Collapsed;
        var tip = _questionsShown ? "Back to the conversation." : open > 0
            ? $"{open} question{(open == 1 ? "" : "s")} for you, numbered. Tap an answer, or type it in the box as \"4 yes\"."
            : "No questions are waiting. Questions from the coordinator and the jobs come here.";
        _questionsPill.ToolTip = tip;
        AutomationProperties.SetName(_questionsPill, _questionsLabel.Text);
        AutomationProperties.SetHelpText(_questionsPill, tip);
    }

    private void ShowQuestions()
    {
        if (_questionsScroll is null) return;
        PickUpOtherWindow(); // what the other Revit window answered isn't shown here as open (bug 167)
        if (_viewJob is not null) ShowCoordinator(focus: false);
        CloseDrawer();
        _questionsShown = true;
        _otherOpen = 0;
        _scroll.Visibility = Visibility.Collapsed;
        _jump.Visibility = Visibility.Collapsed;
        _questionsScroll.Visibility = Visibility.Visible;
        RenderQuestions();
        ShowQuestionsPill();
    }

    private void HideQuestions(bool focus)
    {
        if (!_questionsShown || _questionsScroll is null) return;
        _questionsShown = false;
        _questionsScroll.Visibility = Visibility.Collapsed;
        _scroll.Visibility = Visibility.Visible;
        UpdateJump();
        ShowQuestionsPill();
        DeliverAnswers(now: true); // leaving the tab sends what was answered
        if (focus) _input.Focus();
    }

    /// <summary>The questions changed (asked, rewritten, answered): the pill and the tab follow.</summary>
    private void QuestionsChanged()
    {
        try { SyncPhoneQuestions(); }
        catch (Exception) { /* the phone is a convenience: the tab still shows the questions */ }
        ShowQuestionsPill();
        // Drawn again only when the questions changed: the jobs' progress mustn't take the box away while the user types.
        if (_questionsShown && Signature() != _questionsDrawn) RenderQuestions();
    }

    private string Signature() =>
        string.Join("\n", (_board?.Questions.Open() ?? []).Select(q => $"{q.Number}|{q.Text}|{string.Join("/", q.Options)}|{q.Recommended}|{q.Unclear}|{q.Answer}"));

    private void RenderQuestions()
    {
        _questionList.Children.Clear();
        _questionsDrawn = Signature();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, ChatUi.S3) };
        var back = ChatUi.Ghost(ChatUi.GlyphUp, "Back to the chat", "Back to the chat", "Back to the conversation (Esc).");
        back.Click += (_, _) => HideQuestions(focus: true);
        DockPanel.SetDock(back, Dock.Right);
        head.Children.Add(back);
        head.Children.Add(Brand.Text("Questions for you", Brand.K.Text, ChatUi.TitleSize, bold: true));
        _questionList.Children.Add(head);
        var open = _board?.Questions.Open() ?? [];
        if (open.Count == 0)
        {
            var none = Brand.Text("No questions are waiting. When the coordinator or a job needs you to decide something, it comes here, numbered.", Brand.K.Muted, ChatUi.BodySize);
            none.TextWrapping = TextWrapping.Wrap;
            _questionList.Children.Add(none);
            return;
        }
        var how = Brand.Text("Tap an answer, or Other to type one. You can also type \"4 yes\" in the box below. Answered questions leave this list.", Brand.K.Muted, ChatUi.SmallSize);
        how.TextWrapping = TextWrapping.Wrap;
        how.Margin = new Thickness(0, 0, 0, ChatUi.S3);
        _questionList.Children.Add(how);
        foreach (var q in open) _questionList.Children.Add(QuestionCard(q));
    }

    private UIElement QuestionCard(UserAsk q)
    {
        var panel = new StackPanel { Margin = new Thickness(ChatUi.S3) };
        var top = new WrapPanel();
        top.Children.Add(Brand.Text($"Q{q.Number}", Brand.K.Accent, ChatUi.BodySize, bold: true));
        var from = ChatUi.Small("  " + q.From + (q.Rewritten != default ? " · written again" : ""));
        top.Children.Add(from);
        panel.Children.Add(top);
        var text = Brand.Text(q.Text, Brand.K.Text, ChatUi.BodySize);
        text.TextWrapping = TextWrapping.Wrap;
        text.Margin = new Thickness(0, ChatUi.S1, 0, ChatUi.S2);
        panel.Children.Add(text);
        if (q.Unclear)
        {
            var wait = Brand.Text($"You said: \"{q.Answer}\". It is being written again; you can still answer it.", Brand.K.Muted, ChatUi.SmallSize);
            wait.TextWrapping = TextWrapping.Wrap;
            wait.Margin = new Thickness(0, 0, 0, ChatUi.S2);
            panel.Children.Add(wait);
        }
        var options = new WrapPanel();
        for (var k = 0; k < q.Options.Count; k++)
        {
            var answer = q.Options[k];
            var label = $"{(char)('A' + k)}. {answer}" + (k == q.Recommended ? " (suggested)" : "");
            // A WrapPanel measures its children unbounded: the width cap lets a long (whole, bug 124) option wrap.
            var option = new Button { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 }, Margin = new Thickness(0, 0, ChatUi.S1, ChatUi.S1) };
            option.SetResourceReference(StyleProperty, "SpmChatPill");
            if (k == q.Recommended) option.SetResourceReference(Control.BorderBrushProperty, Brand.K.Accent);
            AutomationProperties.SetName(option, $"Q{q.Number}: {answer}");
            option.ToolTip = "Answer with this.";
            option.Click += (_, _) => AnswerQuestion(q.Number, answer);
            options.Children.Add(option);
        }
        var other = new Button { Content = new TextBlock { Text = q.Options.Count > 0 ? "Other…" : "Answer…" }, Margin = new Thickness(0, 0, ChatUi.S1, ChatUi.S1) };
        other.SetResourceReference(StyleProperty, "SpmChatPill");
        AutomationProperties.SetName(other, $"Q{q.Number}: type an answer");
        other.ToolTip = "Type your own answer (or \"I don't understand\" to have it written again).";
        options.Children.Add(other);
        panel.Children.Add(options);
        var box = new TextBox
        {
            AcceptsReturn = false, TextWrapping = TextWrapping.Wrap, MinHeight = 56, MaxHeight = 160, FontSize = ChatUi.BodySize, Padding = new Thickness(ChatUi.S2),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, SpellCheck = { IsEnabled = true },
        };
        box.SetResourceReference(StyleProperty, "SpmChatField");
        if (_drafts.TryGetValue(q.Number, out var draft)) box.Text = draft;
        box.TextChanged += (_, _) => _drafts[q.Number] = box.Text;
        AutomationProperties.SetName(box, $"Your answer to Q{q.Number}");
        AutomationProperties.SetHelpText(box, "Enter sends it. Escape closes the box.");
        var send = new Button { Content = new TextBlock { Text = "Send answer" }, Margin = new Thickness(0, ChatUi.S1, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        send.SetResourceReference(StyleProperty, "SpmChatPrimary");
        var typing = new StackPanel { Visibility = _otherOpen == q.Number ? Visibility.Visible : Visibility.Collapsed };
        typing.Children.Add(box);
        typing.Children.Add(send);
        panel.Children.Add(typing);
        void SendTyped()
        {
            if (box.Text.Trim().Length == 0) { box.Focus(); return; }
            _otherOpen = 0;
            _drafts.Remove(q.Number);
            AnswerQuestion(q.Number, ChatQuestions.PickOption(q, box.Text.Trim()));
        }
        other.Click += (_, _) =>
        {
            _otherOpen = q.Number;
            typing.Visibility = Visibility.Visible;
            box.Focus();
        };
        send.Click += (_, _) => SendTyped();
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0) { e.Handled = true; SendTyped(); }
            else if (e.Key == Key.Escape) { e.Handled = true; _otherOpen = 0; typing.Visibility = Visibility.Collapsed; other.Focus(); }
        };
        var card = ChatUi.Elevated(panel, out _);
        card.Margin = new Thickness(0, 0, 0, ChatUi.S2);
        return card;
    }

    /// <summary>The user's answer to question <paramref name="number"/>: it leaves the tab and goes to the coordinator shortly.</summary>
    private void AnswerQuestion(int number, string answer)
    {
        if (_board?.Questions.Answer(number, answer, DateTime.UtcNow) is not { } q) return;
        _lastAnswer = DateTime.UtcNow;
        Tools.ActivityLog.Note("question_answered", $"Q{q.Number}{(q.Unclear ? " (not understood)" : "")}: {JobBoard.OneLine(q.Answer, 200)}");
        Status(q.Unclear ? $"Q{q.Number} goes back to be written more plainly." : $"Answer to Q{q.Number} noted; it goes to the coordinator in a moment.", spin: false);
        Save();
        QuestionsChanged();
    }

    /// <summary>
    /// Answers typed in the message box by number ("4 yes", one per line): taken as answers, sent at once. False when the
    /// text isn't that (an ordinary message).
    /// </summary>
    private bool TypedAnswers(string typed)
    {
        if (_viewJob is not null || _board is null || _board.Questions.OpenCount == 0) return false;
        var answers = _board.Questions.Typed(typed);
        if (answers.Count == 0) return false;
        _input.Clear();
        var now = DateTime.UtcNow;
        foreach (var (ask, answer) in answers) _board.Questions.Answer(ask.Number, answer, now);
        Save();
        QuestionsChanged();
        DeliverAnswers(now: true);
        return true;
    }

    /// <summary>
    /// Sends the answers gathered to the coordinator as one message: its next turn when it is free, else with its next
    /// step. Kept for later while it plans or the chat isn't ready. <paramref name="now"/>: without waiting for more answers.
    /// </summary>
    private void DeliverAnswers(bool now, bool fromPhone = false)
    {
        if (_sample || _stopped || _board is not { } board || !board.Questions.AnswersWaiting) return;
        if (!now && DateTime.UtcNow - _lastAnswer < AnswerGather) return;
        if (!now && _s.PhoneGather is { IsEnabled: true }) return; // phone answers wait for the rest of their batch
        if (_setup != Setup.Ready) return;
        if (_turn is not null && (_turn.Planning || _control is null)) return;
        var answers = board.Questions.TakeAnswers();
        if (answers.Count == 0) return;
        var shown = "Answered " + string.Join("; ", answers.Select(q => $"Q{q.Number}: {JobBoard.OneLine(q.Answer, 120)}"));
        var message = ChatQuestions.Message(answers);
        Tools.ActivityLog.Note("questions_sent", string.Join(", ", answers.Select(q => "Q" + q.Number)));
        if (_turn is not null)
        {
            ShowSentNote(Bridge.JobNotes.Add(message), shown, fromWindow: false);
            QuestionsChanged();
            return;
        }
        Add(new ChatItem { Kind = "user", Text = shown + (fromPhone ? "\n\n(from your phone)" : "") });
        Save();
        QuestionsChanged();
        _ = RunTurn(message + (fromPhone ? " " + AskRules.PhoneVoice(CrewStrip.Names.Coordinator) : ""), [], "");
        if (fromPhone) _phoneTurn = _turn; // answered on the phone: the coordinator's reply goes back there
    }

    // ---- The phone (21 Nov 2026: the owner switched the phone on and the coordinator's question never reached it) ----

    /// <summary>
    /// While the phone is on, the Questions tab is on the phone too: each open question it hasn't had goes there with its
    /// answers as buttons (AskUser.AskTab), and one answered here, withdrawn or being written again is closed there.
    /// <paramref name="again"/> (the phone was just switched on): every open question the phone isn't waiting on goes again.
    /// </summary>
    private void SyncPhoneQuestions(bool again = false)
    {
        if (_sample || _instance != this || _board is not { } board || !Phone.PhoneLink.Active) return;
        var key = JobBoard.ChatKey(_conv.Id);
        if (key.Length == 0) return;
        var onPhone = AskUser.TabWaiting(key);
        foreach (var n in onPhone)
        {
            var q = board.Questions.Find(n);
            if (q is { Open: true, Unclear: false }) continue;
            AskUser.SettleTab(key, n, q is null || q.Closed ? $"Q{n} is no longer needed."
                : q.Unclear ? $"Q{n} is being written more plainly; the new one follows."
                : $"Q{n} was answered on the PC: {JobBoard.OneLine(q.Answer, 120)}");
        }
        if (again)
            foreach (var q in board.Questions.Open().Where(q => !onPhone.Contains(q.Number))) board.Questions.MarkOnPhone(q, default);
        var now = DateTime.UtcNow;
        foreach (var q in board.Questions.NotOnPhone())
        {
            board.Questions.MarkOnPhone(q, now);
            AskUser.AskTab(key, q.Number, q.From, q.Text, q.Options, q.Recommended, PhoneTopic, q.Version);
        }
    }

    /// <summary>A Questions tab question was answered on the phone: taken as if tapped here, and sent to the coordinator at once.</summary>
    private void PhoneTabAnswered(UserQuestion q)
    {
        if (_board is not { } board) return;
        if (board.Questions.Find(q.TabNumber) is not { Open: true } ask)
        {
            _ = AskUser.SendUpdateAsync($"Q{q.TabNumber} was already answered on the PC, so this answer wasn't used.", q.Topic);
            return;
        }
        var done = board.Questions.Answer(ask.Number, ChatQuestions.PickOption(ask, q.Answer ?? ""), DateTime.UtcNow);
        if (done is null) return;
        _lastAnswer = DateTime.UtcNow;
        Tools.ActivityLog.Note("question_answered", $"Q{done.Number} on the phone{(done.Unclear ? " (not understood)" : "")}: {JobBoard.OneLine(done.Answer, 200)}");
        Save();
        QuestionsChanged();
        PhoneAnswersSoon();
    }

    /// <summary>
    /// Phone answers go to the coordinator together: after the rest of the same read is taken in (all the answers of one
    /// read arrive one after the other on this thread), or, while other questions of this chat still wait on the phone,
    /// when the user stops answering for a minute (AskRules.PhoneDeliverAfter).
    /// </summary>
    private void PhoneAnswersSoon()
    {
        var s = _s;
        s.PhoneGather?.Stop();
        var after = AskRules.PhoneDeliverAfter(AskUser.TabWaiting(JobBoard.ChatKey(_conv.Id)).Count);
        if (after == TimeSpan.Zero)
        {
            Later(() => DeliverAnswers(now: true, fromPhone: true), DispatcherPriority.ContextIdle);
            return;
        }
        s.PhoneGather ??= SessionTimer(after, () =>
        {
            s.PhoneGather?.Stop();
            DeliverAnswers(now: true, fromPhone: true);
        });
        s.PhoneGather.Interval = after;
        s.PhoneGather.Start();
    }

    /// <summary>
    /// A Questions tab question went to the phone, or couldn't: logged; one that couldn't is sent again within a minute
    /// (PhoneRetry) and the chat says so once. Before 21 Nov 2026 it waited for the Phone switch to be pressed again, so
    /// Q61 to Q65 never reached the phone while the coordinator said it was waiting on their answers.
    /// </summary>
    private void PhoneTabSent(UserQuestion q, string? error)
    {
        Tools.ActivityLog.Note("question_phone", $"Q{q.TabNumber} " + (error is null ? "went to the phone" : "couldn't go to the phone: " + error));
        if (_board?.Questions.Find(q.TabNumber) is not { } ask) return;
        if (error is null)
        {
            ask.PhoneFailSaid = false;
            return;
        }
        // Still this version: marked not on the phone, so the next minute sends it again.
        if (ask.Open && AskRules.TabCid(q.JobKey, ask.Number, ask.Version) == q.Cid) _board.Questions.MarkOnPhone(ask, default);
        if (ask.PhoneFailSaid) return;
        ask.PhoneFailSaid = true;
        Note($"Q{q.TabNumber} couldn't go to your phone yet ({error}). It is in Questions here, and it is sent again every minute until it goes.");
    }

    /// <summary>Every minute while the phone is on: each chat's questions that didn't reach the phone go again.</summary>
    private void PhoneRetry()
    {
        if (_sample || _instance != this || !Phone.PhoneLink.Active) return;
        foreach (var s in Sessions.ToList())
            try { In(s, () => SyncPhoneQuestions()); }
            catch (Exception) { /* the next minute tries again */ }
    }

    /// <summary>
    /// A turn ended with questions written in its text instead of the tab (chat_questions): they go in the tab too, so
    /// every question can be answered there.
    /// </summary>
    private void CatchQuestions(Turn turn)
    {
        if (_board is not { } board || !IsCoordinator) return;
        var items = _conv.Items.Skip(Math.Max(0, Math.Min(turn.FirstItem, _conv.Items.Count))).ToList();
        if (items.Any(i => i.Kind == "tool" && i.Name.EndsWith(Tools.ChatQuestionsTool.ToolName, StringComparison.Ordinal))) return;
        if (items.LastOrDefault(i => i.Kind == "assistant" && i.Text.Trim().Length > 0) is not { } reply) return;
        var now = DateTime.UtcNow;
        var added = new List<int>();
        foreach (var (text, options) in ChatQuestions.FromReply(reply.Text))
        {
            var before = board.Questions.OpenCount;
            var q = board.Questions.Ask(0, "Coordinator", text, options, -1, now);
            if (board.Questions.OpenCount > before) added.Add(q.Number);
        }
        if (added.Count == 0) return;
        Tools.ActivityLog.Note("questions_caught", string.Join(", ", added.Select(n => "Q" + n)));
        Note(string.Join(", ", added.Select(n => "Q" + n)) + (added.Count == 1 ? " is" : " are") + " in Questions: answer there or type \"" + added[0] + " a\".");
        QuestionsChanged();
        SaveSoon();
    }
}

internal sealed partial class ChatPane
{
    // ---- The Sketch ProMax window (CompanionWindow, bug 187) -----------------------------------------------------------

    /// <summary>
    /// On Revit's thread when it is free (the poll): writes the snapshot the window shows, and takes what the user did in
    /// the window (answers, messages) into this chat. Only the window whose chat works here takes them.
    /// </summary>
    private void CompanionTick()
    {
        if (_sample || _stopped || _instance != this) return;
        try
        {
            var key = JobBoard.ChatKey(_conv.Id);
            if (key.Length == 0) return;
            var board = _board;
            var questions = (board?.Questions.Open() ?? []).Where(q => !q.Unclear)
                .Select(q => new CompanionMath.Question(q.Number, q.From, q.Text, q.Options.ToList(), q.Recommended)).ToList();
            var jobs = (board?.Snapshot() ?? []).Where(j => j.State is JobBoard.Queued or JobBoard.Running or JobBoard.Waiting || j.Paused)
                .Select(j => new CompanionMath.JobLine(j.Number, JobBoard.OneLine(j.Title, 60), JobBoard.StateLabel(j))).ToList();
            var models = new List<string>();
            if (_conv.Title.Length > 0) models.Add(_conv.Title);
            if (Bridge.BridgeServer.ActiveTitle is { Length: > 0 } active && !models.Contains(active)) models.Add(active);
            if (ChatJobs.WorkingElsewhere.Length > 0) return; // the window holding this chat writes it and takes the inbox
            Companion.WriteSnapshot(new CompanionMath.Snapshot(key, _conv.Name.Length > 0 ? _conv.Name : _conv.Title, models, questions, jobs, DateTime.UtcNow, Companion.OwnPid));

            var answered = false;
            foreach (var e in Companion.Waiting(key))
            {
                if (e.Kind == "answer")
                {
                    if (board?.Questions.Find(e.Number) is { Open: true })
                    {
                        board.Questions.Answer(e.Number, e.Text, DateTime.UtcNow);
                        Tools.ActivityLog.Note("question_answered", $"Q{e.Number} (from the Sketch ProMax window): {JobBoard.OneLine(e.Text, 200)}");
                        answered = true;
                    }
                    else Note($"Your answer to Q{e.Number} from the Sketch ProMax window came after that question had closed: \"{JobBoard.OneLine(e.Text, 200)}\".");
                    Companion.Taken(key, e.Id);
                    continue;
                }
                // A message for the main chat: with the task's next step while it works, else a new turn.
                if (_turn is not null)
                {
                    if (_turn.Planning || _control is null) continue; // taken once it can be
                    QueueNote(e.Text);
                    Companion.Taken(key, e.Id);
                    continue;
                }
                if (_setup != Setup.Ready) continue;
                Companion.Taken(key, e.Id);
                Add(new ChatItem { Kind = "user", Text = e.Text + "\n\n(from the Sketch ProMax window)" });
                Save();
                _ = RunTurn(e.Text, [], "");
                break; // one turn at a time; the rest waits for the next poll
            }
            if (answered)
            {
                _lastAnswer = DateTime.UtcNow;
                Save();
                QuestionsChanged();
                DeliverAnswers(now: true);
            }
        }
        catch (Exception) { /* tried again at the next poll */ }
    }
}
