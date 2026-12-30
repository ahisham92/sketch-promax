using SketchProMax.Chat;

/// <summary>One Revit window runs a chat's jobs (ChatLease, bug 166), with made-up process ids, in a temporary folder.</summary>
internal static class ChatLeaseTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        check("chat lease: another running window that renewed lately holds it", ChatLease.HeldByOther(200, now.AddMinutes(-1), now, 100, true), "");
        check("chat lease: this window's own lease doesn't hold it from itself", !ChatLease.HeldByOther(100, now, now, 100, true), "");
        check("chat lease: a closed window holds nothing", !ChatLease.HeldByOther(200, now, now, 100, false), "");
        check("chat lease: a lease not renewed for 3 minutes is free", !ChatLease.HeldByOther(200, now.AddMinutes(-3), now, 100, true), "");
        check("chat lease: an empty lease is free", !ChatLease.HeldByOther(0, now, now, 100, true), "");

        var root = Path.Combine(Path.GetTempPath(), "spm-lease-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var me = ChatLease.Me;
        var alive = ChatLease.Alive;
        try
        {
            var chat = Path.Combine(root, "abc-123.json");
            var running = new HashSet<int> { 100, 200 };
            ChatLease.Alive = running.Contains;

            ChatLease.Me = 100; // window A opens the chat first
            check("chat lease: a free chat is taken", ChatLease.Take(chat, now) && File.Exists(ChatLease.FileOf(chat)), "");
            check("chat lease: the holder renews it", ChatLease.Take(chat, now.AddMinutes(1)), "");

            ChatLease.Me = 200; // window B has the same chat open
            check("chat lease: a second window can't take it", !ChatLease.Take(chat, now.AddMinutes(2)), "");
            check("chat lease: the second window sees who holds it", ChatLease.Holder(chat, now.AddMinutes(2)) == 100, ChatLease.Holder(chat, now.AddMinutes(2)).ToString());

            running.Remove(100); // window A's Revit closed without letting go
            check("chat lease: a closed holder's chat is taken over", ChatLease.Take(chat, now.AddMinutes(2)) && ChatLease.Holder(chat, now.AddMinutes(2)) == 0, "");

            ChatLease.Me = 100; running.Add(100); // A opened again: B now holds it
            check("chat lease: the old holder doesn't take it back", !ChatLease.Take(chat, now.AddMinutes(3)), "");
            check("chat lease: a frozen holder's lease runs out", ChatLease.Take(chat, now.AddMinutes(6)), "");

            ChatLease.Me = 200;
            ChatLease.Release(chat); // B letting go doesn't drop A's lease
            check("chat lease: letting go never drops another window's lease", File.Exists(ChatLease.FileOf(chat)), "");
            ChatLease.Me = 100;
            ChatLease.Release(chat);
            check("chat lease: the holder lets go when Revit closes", !File.Exists(ChatLease.FileOf(chat)), "");

            File.WriteAllText(ChatLease.FileOf(chat), "garbage");
            ChatLease.Me = 200;
            check("chat lease: an unreadable lease is free", ChatLease.Take(chat, now), "");
            check("chat lease: no chat file, no lease", !ChatLease.Take("", now) && ChatLease.Holder("") == 0, "");
        }
        finally
        {
            ChatLease.Me = me;
            ChatLease.Alive = alive;
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}
