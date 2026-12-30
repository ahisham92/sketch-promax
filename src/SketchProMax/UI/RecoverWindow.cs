using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Autodesk.Revit.DB;
using SketchProMax.Revit;
using M = SketchProMax.Revit.ChangeFileMath;

namespace SketchProMax.UI;

/// <summary>
/// Lifeline (the ribbon, Settings > Lifeline, the pane, and by itself when a model opens with changes that weren't saved
/// last time): the open model's change files (Revit/ChangeFile: since the last save, before the last save, not saved when
/// it closed), newest first, each with how many changes, View and Replay, which plays it onto the open model
/// (Revit/ChangeReplay) and opens the views that were open. What it couldn't do is listed at the end, each with Show.
/// </summary>
internal sealed class RecoverWindow : System.Windows.Window
{
    private static RecoverWindow? _open;
    private readonly StackPanel _body = new();
    private readonly StackPanel _results = new() { Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _result = Brand.Text("", Brand.K.Muted, 12);
    private CancellationTokenSource? _stop;
    private bool _busy;
    private readonly Button _stopButton = Brand.Button("Stop");

    public static Autodesk.Revit.UI.Result Open() => Show(null);

    /// <summary>A model opened with a change file left from last time: the window opens on it.</summary>
    public static void OfferLeftover(string file) => Show(file);

    private static Autodesk.Revit.UI.Result Show(string? file)
    {
        if (_open is not { IsLoaded: true })
        {
            _open = new RecoverWindow();
            _open.Closed += (_, _) => _open = null;
            _open.Show();
        }
        if (file is not null) _open._offered = file;
        if (!_open._busy) _ = _open.Fill(file);
        _open.Activate();
        return Autodesk.Revit.UI.Result.Succeeded;
    }

    /// <summary>The change file this window was opened on after a crash or an unsaved close, if any.</summary>
    private string? _offered;

    private static string ReopenPath => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SketchProMax", "logs", $"lifeline-reopen-{System.Diagnostics.Process.GetCurrentProcess().Id}.txt");

    /// <summary>
    /// An update takes over this Revit window (App.StopCore): this core's Lifeline window can't reach Revit any more (its
    /// Replay failed with "Sketch ProMax is not running in this Revit window", 30 Dec 2026, bug 171), so it is closed and
    /// the new core opens it again on the same file (<see cref="ReopenAfterUpdate"/>). Nothing is replayed by itself.
    /// </summary>
    internal static void HandOver()
    {
        var window = _open;
        if (window is null) return;
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(ReopenPath)!);
            System.IO.File.WriteAllText(ReopenPath, window._offered ?? "");
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
        try { window._stop?.Cancel(); window.Close(); } catch (Exception) { }
        _open = null;
    }

