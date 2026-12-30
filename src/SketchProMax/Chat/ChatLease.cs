using System.Diagnostics;
using System.IO;

namespace SketchProMax.Chat;

/// <summary>
/// Which Revit window a chat is live in. Two Revit windows can open the same chat: two local copies of one central
/// model share its chats, and a documentation model's window can show the working model's chat. Then both panes ran
/// the chat's jobs, so the same work was done twice on the model (bug 166, 30 Dec 2026: jobs 2 and 3 ran in
/// both windows at once and the WE job saw "another worker" probing its own sleeves). Saving both copies safely is bug 165.
///
/// The window that opens or saves a chat holds it: a small "&lt;chat file&gt;.lease" beside it names that Revit process and
/// when it last said so (the pane says so every minute). While another running Revit holds a chat, this window doesn't
/// open it as its latest chat and doesn't start or carry on its jobs. A lease whose process has ended, or
/// that wasn't renewed for <see cref="Fresh"/>, is free.
/// </summary>
internal static class ChatLease
{
    /// <summary>A holder that hasn't renewed for this long (Revit closed, frozen or crashed) no longer holds the chat.</summary>
    internal static readonly TimeSpan Fresh = TimeSpan.FromMinutes(3);

    /// <summary>This Revit process (tests set another).</summary>
    internal static int Me = Process.GetCurrentProcess().Id;

    /// <summary>Whether a process is still running (tests replace it).</summary>
    internal static Func<int, bool> Alive = pid =>
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    };

    internal static string FileOf(string chat) => chat + ".lease";

    /// <summary>
    /// The rule, without files: a lease written by <paramref name="pid"/> at <paramref name="at"/> holds the chat for
    /// someone else when that is another process, still running, that renewed within <see cref="Fresh"/>.
    /// </summary>
    internal static bool HeldByOther(int pid, DateTime at, DateTime now, int me, bool alive) =>
        pid > 0 && pid != me && alive && now - at < Fresh && at - now < Fresh;

    /// <summary>The other running Revit process that holds <paramref name="chat"/>, or 0 when it is free or this one's.</summary>
    public static int Holder(string chat, DateTime? now = null)
    {
        if (string.IsNullOrEmpty(chat)) return 0;
        try
        {
            var lease = FileOf(chat);
            if (!File.Exists(lease)) return 0;
            var parts = File.ReadAllText(lease).Split('|');
            if (parts.Length < 2 || !int.TryParse(parts[0], out var pid) || !long.TryParse(parts[1], out var ticks)) return 0;
            var at = new DateTime(ticks, DateTimeKind.Utc);
            return HeldByOther(pid, at, now ?? DateTime.UtcNow, Me, pid != Me && Alive(pid)) ? pid : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return 0; }
    }

    /// <summary>True when another running Revit window holds the chat.</summary>
    public static bool HeldElsewhere(string chat) => Holder(chat) != 0;

    /// <summary>This window holds the chat now (taken when free, renewed when already its own). False when another holds it.</summary>
    public static bool Take(string chat, DateTime? now = null)
    {
        if (string.IsNullOrEmpty(chat)) return false;
        if (Holder(chat, now) != 0) return false;
        try { SafeFile.Write(FileOf(chat), Me + "|" + (now ?? DateTime.UtcNow).Ticks); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { /* best effort */ }
        return true;
    }

    /// <summary>This window lets go of the chat (Revit closing): another window may open it at once.</summary>
    public static void Release(string chat)
    {
        if (string.IsNullOrEmpty(chat)) return;
        try
        {
            var lease = FileOf(chat);
            if (File.Exists(lease) && File.ReadAllText(lease).Split('|')[0] == Me.ToString()) File.Delete(lease);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }
}
