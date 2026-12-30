using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SketchProMax.UI;

/// <summary>
/// A tab of the loader's dockable pane (CoreEntry.PaneContent) whose real content is made at Revit's next idle moment
/// rather than when the loader asks: with the pane open at start, the loader asks while Revit is still starting or
/// opening a model, and the chat reads its saved conversation and lays out every message. Until then (a moment) it
/// shows a short "Loading" line. Clicking or tabbing into it makes the content at once, and
/// so does a timer after a few seconds when Revit gives no idle moment (bug 134).
/// Only the host the pane shows for a name (the one in <see cref="Hosts"/>) ever fills: a host left behind (by a core
/// stop or a second ask from the loader) whose idle call or timer fires late does nothing, and a shown host whose
/// content was taken fills again (bug 153, 30 Dec 2026: after an update a stray host took the chat and the notes, and the
/// pane showed empty Chat and Notes tabs while the jobs kept working unseen).
/// </summary>
internal sealed class LazyPane : ContentControl
{
    private static readonly Dictionary<string, LazyPane> Hosts = new(StringComparer.Ordinal);

    private readonly Func<FrameworkElement> _make;
    private readonly string _name;
    private bool _filled, _scheduled, _dead, _refillQueued;

    private LazyPane(string name, Func<FrameworkElement> make)
    {
        _name = name;
        _make = make;
        Brand.UseTheme(this);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12) };
        var text = Brand.Text(name == "chat" ? "Loading the chat…" : "Loading…", Brand.K.Muted, 12);
        row.Children.Add(Brand.Fg(new ContentControl { Content = Brand.Spinner(), VerticalAlignment = VerticalAlignment.Center }, Brand.K.Muted));
        row.Children.Add(text);
        AutomationProperties.SetName(this, text.Text);
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        Content = row;
        Focusable = false;
        LoaderBrand.Watch(this);
        PreviewMouseDown += (_, _) => Fill();
        IsKeyboardFocusWithinChanged += (_, _) => Fill();
        // Shown again (tab selected, pane shown) with its content taken: fill again.
        IsVisibleChanged += (_, _) => { if (IsVisible && _filled && Content is null) Fill(); };
    }

    /// <summary>The host for pane tab <paramref name="name"/>; its content is made by <paramref name="make"/> at the next idle moment.</summary>
    public static FrameworkElement For(string name, Func<FrameworkElement> make)
    {
        // A host whose content was taken is filled again (Schedule), not replaced, so no second host for the name is left.
        if (!Hosts.TryGetValue(name, out var host)) Hosts[name] = host = new LazyPane(name, make);
        host.Schedule();
        return host;
    }

    /// <summary>Makes tab <paramref name="name"/>'s content now, when the loader has asked for it (Send view, for one).</summary>
    public static void FillNow(string name)
    {
        if (Hosts.TryGetValue(name, out var host)) host.Fill();
    }

    /// <summary>The core is stopping: the next start (or the next core) makes its own hosts.</summary>
    public static void Forget()
    {
        foreach (var host in Hosts.Values)
        {
            host._dead = true; // its idle call or timer may still fire: it must not take the next start's element (bug 153)
            if (!host._filled) Brand.ReleaseTheme(host);
        }
        Hosts.Clear();
    }

    private void Schedule()
    {
        if (_filled && Content is null) { Fill(); return; }
        if (_filled || _scheduled) return;
        _scheduled = true;
        App.Dispatcher.Later(Fill);
        // Revit can stop giving add-ins Idling for hours (bug 134, 22 Nov 2026: the chat showed "Loading" until clicked):
        // fill it after a few seconds anyway, on the pane's own thread.
        if (App.Ui is { } ui)
        {
            var timer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(FallbackSeconds), System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                (sender, _) => { ((System.Windows.Threading.DispatcherTimer)sender!).Stop(); Fill(); }, ui);
            timer.Start();
        }
    }

    /// <summary>Seconds after which the tab is filled even without Revit's idle moment.</summary>
    internal const int FallbackSeconds = 5;

    /// <summary>True when this host is the one the pane shows for its name (not stopped, not left behind).</summary>
    private bool Current => !_dead && Hosts.TryGetValue(_name, out var shown) && ReferenceEquals(shown, this);

    /// <summary>The content went away while this host is the shown one (taken by another holder): take it back.</summary>
    protected override void OnContentChanged(object oldContent, object newContent)
    {
        base.OnContentChanged(oldContent, newContent);
        if (newContent is not null || !_filled || _dead || _refillQueued) return;
        _refillQueued = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            _refillQueued = false;
            if (Content is not null || !Current) return;
            try { Tools.ActivityLog.Note("ui_error_caught", "pane tab " + _name + " lost its content: filled again (bug 153)"); } catch (Exception) { }
            Fill();
        }));
    }

    private void Fill()
    {
        if (!PaneFill.Should(Current, _filled, Content is not null)) return;
        _filled = true;
        FrameworkElement element;
        try { element = _make(); }
        catch (Exception ex)
        {
            // A click on the tab tries again (bug 144: the chat stayed broken until Revit restarted, and the restart
            // could break it the same way). The whole error goes to the activity log for the bug report.
            _filled = false;
            try { Tools.ActivityLog.Note("ui_error_caught", "pane tab could not be shown: " + ex); } catch (Exception) { }
            Content = Brand.Text("This tab could not be shown: " + ex.Message + " Click here to try again.", Brand.K.Text, 12);
            return;
        }
        // Held by an earlier host (this core started again after a failed switch, or a host left behind): take it over.
        // Only the current host gets here, so the shown tab never loses it to a stray one (bug 153).
        if (element.Parent is ContentControl holder && !ReferenceEquals(holder, this)) holder.Content = null;
        Content = element;
        Brand.ReleaseTheme(this);
        AutomationProperties.SetName(this, "");
    }
}