    /// <summary>At a core's start: the Lifeline window the core before it had open in this Revit window opens again here.</summary>
    internal static void ReopenAfterUpdate()
    {
        string file;
        try
        {
            if (!System.IO.File.Exists(ReopenPath)) return;
            file = System.IO.File.ReadAllText(ReopenPath).Trim();
            System.IO.File.Delete(ReopenPath);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { return; }
        App.Dispatcher.Later(() => Show(file.Length > 0 && System.IO.File.Exists(file) ? file : null));
    }

    private RecoverWindow()
    {
        Title = "Sketch ProMax: Lifeline";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        MaxHeight = Math.Max(480, SystemParameters.WorkArea.Height * 0.9);
        ResizeMode = ResizeMode.CanMinimize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Brand.Prepare(this);
        RichUi.Apply(this, RichUi.MotionOf(Settings.AgentSettings.Load()));

        var page = new StackPanel { Margin = new Thickness(18, 10, 18, 14) };
        page.Children.Add(_body);
        _result.TextWrapping = TextWrapping.Wrap;
        _result.Margin = new Thickness(0, 10, 0, 0);
        AutomationProperties.SetLiveSetting(_result, AutomationLiveSetting.Polite);
        page.Children.Add(_result);
        page.Children.Add(_results);
        page.Children.Add(WatchSection());

        _stopButton.Visibility = System.Windows.Visibility.Collapsed;
        _stopButton.Click += (_, _) => _stop?.Cancel();
        var close = Brand.Button("Close");
        close.IsCancel = true;
        close.Click += (_, _) => Close();
        page.Children.Add(Brand.ButtonRow(_stopButton, close));

        var root = new DockPanel();
        var header = Brand.Header("Lifeline", "Bring back changes that weren't saved");
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false });
        Content = root;
        Closed += (_, _) => _stop?.Cancel();
    }

    /// <summary>
    /// Lifeline's warnings and the saving of the local copy by itself (Revit/LifelineWatch). Each choice is kept the
    /// moment it is made: this window has no OK.
    /// </summary>
    private static FrameworkElement WatchSection()
    {
        var settings = Settings.AgentSettings.Load();
        var section = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        section.Children.Add(new Separator { Margin = new Thickness(0, 0, 0, 8) });
        section.Children.Add(Brand.Text("Warnings and saving", size: 13, bold: true));

        const string warnLabel = "Warn me when the server can't be reached, a lot is unsaved, or the PC is close to a crash";
        var warn = new CheckBox { Content = Brand.Text(warnLabel), Margin = new Thickness(0, 8, 0, 0), IsChecked = settings.LifelineWarnings };
        AutomationProperties.SetName(warn, warnLabel);
        section.Children.Add(warn);

        var row = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        const string saveLabel = "Save my local copy by itself every";
        var save = new CheckBox { Content = Brand.Text(saveLabel), VerticalAlignment = VerticalAlignment.Center, IsChecked = settings.LifelineAutoSave };
        AutomationProperties.SetName(save, saveLabel + " so many minutes");
        var minutes = new TextBox
        {
            Width = 48, MinHeight = 26, Margin = new Thickness(6, 0, 6, 0), VerticalContentAlignment = VerticalAlignment.Center,
            Text = LifelineWatchMath.ClampMinutes(settings.LifelineAutoSaveMinutes).ToString(System.Globalization.CultureInfo.CurrentCulture),
            IsEnabled = settings.LifelineAutoSave,
        };
        AutomationProperties.SetName(minutes, "Minutes between saves");
        AutomationProperties.SetHelpText(minutes, $"From {LifelineWatchMath.MinMinutes} to {LifelineWatchMath.MaxMinutes} minutes; {LifelineWatchMath.DefaultMinutes} is the default.");
        var unit = Brand.Text("minutes");
        unit.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(save);
        row.Children.Add(minutes);
        row.Children.Add(unit);
        section.Children.Add(row);

        var note = Brand.Text("", Brand.K.Muted, 11);
        note.Margin = new Thickness(0, 6, 0, 0);
        AutomationProperties.SetLiveSetting(note, AutomationLiveSetting.Polite);
        section.Children.Add(note);

        var syncRow = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        const string syncLabel = "Synchronize with central by itself every";
        var sync = new CheckBox { Content = Brand.Text(syncLabel), VerticalAlignment = VerticalAlignment.Center, IsChecked = settings.LifelineAutoSync };
        AutomationProperties.SetName(sync, syncLabel + " so many minutes");
        var syncMinutes = new TextBox
        {
            Width = 48, MinHeight = 26, Margin = new Thickness(6, 0, 6, 0), VerticalContentAlignment = VerticalAlignment.Center,
            Text = LifelineWatchMath.ClampSyncMinutes(settings.LifelineAutoSyncMinutes).ToString(System.Globalization.CultureInfo.CurrentCulture),
            IsEnabled = settings.LifelineAutoSync,
        };
        AutomationProperties.SetName(syncMinutes, "Minutes between synchronizes");
        AutomationProperties.SetHelpText(syncMinutes, $"From {LifelineWatchMath.MinSyncMinutes} to {LifelineWatchMath.MaxSyncMinutes} minutes; {LifelineWatchMath.DefaultSyncMinutes} is the default.");
        var syncUnit = Brand.Text("minutes");
        syncUnit.VerticalAlignment = VerticalAlignment.Center;
        syncRow.Children.Add(sync);
        syncRow.Children.Add(syncMinutes);
        syncRow.Children.Add(syncUnit);
        section.Children.Add(syncRow);

        var syncNote = Brand.Text("", Brand.K.Muted, 11);
        syncNote.Margin = new Thickness(0, 6, 0, 0);
        AutomationProperties.SetLiveSetting(syncNote, AutomationLiveSetting.Polite);
        section.Children.Add(syncNote);

        void Keep()
        {
            var syncValid = int.TryParse(syncMinutes.Text.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.CurrentCulture, out var m)
                            && m >= LifelineWatchMath.MinSyncMinutes && m <= LifelineWatchMath.MaxSyncMinutes;
            syncMinutes.IsEnabled = sync.IsChecked == true;
            var typed = minutes.Text.Trim();
            var valid = int.TryParse(typed, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.CurrentCulture, out var n)
                        && n >= LifelineWatchMath.MinMinutes && n <= LifelineWatchMath.MaxMinutes;
            minutes.IsEnabled = save.IsChecked == true;
            try
            {
                // A fresh read, so nothing else in the settings is written over.
                var now = Settings.AgentSettings.Load();
                now.LifelineWarnings = warn.IsChecked == true;
                now.LifelineAutoSave = save.IsChecked == true;
                if (valid) now.LifelineAutoSaveMinutes = n;
                now.LifelineAutoSync = sync.IsChecked == true;
                if (syncValid) now.LifelineAutoSyncMinutes = m;
                now.Save();
                LifelineWatch.ReadSettings();
                var every = LifelineWatchMath.ClampMinutes(now.LifelineAutoSaveMinutes);
                note.Text = !valid
                    ? $"Type a whole number of minutes from {LifelineWatchMath.MinMinutes} to {LifelineWatchMath.MaxMinutes}. Until then it stays {every}."
                    : LifelineWatchMath.About(now.LifelineAutoSave, every);
                var syncEvery = LifelineWatchMath.ClampSyncMinutes(now.LifelineAutoSyncMinutes);
                syncNote.Text = !syncValid
                    ? $"Type a whole number of minutes from {LifelineWatchMath.MinSyncMinutes} to {LifelineWatchMath.MaxSyncMinutes}. Until then it stays {syncEvery}."
                    : LifelineWatchMath.AboutSync(now.LifelineAutoSync, syncEvery);
            }
            catch (Exception ex) { note.Text = "This couldn't be kept: " + ex.Message; }
        }

        note.Text = LifelineWatchMath.About(settings.LifelineAutoSave, LifelineWatchMath.ClampMinutes(settings.LifelineAutoSaveMinutes));
        syncNote.Text = LifelineWatchMath.AboutSync(settings.LifelineAutoSync, LifelineWatchMath.ClampSyncMinutes(settings.LifelineAutoSyncMinutes));
        sync.Click += (_, _) => Keep();
        syncMinutes.LostFocus += (_, _) => Keep();
        syncMinutes.TextChanged += (_, _) => { if (syncMinutes.IsKeyboardFocused) Keep(); };
        warn.Click += (_, _) => Keep();
        save.Click += (_, _) => Keep();
        minutes.LostFocus += (_, _) => Keep();
        minutes.TextChanged += (_, _) => { if (minutes.IsKeyboardFocused) Keep(); };
        return section;
    }

    /// <summary>The open model: its title, path and central.</summary>
    private sealed record Target(string Title, string Path, string Central);

    private static async Task<Target?> OpenModel()
    {
        try
        {
            return await App.Dispatcher.InvokeAsync(app =>
                app.ActiveUIDocument?.Document is { IsFamilyDocument: false } doc ? new Target(doc.Title, doc.PathName ?? "", ChangeFile.CentralOf(doc)) : null);
        }
        catch (Exception) { return null; }
    }

    /// <summary>The open model's change files, newest first, each with View and Replay (<paramref name="highlight"/>: the one offered at open).</summary>
    private async Task Fill(string? highlight)
    {
        _body.Children.Clear();
        _results.Children.Clear();
        Say("", Brand.K.Muted);
        var target = await OpenModel();
        if (target is null) { _body.Children.Add(Wrap(Brand.Text("Open a model first, then open Lifeline again."))); return; }
        var files = target.Path.Length > 0 ? ChangeFile.LeftoversFor(target.Path, target.Central) : [];
        var current = target.Path.Length > 0 ? ChangeFile.CurrentFor(target.Path) : "";
        if (File.Exists(current)) files.Add(current);
        if (highlight is not null && !files.Contains(highlight, StringComparer.OrdinalIgnoreCase)) files.Add(highlight);
        var items = files.Select(f => (File: f, Parsed: M.Read(ChangeFile.ReadLines(f)))).Where(i => i.Parsed.Any)
            .OrderByDescending(i => File.GetLastWriteTime(i.File)).Take(6).ToList();
        _body.Children.Add(Brand.Text(target.Title, Brand.K.Text, 14, bold: true));
        if (items.Count == 0) { _body.Children.Add(Wrap(Brand.Text("Nothing to bring back: no changes recorded since the model was last saved."))); return; }
        highlight ??= items[0].File;
        foreach (var (file, parsed) in items) _body.Children.Add(Row(file, parsed, target, string.Equals(file, highlight, StringComparison.OrdinalIgnoreCase)));
        await OfferUncloud(target);
    }

    /// <summary>Clouds an earlier replay drew are still in the model: said, with Remove clouds.</summary>
    private async Task OfferUncloud(Target target)
    {
        try
        {
            var clouds = await App.Dispatcher.InvokeAsync(app =>
                app.ActiveUIDocument?.Document is { } doc && string.Equals(doc.PathName ?? "", target.Path, StringComparison.OrdinalIgnoreCase) ? ChangeWhere.Clouds(doc) : 0);
            if (clouds == 0) return;
            _body.Children.Add(Wrap(Brand.Text($"{Plural(clouds, "cloud")} from an earlier replay still mark{(clouds == 1 ? "s" : "")} what wasn't done.", Brand.K.Muted, 11)));
            _body.Children.Add(CloudRow(null, target));
        }
        catch (Exception) { /* the clouds stay; nothing to offer */ }
    }

    /// <summary>What a file is, in a few words: "Since the last save", "Before the last save (saved 13:38)", "Not saved, closed 26 Oct 14:30".</summary>
    private static string Label(string file, M.Parsed parsed)
    {
        var name = Path.GetFileName(file);
        if (string.Equals(name, M.CurrentName, StringComparison.OrdinalIgnoreCase)) return "Since the last save";
        if (string.Equals(name, M.LastSaveName, StringComparison.OrdinalIgnoreCase))
            return "Before the last save" + (parsed.ClearedAt is { } when ? $" ({(parsed.ClearedBy is { Length: > 0 } by ? by.Split(' ')[0] : "saved")} {when:HH:mm})" : "");
        if (M.ReplayedTime(name) is { } was) return $"Replayed already, from {was:dd MMM HH:mm}";
        return M.LeftoverTime(name) is { } at ? $"Not saved, closed {at:dd MMM HH:mm}" : Path.GetFileNameWithoutExtension(name);
    }

    private UIElement Row(string file, M.Parsed parsed, Target target, bool primary)
    {
        var label = Label(file, parsed);
        var view = Brand.Button("View");
        AutomationProperties.SetName(view, "View " + label);
        view.Click += (_, _) => Explore(file);
        var replay = Brand.Button("Replay", primary ? Brand.Weight.Primary : Brand.Weight.Secondary);
        if (primary) replay.IsDefault = true;
        AutomationProperties.SetName(replay, "Replay " + label);
        replay.Click += async (_, _) =>
        {
            if (_busy) return;
            _busy = true;
            replay.IsEnabled = false;
            _stopButton.Visibility = System.Windows.Visibility.Visible;
            try { await Replay(file, parsed, target); }
            finally { _busy = false; replay.IsEnabled = true; _stopButton.Visibility = System.Windows.Visibility.Collapsed; }
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(view);
        buttons.Children.Add(replay);
        var text = new StackPanel();
        text.Children.Add(Brand.Text(label, Brand.K.Text, 12, bold: primary));
        text.Children.Add(Brand.Text(CountText(parsed), Brand.K.Muted, 11));
        var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right);
        row.Children.Add(buttons);
        row.Children.Add(text);
        return row;
    }

    private void Explore(string file)
    {
        try { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{file}\"") { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Say($"Couldn't open {file}: {ex.Message}", Brand.K.DangerText);
        }
    }

    /// <summary>"23 changes (14:02 to 16:40), 5 views open".</summary>
    internal static string CountText(M.Parsed p)
    {
        var parts = new List<string>();
        if (p.Elements.Count > 0)
            parts.Add(Plural(p.Elements.Count, "change") + (p.First is { } a && p.Last is { } b ? $" ({a:HH:mm} to {b:HH:mm})" : ""));
        if (p.Open.Count > 0) parts.Add($"{Plural(p.Open.Count, "view")} open");
        return string.Join(", ", parts);
    }

    // ---- Replay ---------------------------------------------------------------------------------------------------------

    private async Task Replay(string file, M.Parsed parsed, Target target)
    {
        _stop = new CancellationTokenSource();
        _results.Children.Clear();
        Say("Reading the model…", Brand.K.Muted);
        List<ChangeReplay.Step> steps;
        // What an earlier replay of this file made again is set, not made a second time; the file's kept families are next to it.
        var folder = Path.GetDirectoryName(file) ?? "";
        var outcome = new ChangeReplay.Outcome { FamiliesFolder = ChangeFile.FamiliesFolderOf(file), KeptFolder = folder, Kept = ChangeKeeper.ReadMap(folder) };
        var madeBefore = ChangeFile.ReadMade(file);
        try
        {
            var planned = await App.Dispatcher.InvokeAsync(app =>
            {
                if (app.ActiveUIDocument?.Document is not { } doc || !string.Equals(doc.PathName ?? "", target.Path, StringComparison.OrdinalIgnoreCase)) return null;
                ChangeReplay.Remember(doc, madeBefore, outcome);
                return ChangeReplay.Plan(doc, parsed, outcome);
            });
            if (planned is null) { Say($"Make {target.Title} the active model, then press Replay again.", Brand.K.DangerText); return; }
            steps = planned;
        }
        catch (Exception ex) { Say("Couldn't read the model: " + ex.Message, Brand.K.DangerText); LifelineBugs.Note("replay", "the replay couldn't plan", target.Path, ex); return; }

        var done = 0;
        var total = steps.Count;
        string? stoppedBecause = null;
        var written = outcome.MadeUnique.Count;
        // Small chunks, each one short Revit call, so Revit stays responsive and Stop and the count work between them.
        async Task Play(List<ChangeReplay.Step> list, string saying)
        {
            var size = M.ReplayChunk;
            for (var i = 0; i < list.Count;)
            {
                if (_stop!.IsCancellationRequested) { stoppedBecause = "you pressed Stop"; break; }
                var chunk = list.Skip(i).Take(size).ToList();
                Say($"{saying} {done} of {total}: {M.Describe(chunk[0].Line)}", Brand.K.Muted);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var why = await App.Dispatcher.InvokeAsync(app =>
                    {
                        if (app.ActiveUIDocument?.Document is not { } doc || !string.Equals(doc.PathName ?? "", target.Path, StringComparison.OrdinalIgnoreCase))
                            return "another model became the active one";
                        if (doc.IsModifiable) return "a change is being made in the model (finish it or press Esc)";
                        ChangeReplay.Apply(doc, chunk, outcome);
                        return null;
                    });
                    if (why is not null) { stoppedBecause = why; break; }
                }
                catch (Exception ex) { stoppedBecause = ex.Message; LifelineBugs.Note("replay", "the replay stopped", target.Path, ex); break; }
                // Every step of the chunk is done before the next chunk starts where this one ended (never further on).
                i += chunk.Count;
                done += chunk.Count;
                size = M.NextChunk(chunk.Count, clock.Elapsed);
                // What was made so far is remembered next to the file: a replay stopped here can be played again.
                if (outcome.MadeUnique.Count != written) { written = outcome.MadeUnique.Count; ChangeFile.WriteMade(file, outcome.MadeUnique); }
            }
        }
        await Play(steps, "Replaying…");
        // What Revit refused is tried once more: by now what it waited for (its view, a deletion that frees its name) is done.
        if (stoppedBecause is null && outcome.Failed.Count > 0)
        {
            var again = outcome.TakeFailed();
            total += again.Count;
            await Play(again, "Trying again what Revit refused…");
        }
        // Names that were taken while an element the file deletes was still there are set now.
        if (stoppedBecause is null && outcome.NotDone.Count > 0)
            try
            {
                await App.Dispatcher.InvokeAsync(app =>
                {
                    if (app.ActiveUIDocument?.Document is { } doc && string.Equals(doc.PathName ?? "", target.Path, StringComparison.OrdinalIgnoreCase)) ChangeReplay.Settle(doc, outcome);
                    return true;
                });
            }
            catch (Exception ex) { LifelineBugs.Note("replay", "names couldn't be set at the end", target.Path, ex); }
        ChangeFile.WriteMade(file, outcome.MadeUnique);
        // The kept-elements project a replay opened (no window) is closed again.
        if (outcome.Keeper is not null)
            try { await App.Dispatcher.InvokeAsync(_ => { ChangeKeeper.Close(outcome.Keeper); outcome.Keeper = null; return true; }); }
            catch (Exception ex) { LifelineBugs.Note("replay", "the kept-elements project couldn't be closed", target.Path, ex); }
        var opened = stoppedBecause is null ? await OpenViews(parsed, outcome, target) : 0;
        // Where each thing that wasn't done is (its view, the grids next to it, its level), for the report and the list.
        if (outcome.NotDone.Count > 0)
            try
            {
                await App.Dispatcher.InvokeAsync(app =>
                {
                    if (app.ActiveUIDocument?.Document is { } doc && string.Equals(doc.PathName ?? "", target.Path, StringComparison.OrdinalIgnoreCase)) ChangeWhere.Find(doc, outcome);
                    return true;
                });
            }
            catch (Exception ex) { LifelineBugs.Note("replay", "the places of what wasn't done couldn't be read", target.Path, ex, "where"); }
        WriteReport(file, target.Path, outcome, done, total, opened, stoppedBecause);
        // Lifeline's bug list: Revit's errors first, then what replay can't put back yet (what to build next).
        foreach (var error in outcome.Errors) LifelineBugs.Note("replay error", error, target.Path);
        foreach (var n in outcome.NotDone.Except(outcome.Errors)) LifelineBugs.Note("replay couldn't", n, target.Path, key: M.Reason(n));
        if (stoppedBecause is null) ChangeFile.MarkReplayed(file);

        var line = M.ReplaySummary(outcome.Set + outcome.Made + outcome.Deleted + outcome.Same, outcome.NotDone.Count, stoppedBecause is null ? null : $"Stopped after {done} of {total} because {stoppedBecause}. Press Replay again to carry on.");
        Say(line, stoppedBecause is null && outcome.NotDone.Count == 0 ? Brand.K.SuccessText : Brand.K.WarningText);
        ShowNotDone(outcome, target);
        // One alert, and only when something needs the user: all back is said in the window alone.
        if (outcome.NotDone.Count > 0 || stoppedBecause is not null)
            MessageBox.Show(this, line + TopReasons(outcome.NotDone), "Sketch ProMax: check the changes", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>The three commonest reasons, with counts, so a long list is understood at a glance.</summary>
    private static string TopReasons(List<string> notDone) =>
        string.Concat(M.GroupReasons(notDone, 4).Select(g => $"\n  {g.Items.Count} × {g.Reason}"));

    /// <summary>What wasn't done: one row for each reason with how many; List opens its items, each with Show (to the element, or to where it was in its view).</summary>
    private void ShowNotDone(ChangeReplay.Outcome outcome, Target target)
    {
        _results.Children.Clear();
        if (outcome.NotDone.Count == 0) return;
        _results.Children.Add(StepRow(outcome));
        _results.Children.Add(CloudRow(outcome, target));
        foreach (var (reason, items) in M.GroupReasons(outcome.NotDone))
        {
            if (items.Count == 1) { _results.Children.Add(ItemRow(outcome, items[0])); continue; }
            var list = new StackPanel { Margin = new Thickness(12, 0, 0, 0), Visibility = System.Windows.Visibility.Collapsed };
            var open = Brand.Button("List");
            AutomationProperties.SetName(open, $"List the {items.Count} items: {reason}");
            open.Click += (_, _) =>
            {
                // Filled the first time it is opened: a long list costs nothing until it is asked for.
                if (list.Children.Count == 0)
                {
                    foreach (var i in items.Take(100)) list.Children.Add(ItemRow(outcome, i));
                    if (items.Count > 100) list.Children.Add(Wrap(Brand.Text($"and {items.Count - 100} more in the report.", Brand.K.Muted, 11)));
                }
                var show = list.Visibility != System.Windows.Visibility.Visible;
                list.Visibility = show ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
                open.Content = show ? "Hide" : "List";
            };
            var text = Wrap(Brand.Text($"{items.Count} × {reason}", Brand.K.Text, 12));
            text.Margin = new Thickness(0, 0, 8, 0);
            text.VerticalAlignment = VerticalAlignment.Center;
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
            DockPanel.SetDock(open, Dock.Right);
            row.Children.Add(open);
            row.Children.Add(text);
            _results.Children.Add(row);
            _results.Children.Add(list);
        }
    }

    /// <summary>
    /// "Cloud them": a revision cloud in the model at every place something wasn't done (on a revision of their own,
    /// each with its reason as its comment), and "Remove clouds" to take them out again once they are dealt with.
    /// </summary>
    private UIElement CloudRow(ChangeReplay.Outcome? outcome, Target target)
    {
        var cloud = Brand.Button("Cloud them");
        AutomationProperties.SetName(cloud, "Draw a cloud in the model where each thing wasn't done");
        cloud.ToolTip = $"Draws a revision cloud where each thing wasn't done, on a revision named \"{M.CloudRevision}\". Remove clouds takes them out again.";
        var remove = Brand.Button("Remove clouds");
        AutomationProperties.SetName(remove, "Remove the clouds a replay drew");
        async Task<T?> InModel<T>(Func<Document, T> act) where T : struct =>
            await App.Dispatcher.InvokeAsync(app =>
                app.ActiveUIDocument?.Document is { IsModifiable: false, IsReadOnly: false } doc && string.Equals(doc.PathName ?? "", target.Path, StringComparison.OrdinalIgnoreCase) ? act(doc) : (T?)null);
        cloud.Click += async (_, _) =>
        {
            if (_busy || outcome is null) return;
            cloud.IsEnabled = false;
            try
            {
                Say("Drawing the clouds…", Brand.K.Muted);
                if (await InModel(doc => ChangeWhere.Cloud(doc, outcome)) is not { } made) { Say($"Make {target.Title} the active model (with no command running), then press Cloud them again.", Brand.K.DangerText); return; }
                Say(CloudText(made.Drawn, made.Views, made.NoPlace), made.Drawn > 0 ? Brand.K.SuccessText : Brand.K.WarningText);
                if (made.Drawn > 0) remove.Visibility = System.Windows.Visibility.Visible;
            }
            catch (Exception ex) { Say("Couldn't draw the clouds: " + ex.Message, Brand.K.DangerText); LifelineBugs.Note("replay", "the clouds couldn't be drawn", target.Path, ex, "clouds"); }
            finally { cloud.IsEnabled = true; }
        };
        remove.Click += async (_, _) =>
        {
            if (_busy) return;
            remove.IsEnabled = false;
            try
            {
                if (await InModel(ChangeWhere.Uncloud) is not { } gone) { Say($"Make {target.Title} the active model (with no command running), then press Remove clouds again.", Brand.K.DangerText); return; }
                Say(gone == 1 ? "1 cloud removed." : $"{gone} clouds removed.", Brand.K.Muted);
                remove.Visibility = System.Windows.Visibility.Collapsed;
            }
            catch (Exception ex) { Say("Couldn't remove the clouds: " + ex.Message, Brand.K.DangerText); LifelineBugs.Note("replay", "the clouds couldn't be removed", target.Path, ex, "clouds"); }
            finally { remove.IsEnabled = true; }
        };
        if (outcome is null) cloud.Visibility = System.Windows.Visibility.Collapsed;
        else remove.Visibility = System.Windows.Visibility.Collapsed;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 2) };
        row.Children.Add(cloud);
        row.Children.Add(remove);
        return row;
    }

    /// <summary>What Cloud them did, in one line.</summary>
    internal static string CloudText(int drawn, int views, int noPlace)
    {
        var rest = noPlace == 0 ? "" : $" {Plural(noPlace, "item")} {(noPlace == 1 ? "has" : "have")} no place to cloud (see the list).";
        if (drawn == 0) return "No clouds drawn: none of these has a place in a view." ;
        return $"{Plural(drawn, "cloud")} drawn in {Plural(views, "view")}, on the revision \"{M.CloudRevision}\".{rest}";
    }

    /// <summary>
    /// "Next": goes through what wasn't done one by one. Each press takes Revit to the next one (its plan or the view
    /// it is drawn in, zoomed on it, selected when it is there) and says what to do about it; Previous goes back.
    /// </summary>
    private UIElement StepRow(ChangeReplay.Outcome outcome)
    {
        var count = outcome.NotDone.Count;
        var index = -1;
        var title = Brand.Text($"Go through the {Plural(count, "thing")} left one by one: Next zooms to each and says what to do.", Brand.K.Text, 12, bold: true);
        var item = Wrap(Brand.Text("", Brand.K.Text, 12));
        var todo = Wrap(Brand.Text("", Brand.K.WarningText, 12, bold: true));
        var where = Wrap(Brand.Text("", Brand.K.Muted, 11));
        var back = Brand.Button("Previous");
        var next = Brand.Button("Next", Brand.Weight.Primary);
        AutomationProperties.SetName(next, "Next thing that wasn't done");
        AutomationProperties.SetName(back, "Previous thing that wasn't done");
        back.IsEnabled = false;
        async Task Go(bool backwards)
        {
            index = M.Step(index, count, backwards);
            if (index < 0) return;
            back.IsEnabled = count > 1;
            outcome.Place.TryGetValue(index, out var line);
            item.Text = M.StepOf(index, count) + ": " + outcome.NotDone[index];
            todo.Text = "What to do: " + M.ToDo(line, outcome.NotDone[index]);
            where.Text = outcome.Where.TryGetValue(index, out var place) ? "Where: " + place : "";
            if (line is null) { Say("Its place isn't known: look for it by hand.", Brand.K.Muted); return; }
            next.IsEnabled = back.IsEnabled = false;
            try { Say(await GoTo(line, outcome.MadeFor.TryGetValue(line.Unique ?? "", out var id) ? id : null), Brand.K.Muted); }
            finally { next.IsEnabled = true; back.IsEnabled = count > 1; }
        }
        next.Click += async (_, _) => await Go(false);
        back.Click += async (_, _) => await Go(true);
        var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
        panel.Children.Add(Wrap(title));
        panel.Children.Add(item);
        panel.Children.Add(todo);
        panel.Children.Add(where);
        panel.Children.Add(Brand.ButtonRow(back, next));
        return panel;
    }

    /// <summary>One item that wasn't done (with where it is under it), with Show when its place is known.</summary>
    private UIElement ItemRow(ChangeReplay.Outcome outcome, int i)
    {
        var text = Wrap(Brand.Text(outcome.NotDone[i], Brand.K.Text, 12));
        text.Margin = new Thickness(0, 0, 8, 0);
        text.VerticalAlignment = VerticalAlignment.Center;
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        if (outcome.Place.TryGetValue(i, out var where))
        {
            var show = Brand.Button("Show");
            AutomationProperties.SetName(show, "Show " + outcome.NotDone[i]);
            var made = outcome.MadeFor.TryGetValue(where.Unique ?? "", out var id) ? id : null;
            show.Click += async (_, _) => Say(await GoTo(where, made), Brand.K.Muted);
            DockPanel.SetDock(show, Dock.Right);
            row.Children.Add(show);
        }
        if (outcome.Where.TryGetValue(i, out var place))
        {
            var both = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Margin = new Thickness(0, 0, 8, 0);
            both.Children.Add(text);
            var placed = Brand.Text("Where: " + place, Brand.K.Muted, 11);
            placed.Margin = new Thickness(0, 0, 8, 0);
            both.Children.Add(placed);
            row.Children.Add(both);
        }
        else row.Children.Add(text);
        return row;
    }

    /// <summary>Takes Revit to what a line is about: the element (selected and shown), else its view around where it was.</summary>
    private static async Task<string> GoTo(M.Line line, ElementId? made)
    {
        try
        {
            var plan = await App.Dispatcher.InvokeAsync(app =>
            {
                if (app.ActiveUIDocument is not { } ui) return ((View? View, string Say, ElementId? Select)?)null;
                var doc = ui.Document;
                var element = made is not null ? doc.GetElement(made) : line.Unique is { } u ? doc.GetElement(u) : line.Id != 0 ? doc.GetElement(new ElementId(line.Id)) : null;
                if (element is not null && element is not View)
                {
                    // On its plan (or the view it is drawn in), then selected and zoomed on.
                    View? on = null;
                    try { on = element.ViewSpecific ? doc.GetElement(element.OwnerViewId) as View : PlanOf(doc, line) ?? PlanOf(doc, element.LevelId); } catch (Exception) { }
                    if (on is { IsTemplate: false } && on.Id != doc.ActiveView?.Id)
                    {
                        ui.RequestViewChange(on);
                        return (on, $"Selected in the model, in the view \"{on.Name}\".", element.Id);
                    }
                    ui.Selection.SetElementIds([element.Id]);
                    ZoomOn(ui, element);
                    return (null, "Selected in the model.", null);
                }
                if (element is View v) { ui.RequestViewChange(v); return (null, "Opened.", null); }
                // It isn't in the model: what the step before left selected would look like it.
                try { ui.Selection.SetElementIds([]); } catch (Exception) { }
                var view = line.View is { } vu ? doc.GetElement(vu) as View : null;
                view ??= PlanOf(doc, line);
                if (view is null || line.P is null) return (null, "Its place isn't known: look for it by hand.", null);
                ui.RequestViewChange(view);
                return (view, $"This is where it was, in the view \"{view.Name}\".", null);
            });
            if (plan is not { } p) return "Open the model first.";
            if (p.View is { } target && (p.Select is not null || line.P is not null))
            {
                await Task.Delay(700);
                await App.Dispatcher.InvokeAsync(app =>
                {
                    var ui = app.ActiveUIDocument;
                    if (ui is null) return true;
                    if (p.Select is { } select && ui.Document.GetElement(select) is { } there)
                    {
                        ui.Selection.SetElementIds([select]);
                        ZoomOn(ui, there);
                        return true;
                    }
                    if (line.P is not { } at) return true;
                    var open = ui.GetOpenUIViews().FirstOrDefault(o => o.ViewId == target.Id);
                    var c = new XYZ(at.X, at.Y, at.Z);
                    open?.ZoomAndCenterRectangle(c - new XYZ(8, 8, 8), c + new XYZ(8, 8, 8));
                    return true;
                });
            }
            return p.Say;
        }
        catch (Exception ex) { return "Couldn't go there: " + ex.Message; }
    }

    /// <summary>
    /// Zooms the active view on the element, with room around it. (Revit's own ShowElements selected it but left the
    /// view where it was when called from this window, bug 91; it is the fallback when the element has no box here.)
    /// </summary>
    private static void ZoomOn(Autodesk.Revit.UI.UIDocument ui, Element element)
    {
        try
        {
            var view = ui.Document.ActiveView;
            var open = view is null ? null : ui.GetOpenUIViews().FirstOrDefault(o => o.ViewId == view.Id);
            var box = (view is null ? null : element.get_BoundingBox(view)) ?? element.get_BoundingBox(null);
            if (open is null || box is null) { ui.ShowElements(element.Id); return; }
            var size = box.Max - box.Min;
            var pad = Math.Max(3, Math.Max(Math.Abs(size.X), Math.Max(Math.Abs(size.Y), Math.Abs(size.Z))) * 0.5);
            open.ZoomAndCenterRectangle(box.Min - new XYZ(pad, pad, pad), box.Max + new XYZ(pad, pad, pad));
        }
        catch (Exception) { try { ui.ShowElements(element.Id); } catch (Exception) { } }
    }

    /// <summary>A floor plan of the line's level, for a model element that is gone.</summary>
    private static View? PlanOf(Document doc, M.Line line) => line.LevelUnique is { } u && doc.GetElement(u) is Level level ? PlanOf(doc, level.Id) : null;

    private static View? PlanOf(Document doc, ElementId levelId)
    {
        if (doc.GetElement(levelId) is not Level level) return null;
        return new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
            .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel?.Id == level.Id);
    }

    /// <summary>Opens the views that were open (made again or not), the active one last; how many opened.</summary>
    private static async Task<int> OpenViews(M.Parsed parsed, ChangeReplay.Outcome outcome, Target target)
    {
        if (parsed.Open.Count == 0) return 0;
        var order = parsed.Open.Where(u => u != parsed.Active).Take(20).ToList();
        if (parsed.Active is { } active) order.Add(active);
        var opened = 0;
        foreach (var unique in order)
        {
            try
            {
                var ok = await App.Dispatcher.InvokeAsync(app =>
                {
                    if (app.ActiveUIDocument is not { } ui || !string.Equals(ui.Document.PathName ?? "", target.Path, StringComparison.OrdinalIgnoreCase)) return false;
                    var doc = ui.Document;
                    var view = (outcome.MadeFor.TryGetValue(unique, out var id) ? doc.GetElement(id) : doc.GetElement(unique)) as View;
                    if (view is null || view.IsTemplate) return false;
                    if (ui.ActiveView?.Id == view.Id) return true;
                    try { ui.ActiveView = view; }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { ui.RequestViewChange(view); }
                    return true;
                });
                if (ok) opened++;
            }
            catch (Exception ex) { LifelineBugs.Note("replay", "a view that was open couldn't be opened", target.Path, ex, "open views"); }
        }
        return opened;
    }

    private static void WriteReport(string file, string modelPath, ChangeReplay.Outcome outcome, int done, int total, int opened, string? stopped)
    {
        try
        {
            var report = Path.Combine(Path.GetDirectoryName(file)!, $"replay report {DateTime.Now:yyyy-MM-dd HHmmss}.log");
            var text = new StringBuilder();
            text.AppendLine($"Sketch ProMax: replay of {file}");
            text.AppendLine($"Onto: {modelPath}");
            text.AppendLine($"At: {DateTime.Now:dd MMM yyyy HH:mm}");
            text.AppendLine($"Done {done} of {total}: {outcome.Set} set back, {outcome.Made} made again, {outcome.Deleted} deleted, {outcome.Same} already right, {opened} views opened.");
            if (stopped is not null) text.AppendLine($"Stopped because {stopped}.");
            text.AppendLine();
            text.AppendLine(outcome.NotDone.Count > 0 ? "Not done (each with where it is, when that is known):" : "Nothing left to do by hand.");
            for (var i = 0; i < outcome.NotDone.Count; i++) text.AppendLine(M.ReportLine(outcome.NotDone[i], outcome.Where.TryGetValue(i, out var where) ? where : null));
            File.WriteAllText(report, text.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ---- Small things ---------------------------------------------------------------------------------------------------

    private static string Plural(int n, string word) => n == 1 ? $"1 {word}" : $"{n} {word}s";

    private static TextBlock Wrap(TextBlock text)
    {
        text.TextWrapping = TextWrapping.Wrap;
        text.Margin = new Thickness(0, 4, 0, 0);
        return text;
    }

    private void Say(string text, string key)
    {
        _result.Text = text;
        Brand.Fg(_result, key);
    }
}
