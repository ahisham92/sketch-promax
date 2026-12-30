using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using SketchProMax.SiteTwin;

namespace SketchProMax.UI;

/// <summary>
/// Sketch ProMax tab > SiteTwin films: connects this PC to the SiteTwin website (from the connect line its Film tab
/// copies) and switches the free film renderer on or off. The renderer runs as its own low-priority process, never in
/// Revit (see <see cref="SiteTwinFilms"/>). Opening the window with a connect line on the clipboard connects at once.
/// </summary>
internal sealed class SiteTwinWindow : Window
{
    private static SiteTwinWindow? _open;
    private readonly TextBlock _status = Brand.Text("", Brand.K.Text, 13, bold: true);
    private readonly TextBlock _detail = Brand.Text("", Brand.K.Muted, 12);
    private readonly TextBlock _how = Brand.Text("", Brand.K.Muted, 12);
    private readonly Button _connect = Brand.Button("Connect", Brand.Weight.Primary);
    private readonly Button _toggle = Brand.Button("Start");
    private readonly Button _forget = Brand.Button("Disconnect");
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _busy;

    public static Autodesk.Revit.UI.Result Open()
    {
        if (_open is { IsLoaded: true })
        {
            _open.Activate();
            _ = _open.ConnectFromClipboardAsync(quiet: true);
            return Autodesk.Revit.UI.Result.Succeeded;
        }
        _open = new SiteTwinWindow();
        _open.Closed += (_, _) => _open = null;
        _open.Show();
        _ = _open.ConnectFromClipboardAsync(quiet: true);
        return Autodesk.Revit.UI.Result.Succeeded;
    }

    private SiteTwinWindow()
    {
        Title = "Sketch ProMax: SiteTwin films";
        Width = 500;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.CanMinimize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Brand.Prepare(this);
        RichUi.Apply(this, RichUi.MotionOf(Settings.AgentSettings.Load()));

        var page = new StackPanel { Margin = new Thickness(18, 10, 18, 14) };
        _status.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        page.Children.Add(_status);
        _detail.TextWrapping = TextWrapping.Wrap;
        _detail.Margin = new Thickness(0, 4, 0, 0);
        page.Children.Add(_detail);
        _how.TextWrapping = TextWrapping.Wrap;
        _how.Margin = new Thickness(0, 12, 0, 0);
        page.Children.Add(_how);

        _connect.Click += async (_, _) => await ConnectFromClipboardAsync(quiet: false);
        _toggle.Click += (_, _) => Toggle();
        _forget.Click += (_, _) => { SiteTwinFilms.Stop(forget: true); Refresh(); };
        var close = Brand.Button("Close");
        close.IsCancel = true;
        close.Click += (_, _) => Close();
        page.Children.Add(Brand.ButtonRow(close, _forget, _toggle, _connect));

        var root = new DockPanel();
        var header = Brand.Header("SiteTwin films", "Free construction films, made on this PC outside Revit");
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(page);
        Content = root;

        _tick.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { Refresh(); _tick.Start(); };
        Closed += (_, _) => _tick.Stop();
    }

    /// <summary>Pairs with the connect line on the clipboard, then starts the renderer. quiet: say nothing when there is none.</summary>
    private async Task ConnectFromClipboardAsync(bool quiet)
    {
        if (_busy) return;
        string text;
        try { text = Clipboard.ContainsText() ? Clipboard.GetText() : ""; }
        catch (System.Runtime.InteropServices.ExternalException) { text = ""; }
        var line = SiteTwinFilms.ParseConnect(text);
        if (line is null)
        {
            if (!quiet) Say("No connect code on the clipboard.", "On the SiteTwin website, open a project's Film tab and click Copy connect code, then press Connect here.", Brand.K.DangerText);
            return;
        }
        _busy = true;
        Say("Connecting to the SiteTwin website…", line.Value.Site, Brand.K.Text);
        try
        {
            await Task.Run(() => SiteTwinFilms.PairAsync(line.Value.Site, line.Value.Code));
            try { Clipboard.Clear(); } catch (System.Runtime.InteropServices.ExternalException) { } // the code works once
            var error = SiteTwinFilms.Start();
            if (error is not null) Say("Connected, but the renderer didn't start.", error, Brand.K.DangerText);
        }
        catch (Exception e)
        {
            Say("Not connected.", e.GetBaseException().Message, Brand.K.DangerText);
            _busy = false;
            return;
        }
        _busy = false;
        Refresh();
    }

    private void Toggle()
    {
        if (SiteTwinFilms.Running || SiteTwinFilms.Load().On) SiteTwinFilms.Stop();
        else if (SiteTwinFilms.Start() is { } error) { Say("The renderer didn't start.", error, Brand.K.DangerText); return; }
        Refresh();
    }

    private void Refresh()
    {
        if (_busy) return;
        var state = SiteTwinFilms.Load();
        var (stage, text) = SiteTwinFilms.Status();
        _connect.Visibility = state.Connected ? Visibility.Collapsed : Visibility.Visible;
        _toggle.Visibility = _forget.Visibility = state.Connected ? Visibility.Visible : Visibility.Collapsed;
        Brand.SetLabel(_toggle, SiteTwinFilms.Running || stage == "setup" ? "Stop" : "Start");
        _how.Text = state.Connected
            ? $"Connected to {state.Site}. Ask for a film with My PC (free) on a project's Film tab: this PC makes it and sends it back. " +
              "It runs at low priority, keeps going when Revit closes, and starts again when Revit opens. Keep the PC on while a film is made."
            : "On the SiteTwin website, open a project's Film tab and click Copy connect code. Then press Connect here (or just open this window again). " +
              "The first time it downloads about 1 GB into your own user folder; no admin rights are needed.";
        if (!state.Connected) { Say("Not connected to SiteTwin yet.", "", Brand.K.Text); return; }
        switch (stage)
        {
            case "setup": Say("Setting up the renderer…", text + " Revit can be used meanwhile.", Brand.K.Text); break;
            case "running":
                var now = SiteTwinFilms.LastWorkerLine();
                Say("On: films asked for on the website are made here.", now.Length > 0 ? now : text, Brand.K.SuccessText);
                break;
            case "error": Say("The renderer stopped.", text, Brand.K.DangerText); break;
            default: Say(state.On ? "Off: the renderer isn't running." : "Switched off.", "Press Start to make films on this PC again.", Brand.K.Muted); break;
        }
    }

    private void Say(string status, string detail, string key)
    {
        _status.Text = status;
        Brand.Fg(_status, key);
        _detail.Text = detail;
        _detail.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
