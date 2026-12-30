using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Threading;
using SketchProMax.UI;

namespace SketchProMax.Chat;

/// <summary>
/// The Sketch ProMax window (<see cref="CompanionMath"/>, bug 187): the chat's questions, a message box, Pause and Continue,
/// and the jobs, on a thread of its own, so it answers while a job's step holds Revit. Nothing here touches the Revit API
/// or the chat pane: it reads the snapshot files and writes the inbox and the hold (<see cref="Companion"/>). It opens by
/// itself when Revit has been held a few seconds or a new question waits, one per Revit, and floats above Revit only while
/// Revit is in front (not owned by Revit's window: a cross-thread owner would tie it to Revit's busy thread).
/// </summary>
internal static class CompanionWindow
{
    private static readonly object Gate = new();
    private static Dispatcher? _dispatcher;
    private static bool _opening;
    private static DateTime _closedAt = DateTime.MinValue;
    private static int _seenQuestions;
    private static Timer? _watch;

    /// <summary>Starts the watch that opens the window by itself (Revit held, a new question). Any thread.</summary>
    public static void StartWatch()
    {
        lock (Gate) _watch ??= new Timer(_ => Watch(), null, 2000, 1000);
    }

    public static void StopWatch()
    {
        lock (Gate) { _watch?.Dispose(); _watch = null; }
        Close();
    }

    private static void Watch()
    {
        try
        {
            if (IsOpen) return;
            var (kind, since) = Revit.FreezeWatch.Current;
            var held = kind == Revit.FreezeWatch.Kind.Responding || since < _closedAt ? TimeSpan.Zero : DateTime.Now - since;
            var snap = CompanionMath.For(Companion.Snapshots(), Bridge.BridgeServer.ActiveTitle);
            var open = snap?.Questions.Count ?? 0;
            int seen;
            lock (Gate) { if (open < _seenQuestions) _seenQuestions = open; seen = _seenQuestions; }
            if (CompanionMath.OpenNow(held, open, seen)) Open();
        }
        catch (Exception) { /* opens next time */ }
    }

    public static bool IsOpen
    {
        get { lock (Gate) return _dispatcher is not null || _opening; }
    }

    /// <summary>Opens the window (once; any thread).</summary>
    public static void Open()
    {
        lock (Gate)
        {
            if (_dispatcher is not null || _opening) return;
            _opening = true;
        }
        var revit = App.MainWindow;
        var dark = Revit.FreezeWatch.Dark;
        var thread = new Thread(() => Run(dark, revit)) { IsBackground = true, Name = "Sketch ProMax window" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    public static void Close()
    {
        Dispatcher? d;
        lock (Gate) { d = _dispatcher; }
        try { d?.BeginInvokeShutdown(DispatcherPriority.Normal); } catch (Exception) { }
    }

    /// <summary>For the field test: how long the window's own thread takes to answer (null: not open).</summary>
    public static TimeSpan? Ping()
    {
        Dispatcher? d;
        lock (Gate) d = _dispatcher;
        if (d is null) return null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try { d.Invoke(() => { }, DispatcherPriority.Input, CancellationToken.None, TimeSpan.FromSeconds(5)); }
        catch (Exception) { return TimeSpan.FromSeconds(5); }
        return clock.Elapsed;
    }

    private static void Run(bool dark, IntPtr revit)
    {
        try
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.UnhandledException += (_, e) =>
            {
                e.Handled = true;
                try { dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal); } catch (Exception) { }
            };
            var window = Build(dark, revit);
            lock (Gate) { _dispatcher = dispatcher; _opening = false; }
            window.Closed += (_, _) => dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            window.Show();
            Dispatcher.Run();
            try { window.Close(); } catch (Exception) { }
        }
        catch (Exception) { /* a convenience: the chat goes on without it */ }
        finally
        {
            lock (Gate) { _dispatcher = null; _opening = false; _closedAt = DateTime.Now; }
        }
    }

