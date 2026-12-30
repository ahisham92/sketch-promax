using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;

namespace SketchProMax.Revit;

/// <summary>
/// The dialogs Revit shows during Sketch ProMax's own work on Revit's thread (a chat job's tool or code call) are answered
/// as they appear, so no job waits on a click, whether or not the user is at the PC (30 Dec 2026: "I don't want it to stop
/// working or depend on me on the pop ups"; before, only an autopilot or away mode answered them). The answer
/// (<see cref="Chat.PopupAnswer"/>) keeps the job going: our own failed edit is discarded (that step is undone), anything
/// else gets Cancel, else No, else Close, else OK; an edit the user had open before our call is never discarded. What
/// Revit asked and what was answered goes in the call's result, so the worker knows (<see cref="TakeAnswered"/>), and in
/// the activity log.
///
/// Always answered, whatever runs, with Synchronize with central (bug 168, the user's rule "synchronize by yourself
/// always"): Revit's timed "Changes Not Synchronized with Central" reminder (<see cref="Chat.PopupAnswer.AsksToSyncOnClose"/>)
/// and the question when a local copy of a central model closes with changes (<see cref="Chat.PopupAnswer.AsksToSaveOnClose"/>).
///
/// Never touched otherwise: a dialog of the user's own command (Synchronize with Central, Link Revit, closing a view or Revit),
/// which runs outside our work (standing rule: Sketch ProMax never blocks or cancels a Revit command; on 31 Oct 2026 a run
/// that carried on after Revit was opened again cancelled every one of them); and the dialogs other parts answer or must
/// leave showing: the Location Position Changed prompt (<see cref="PositionPrompt"/>), "Unable to Access the Model"
/// (<see cref="CentralAccess"/>, Revit retries while it shows) and a model opening's own dialogs (<see cref="ModelOpener"/>;
/// left to the user unless nobody is there).
/// </summary>
internal static class UnattendedDialogs
{
    private static readonly object Gate = new();
    private static readonly List<string> Answered = [];
    private static bool _userEditOpen;
    private static string _who = "";

    public static void Watch(UIApplication app)
    {
        try { app.DialogBoxShowing += OnDialog; } catch (Exception) { }
    }

    /// <summary>This core stops: a newer one watches instead (an older handler left behind would keep answering).</summary>
    public static void Unwatch(UIApplication app)
    {
        try { app.DialogBoxShowing -= OnDialog; } catch (Exception) { }
    }

    /// <summary>
    /// A tool call starts on Revit's thread: what earlier calls answered is forgotten, and whether the model was already
    /// in an edit (a transaction or sketch the user has open) is noted, so that edit is never discarded for us.
    /// </summary>
    public static void BeginCall(Document? doc, string who = "")
    {
        bool open;
        try { open = doc is { IsModifiable: true }; } catch (Exception) { open = false; }
        lock (Gate)
        {
            Answered.Clear();
            _userEditOpen = open;
            _who = who;
        }
    }

    /// <summary>"Job 2 (Robin)" for a parallel job's key, "" for the main chat or Claude.</summary>
    public static string Who(string? jobKey)
    {
        try
        {
            if (string.IsNullOrEmpty(jobKey) || Chat.JobBoard.IsChatKey(jobKey)) return "";
            if (Chat.ChatJobs.BoardFor(jobKey)?.FindKey(jobKey) is not { } job) return "";
            var name = job.Worker >= 0 ? Chat.JobBoard.WorkerName(job.Worker) : null;
            return $"Job {job.Number}" + (name is { Length: > 0 } ? $" ({name})" : "");
        }
        catch (Exception) { return ""; }
    }

    /// <summary>A run of work starts (<see cref="FailureGuard.Run"/>): earlier answers are forgotten.</summary>
    public static void Forget()
    {
        lock (Gate) Answered.Clear();
    }

    /// <summary>The lines for the dialogs answered since <see cref="BeginCall"/>, and forgets them.</summary>
    public static List<string> TakeAnswered()
    {
        lock (Gate)
        {
            var lines = Answered.ToList();
            Answered.Clear();
            return lines;
        }
    }

    /// <summary>
    /// Answers Revit's "Changes Not Synchronized with Central" with "Synchronize with central" (at most
    /// <see cref="Chat.PopupAnswer.SyncTries"/> times a model in 10 minutes, so a central model that can't be reached doesn't
    /// hold Revit in a loop). It doesn't block or cancel the close: the close carries on, after the sync. The 15-minute gap of
    /// auto sync (bug 161) is not touched: this sync is the one Revit itself asks for before the model closes.
    /// </summary>
    /// <summary>The open model whose file is <paramref name="file"/> when it is a local copy of a central model, else null.</summary>
    private static string? LocalOfCentral(object? sender, string file)
    {
        try
        {
            if (file.Length == 0 || sender is not UIApplication app) return null;
            foreach (Document doc in app.Application.Documents)
            {
                var name = "";
                try { name = System.IO.Path.GetFileName(doc.PathName ?? ""); } catch (Exception) { }
                if (!string.Equals(name, file, StringComparison.OrdinalIgnoreCase) && !string.Equals(doc.Title + ".rvt", file, StringComparison.OrdinalIgnoreCase)) continue;
                return doc.IsWorkshared && !doc.IsDetached && !doc.IsLinked && !doc.IsFamilyDocument ? file : null;
            }
        }
        catch (Exception) { }
        return null;
    }

