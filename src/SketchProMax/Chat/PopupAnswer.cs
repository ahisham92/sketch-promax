namespace SketchProMax.Chat;

/// <summary>
/// The answer Sketch ProMax gives a Revit pop-up that its own work raised (Revit.UnattendedDialogs), so a chat job never
/// stops to wait for a click: "I don't want it to stop working or depend on me on the pop ups" (30 Dec 2026, after a job's
/// test edit of two blinding floors failed and Revit asked whether to discard it; the job waited until the user said Yes).
/// No Revit or WPF here (the tests compile it).
///
/// The answers are tried in order until Revit takes one (Win32 / TaskDialogResult ids: OK 1, Cancel 2, Abort 3, Yes 6,
/// No 7, Close 8, the first command link 1001):
/// - Revit asks whether to throw away an edit our work opened (a floor sketch whose commit failed): Yes / OK, so the
///   edit is left cleanly and the job carries on; that step is undone, as every refused step is (FailureGuard).
/// - The same question while an edit of the user's own was already open before our call: never discard it; Cancel / No.
/// - Anything else: Cancel where there is one (the step is undone and the worker finds another way), else No, else Close,
///   else OK; a message box by its buttons (<see cref="Autopilot.SafeResult"/>).
/// </summary>
internal static class PopupAnswer
{
    public const int Ok = 1, Cancel = 2, Abort = 3, Yes = 6, No = 7, Close = 8, FirstLink = 1001;

    /// <summary>
    /// The answers to try, best first. <paramref name="messageBoxType"/>: a message box's MB_ type, or -1 for a task
    /// dialog or another Revit dialog. <paramref name="userEditOpen"/>: an edit of the user's own was open before our call.
    /// </summary>
    public static int[] Choices(int messageBoxType, string? dialogId, string? message, bool userEditOpen)
    {
        if (AsksToDiscard(dialogId, message))
            return userEditOpen ? [Cancel, No, Close] : [Yes, Ok, FirstLink, Close];
        if (messageBoxType >= 0) return [Autopilot.SafeResult(messageBoxType)];
        return [Cancel, No, Close, Ok];
    }

    /// <summary>True for "discard / lose / throw away the edit or sketch" questions, by the dialog's id or its English text.</summary>
    public static bool AsksToDiscard(string? dialogId, string? message)
    {
        var id = dialogId ?? "";
        if (id.IndexOf("Discard", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        var m = message ?? "";
        if (m.Length == 0) return false;
        bool Has(string word) => m.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0;
        return Has("discard") || Has("throw away") || Has("abandon") ||
               ((Has("lose") || Has("lost") || Has("quit") || Has("exit") || Has("leave")) &&
                (Has("edit") || Has("sketch") || Has("change")));
    }

    /// <summary>What an answer reads as, for the log and the job.</summary>
    public static string Name(int result) => result switch
    {
        Ok => "OK", Cancel => "Cancel", Abort => "Abort", Yes => "Yes", No => "No", Close => "Close",
        >= FirstLink and < FirstLink + 10 => $"option {result - FirstLink + 1}",
        _ => result.ToString(),
    };

    /// <summary>The line the job (and the log) hears: what Revit asked, and what was answered.</summary>
    public static string Line(string what, int result, bool userEditOpen, bool discard) =>
        $"Revit asked \"{what}\": Sketch ProMax answered {Name(result)}" +
        (discard && !userEditOpen ? " (it was this step's own edit, which is undone; nothing of the user's was touched)." :
         discard ? " (an edit the user had open was kept, not discarded)." : ".");
}