    private static Window Build(bool dark, IntPtr revit)
    {
        var window = new Window
        {
            Title = "Sketch ProMax", Width = 420, SizeToContent = SizeToContent.Height, MaxHeight = 720, ResizeMode = ResizeMode.CanMinimize,
            WindowStyle = WindowStyle.ToolWindow, ShowInTaskbar = true, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
        };
        window.Resources.MergedDictionaries.Add(Brand.Palette(dark));
        try { window.Resources.MergedDictionaries.Add((ResourceDictionary)XamlReader.Parse(ChatStyles.Xaml(ChatUi.RadiusSmall, ChatUi.Radius, ChatUi.Animate))); }
        catch (Exception) { /* plain buttons */ }
        window.SetResourceReference(Control.BackgroundProperty, Brand.K.Bg);
        window.SetResourceReference(Control.ForegroundProperty, Brand.K.Text);
        var area = SystemParameters.WorkArea;
        window.Left = area.Right - window.Width - 24;
        window.Top = area.Top + 80;
        window.Loaded += (_, _) => JobWindow.PlaceOnRevitMonitor(window, revit);

        var panel = new StackPanel { Margin = new Thickness(ChatUi.S4) };
        var scroll = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        window.Content = scroll;

        var head = Brand.Text("Sketch ProMax", Brand.K.Text, ChatUi.TitleSize, bold: true);
        panel.Children.Add(head);
        var model = Brand.Text("", Brand.K.Muted, ChatUi.SmallSize);
        panel.Children.Add(model);
        var state = Brand.Text("", Brand.K.Text, ChatUi.BodySize);
        state.Margin = new Thickness(0, ChatUi.S2, 0, 0);
        AutomationProperties.SetLiveSetting(state, AutomationLiveSetting.Polite);
        panel.Children.Add(state);
        var help = Brand.Text("This window works even while Revit is busy. What you do here is saved at once and reaches the chat as soon as Revit is free.", Brand.K.Muted, ChatUi.SmallSize);
        help.TextWrapping = TextWrapping.Wrap;
        help.Margin = new Thickness(0, 2, 0, ChatUi.S3);
        panel.Children.Add(help);

        Button Pill(string text, string style, string tip)
        {
            var b = new Button { Content = text, Margin = new Thickness(0, 0, ChatUi.S2, ChatUi.S2), ToolTip = tip };
            b.SetResourceReference(FrameworkElement.StyleProperty, style);
            AutomationProperties.SetName(b, text);
            AutomationProperties.SetHelpText(b, tip);
            return b;
        }
        var ack = Brand.Text("", Brand.K.SuccessText, ChatUi.SmallSize);
        ack.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(ack, AutomationLiveSetting.Polite);
        void Said(string text, bool ok = true)
        {
            ack.Text = text;
            ack.SetResourceReference(TextBlock.ForegroundProperty, ok ? Brand.K.SuccessText : Brand.K.DangerText);
        }

        var hereBtn = Pill("Pause jobs in this window", "SpmChatPill", "No job starts a new step in this Revit; their thinking goes on, and jobs in other Revit windows carry on.");
        var allBtn = Pill("Pause all jobs", "SpmChatPill", "No job starts a new step in any Revit until you continue.");
        hereBtn.Click += (_, _) =>
        {
            var on = !Companion.HoldsHere || Companion.Hold.All;
            if (Companion.Hold.All && !on) return;
            Said(Companion.SetHold(Companion.OwnPid, on) ? (on ? "Jobs in this window pause when their current step ends." : "Jobs in this window go on.") : "Couldn't save that. Try again.", true);
        };
        allBtn.Click += (_, _) =>
        {
            var on = !Companion.Hold.All;
            Said(Companion.SetHold(null, on) ? (on ? "All jobs pause when their current step ends." : "All jobs go on.") : "Couldn't save that. Try again.", true);
        };
        var holdRow = new WrapPanel();
        holdRow.Children.Add(hereBtn);
        holdRow.Children.Add(allBtn);
        panel.Children.Add(holdRow);
        panel.Children.Add(ack);

        var qHead = Brand.Text("Questions", Brand.K.Text, ChatUi.BodySize, bold: true);
        qHead.Margin = new Thickness(0, ChatUi.S4, 0, ChatUi.S1);
        panel.Children.Add(qHead);
        var questions = new StackPanel();
        panel.Children.Add(questions);

        var mHead = Brand.Text("Message to the chat", Brand.K.Text, ChatUi.BodySize, bold: true);
        mHead.Margin = new Thickness(0, ChatUi.S4, 0, ChatUi.S1);
        panel.Children.Add(mHead);
        var box = new TextBox { AcceptsReturn = false, TextWrapping = TextWrapping.Wrap, MaxHeight = 96, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        box.SetResourceReference(FrameworkElement.StyleProperty, "SpmChatField");
        AutomationProperties.SetName(box, "Message to the chat");
        var send = Pill("Send", "SpmChatPrimary", "Saved at once; the chat gets it as soon as Revit is free.");
        send.Margin = new Thickness(ChatUi.S2, 0, 0, 0);
        var row = new DockPanel();
        DockPanel.SetDock(send, Dock.Right);
        row.Children.Add(send);
        row.Children.Add(box);
        panel.Children.Add(row);

        var jHead = Brand.Text("Jobs", Brand.K.Text, ChatUi.BodySize, bold: true);
        jHead.Margin = new Thickness(0, ChatUi.S4, 0, ChatUi.S1);
        panel.Children.Add(jHead);
        var jobs = Brand.Text("", Brand.K.Muted, ChatUi.SmallSize);
        jobs.TextWrapping = TextWrapping.Wrap;
        panel.Children.Add(jobs);

        CompanionMath.Snapshot? shown = null;
        var answered = new HashSet<int>();
        string drawn = "";

        bool Put(CompanionMath.Entry e)
        {
            if (shown is null) { Said("No chat is open in Revit yet, so there is nowhere to send this.", false); return false; }
            if (!Companion.Append(shown.ChatKey, e)) { Said("Couldn't save that to disk. Try again.", false); return false; }
            Said(CompanionMath.Received(e));
            return true;
        }
        void Send()
        {
            var text = box.Text.Trim();
            if (text.Length == 0) { Said("Type a message first.", false); return; }
            if (Put(new CompanionMath.Entry(Guid.NewGuid().ToString("N"), "message", 0, text, DateTime.UtcNow))) box.Clear();
        }
        send.Click += (_, _) => Send();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Send(); } };