    private static void SyncOnClose(object? sender, TaskDialogShowingEventArgs e, string model)
    {
        if (model.Length == 0)
            try { model = (sender as UIApplication)?.ActiveUIDocument?.Document?.Title ?? ""; } catch (Exception) { }
        var what = e.Message is { Length: > 0 } m ? Chat.JobBoard.OneLine(m, 160) : e.DialogId ?? "";
        var id = e.DialogId ?? "";
        if (!Chat.PopupAnswer.TakeSyncTry(model, DateTime.Now))
        {
            try { Tools.ActivityLog.Note("popup_left", $"Revit asked \"{what}\" ({id}) again after {Chat.PopupAnswer.SyncTries} syncs that didn't go through; it waits for a click (nothing was dropped)."); }
            catch (Exception) { }
            return;
        }
        bool taken;
        try { taken = e.OverrideResult(Chat.PopupAnswer.SyncWithCentral); } catch (Exception) { taken = false; }
        var on = model.Length > 0 ? model + ": " : "";
        var line = taken
            ? on + $"Revit asked \"{what}\": Sketch ProMax answered Synchronize with central, so the changes are in central and the work carried on."
            : on + $"Revit asked \"{what}\" ({id}); Synchronize with central wasn't taken, so it waits for a click.";
        if (taken)
        {
            if (Chat.Autopilot.Unattended) Chat.Autopilot.Log(Chat.AutopilotEntry.Popup, line);
            else if (Chat.Away.On) Chat.Away.Note(line);
        }
        try { Tools.ActivityLog.Note(taken ? "popup_answered" : "popup_left", line + (id.Length > 0 ? $" [{id}]" : "")); } catch (Exception) { }
    }

    private static void OnDialog(object? sender, DialogBoxShowingEventArgs e)
    {
        try
        {
            // "Changes Not Synchronized with Central" is answered with Synchronize, always (bug 168, the user's rule:
            // "synchronize by yourself always"): the close goes on, with the changes in central, never dropped.
            if (e is TaskDialogShowingEventArgs reminder && Chat.PopupAnswer.AsksToSyncOnClose(reminder.DialogId, reminder.Message))
            {
                SyncOnClose(sender, reminder, Chat.PopupAnswer.ModelIn(reminder.Message));
                return;
            }
            // Closing a local copy of a central model with changes: Synchronize with central too, never Save locally or
            // Do not save; any other model's close question is left to the user (its links differ).
            if (e is TaskDialogShowingEventArgs closing && Chat.PopupAnswer.AsksToSaveOnClose(closing.DialogId, closing.Message))
            {
                if (LocalOfCentral(sender, Chat.PopupAnswer.ModelIn(closing.Message)) is { } file) SyncOnClose(sender, closing, file);
                return;
            }
            // Only while our work runs on Revit's thread: the user's own commands' dialogs show as usual.
            if (App.Dispatcher is not { IsRunning: true }) return;
            var unattended = Chat.Autopilot.Unattended || Chat.Away.On;
            var type = e is MessageBoxShowingEventArgs box ? box.DialogType : -1;
            var said = e switch
            {
                TaskDialogShowingEventArgs task => task.Message,
                MessageBoxShowingEventArgs message => message.Message,
                _ => "",
            };
            var id = e.DialogId ?? "";
            if (PositionPrompt.Is(id, said) || CentralAccess.IsUnavailable(said) || ModelOpener.Answer(id) is not null) return;
            if (ModelOpener.Opening > 0 && !unattended) return;

            bool userEdit;
            string who;
            lock (Gate) { userEdit = _userEditOpen; who = _who; }
            var discard = Chat.PopupAnswer.AsksToDiscard(id, said);
            int? taken = null;
            foreach (var answer in Chat.PopupAnswer.Choices(type, id, said, userEdit))
            {
                if (!e.OverrideResult(answer)) continue;
                taken = answer;
                break;
            }
            var what = said.Trim().Length > 0 ? Chat.JobBoard.OneLine(said, 160) : id;
            if (taken is not { } result)
            {
                try { Tools.ActivityLog.Note("popup_left", (who.Length > 0 ? who + ": " : "") + $"Revit asked \"{what}\" ({id}) during Sketch ProMax's work; no answer was taken, so it waits for a click."); }
                catch (Exception) { }
                return;
            }
            var line = Chat.PopupAnswer.Line(what, result, userEdit, discard);
            lock (Gate) if (Answered.Count < 10 && !Answered.Contains(line)) Answered.Add(line);
            if (Chat.Autopilot.Unattended) Chat.Autopilot.Log(Chat.AutopilotEntry.Popup, line);
            else if (Chat.Away.On) Chat.Away.Note(line);
            // Every answer, whoever is at the PC; "Job 2 (Robin): " first when a job raised it (the "while you were away" summary reads these).
            try { Tools.ActivityLog.Note("popup_answered", (who.Length > 0 ? who + ": " : "") + line + (id.Length > 0 ? $" [{id}]" : "")); } catch (Exception) { }
        }
        catch (Exception) { /* a dialog must never fail because of us */ }
    }
}