        void Answer(int number, string text)
        {
            if (text.Trim().Length == 0) { Said("Pick an answer or type one first.", false); return; }
            if (!Put(new CompanionMath.Entry(Guid.NewGuid().ToString("N"), "answer", number, text.Trim(), DateTime.UtcNow))) return;
            answered.Add(number);
            drawn = "";
        }

        void DrawQuestions()
        {
            var list = (shown?.Questions ?? []).Where(q => !answered.Contains(q.Number)).ToList();
            var sig = string.Join("\n", list.Select(q => $"{q.Number}|{q.Text}|{string.Join("/", q.Options)}"));
            if (sig == drawn) return;
            drawn = sig;
            questions.Children.Clear();
            if (list.Count == 0) { questions.Children.Add(Brand.Text("No question waits for you.", Brand.K.Muted, ChatUi.SmallSize)); return; }
            foreach (var q in list)
            {
                var card = new StackPanel { Margin = new Thickness(0, 0, 0, ChatUi.S3) };
                var t = Brand.Text($"Q{q.Number} · {q.From}", Brand.K.Muted, ChatUi.SmallSize, bold: true);
                card.Children.Add(t);
                var body = Brand.Text(q.Text, Brand.K.Text, ChatUi.BodySize);
                body.TextWrapping = TextWrapping.Wrap;
                card.Children.Add(body);
                var options = new WrapPanel { Margin = new Thickness(0, ChatUi.S1, 0, 0) };
                for (var i = 0; i < q.Options.Count; i++)
                {
                    var text = q.Options[i];
                    var b = Pill((char)('a' + i) + ") " + text + (i == q.Recommended ? " (suggested)" : ""), i == q.Recommended ? "SpmChatPrimary" : "SpmChatPill", "Answer Q" + q.Number + " with this.");
                    if (b.Content is string s) b.Content = new TextBlock { Text = s, TextWrapping = TextWrapping.Wrap, MaxWidth = 340 };
                    var number = q.Number;
                    b.Click += (_, _) => Answer(number, text);
                    options.Children.Add(b);
                }
                card.Children.Add(options);
                var other = new TextBox { AcceptsReturn = false, TextWrapping = TextWrapping.Wrap };
                other.SetResourceReference(FrameworkElement.StyleProperty, "SpmChatField");
                AutomationProperties.SetName(other, "Your own answer to Q" + q.Number);
                var go = Pill("Answer", "SpmChatPill", "Saves your own answer to Q" + q.Number + ".");
                go.Margin = new Thickness(ChatUi.S2, 0, 0, 0);
                var n2 = q.Number;
                go.Click += (_, _) => Answer(n2, other.Text);
                other.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Answer(n2, other.Text); } };
                var r = new DockPanel();
                DockPanel.SetDock(go, Dock.Right);
                r.Children.Add(go);
                r.Children.Add(other);
                card.Children.Add(r);
                questions.Children.Add(card);
            }
        }

        bool? above = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        void Tick()
        {
            var title = Bridge.BridgeServer.ActiveTitle;
            shown = CompanionMath.For(Companion.Snapshots(), title);
            lock (Gate) _seenQuestions = Math.Max(_seenQuestions, shown?.Questions.Count ?? 0);
            model.Text = (title is { Length: > 0 } ? "This window: " + CompanionMath.Bare(title) : "This Revit window")
                         + (shown is null ? "" : " · chat: " + shown.ChatName);
            var (kind, since) = Revit.FreezeWatch.Current;
            var busy = kind == Revit.FreezeWatch.Kind.Responding ? 0 : (int)(DateTime.Now - since).TotalSeconds;
            var hold = Companion.Hold;
            state.Text = (busy > 0 ? $"Revit is busy ({busy} s)." : "Revit is free.")
                         + (hold.All ? " All jobs are paused." : hold.Windows.Contains(Companion.OwnPid) ? " Jobs in this window are paused." : "");
            hereBtn.Content = hold.All ? "Pause jobs in this window" : hold.Windows.Contains(Companion.OwnPid) ? "Let jobs in this window go on" : "Pause jobs in this window";
            hereBtn.IsEnabled = !hold.All;
            allBtn.Content = hold.All ? "Continue all jobs" : "Pause all jobs";
            if (shown is not null)
            {
                // An answer the chat took leaves the list; one it hasn't taken yet stays hidden here.
                answered.RemoveWhere(n => shown.Questions.All(q => q.Number != n));
                var old = DateTime.UtcNow - shown.At > CompanionMath.SnapshotFresh ? $" (as of {shown.At.ToLocalTime():HH:mm:ss}; Revit was busy since)" : "";
                jobs.Text = shown.Jobs.Count == 0 ? "No job at work." + old : string.Join("\n", shown.Jobs.Select(j => $"Job {j.Number} {j.Name}: {j.State}")) + old;
            }
            else jobs.Text = "No chat is open in Revit yet.";
            DrawQuestions();
            var front = JobWindowFront();
            if (front != above) { above = front; window.Topmost = front; }
        }
        timer.Tick += (_, _) => { try { Tick(); } catch (Exception) { } };
        window.Loaded += (_, _) => { Tick(); timer.Start(); };
        window.Closed += (_, _) => timer.Stop();
        return window;
    }

    private static bool JobWindowFront()
    {
        try { return Revit.SwitchGate.RevitInFront() == true; }
        catch (Exception) { return false; }
    }
}
