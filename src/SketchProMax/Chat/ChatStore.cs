using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SketchProMax.Chat;

/// <summary>
/// Chats are kept per Revit model, several per model, in %LOCALAPPDATA%\SketchProMax\chat\conversations (local to this
/// PC and user), one file each: "&lt;model hash&gt;-&lt;chat id&gt;.json". Reopening a model shows its latest chat again and
/// resumes the same Claude Code session with --resume; the history drawer lists the others. A file saved before 0.31
/// ("&lt;model hash&gt;.json", one chat per model) is read as that model's chat and renamed the next time it is saved.
/// </summary>
internal static class ChatStore
{
    private const int MaxItems = 300;

    /// <summary>Used instead of the real folder while a test runs (reset it in a finally).</summary>
    internal static string? RootOverride;

    // ClaudeCli.Folder's "conversations", spelled out so the store builds without the Claude Code code (unit tests).
    private static string Folder => RootOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SketchProMax", "chat", "conversations");

    private static string Hash(string key)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(key.ToLowerInvariant()));
        return string.Concat(hash.Take(10).Select(b => b.ToString("x2")));
    }

    private static string FileFor(Conversation conv) =>
        Path.Combine(Folder, Hash(conv.Key) + (conv.Id.Length > 0 ? "-" + conv.Id : "") + ".json");

    /// <summary>Where a chat is saved (ChatLease names the Revit window that holds it beside this file).</summary>
    internal static string PathOf(Conversation conv) => FileFor(conv);

    /// <summary>The kind a new chat gets (ChatTypes): the Settings default, which the pane keeps up to date.</summary>
    internal static volatile string NewType = ChatTypes.Coordinator;

    /// <summary>The model and effort a new chat starts on (ChatAuto; Settings, Chat tab): Automatic unless changed there.</summary>
    internal static volatile string NewModel = ChatAuto.Automatic, NewEffort = ChatAuto.Automatic;

    /// <summary>A new, empty chat for a model, of <paramref name="type"/> (the default kind when null).</summary>
    public static Conversation New(string key, string title, string? type = null) => new()
    {
        Key = key, Title = title, Id = NewId(), Type = ChatTypes.Parse(type ?? NewType),
        Model = ChatAuto.ParseModel(NewModel), Effort = ChatAuto.ParseEffort(NewEffort),
    };

    private static string NewId() => Guid.NewGuid().ToString("N").Substring(0, 12);

    /// <summary>
    /// The id a chat saved before 0.31 gets when it is moved to the new name: made from its model key, so two Revit
    /// windows moving the same file give it the same name instead of two copies.
    /// </summary>
    internal static string MigratedId(string key) => "m" + Hash("migrated\u0001" + key).Substring(0, 11);

    /// <summary>The model's latest chat (a new one when it has none).</summary>
    public static Conversation Load(string key, string title)
    {
        try
        {
            if (Directory.Exists(Folder))
            {
                var hash = Hash(key);
                bool Ours(string n) => n == hash || n.StartsWith(hash + "-", StringComparison.Ordinal);
                var files = Directory.GetFiles(Folder, hash + "*.json").Where(f => Ours(Path.GetFileNameWithoutExtension(f))).ToList();
                // A chat whose save was cut off between writing and swapping is only in its temporary file.
                files.AddRange(Directory.GetFiles(Folder, hash + "*.json.*tmp").Select(t => t.Substring(0, t.IndexOf(".json.", StringComparison.OrdinalIgnoreCase) + 5))
                    .Where(f => Ours(Path.GetFileNameWithoutExtension(f)) && !File.Exists(f)).Distinct(StringComparer.OrdinalIgnoreCase));
                // The latest by its own date (opening or switching a chat doesn't change it), not by the file's.
                if (files.Select(Read).OfType<Conversation>().OrderByDescending(c => c.Updated).FirstOrDefault() is { } saved)
                {
                    saved.Title = title;
                    return saved;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return New(key, title);
    }

    /// <summary>
    /// The items a chat keeps when it has more than <paramref name="max"/>: the oldest are dropped, but never the user's own
    /// messages (bug 141, 29 Nov 2026: a long design request was dropped from its chat after 300 items, so nothing could show
    /// later what had been asked; the user's words are small, the tool lines are not). Also how many dropped items sat
    /// before <paramref name="recallCount"/> (the items the chat's summary already covers).
    /// </summary>
    internal static (List<ChatItem> Kept, int RemovedBeforeRecall) Trim(List<ChatItem> items, int max, int recallCount)
    {
        var extra = items.Count - max;
        if (extra <= 0) return (items.ToList(), 0);
        var drop = new bool[items.Count];
        var removedBeforeRecall = 0;
        for (var i = 0; i < items.Count && extra > 0; i++)
        {
            if (items[i].Kind == "user") continue;
            drop[i] = true;
            extra--;
            if (i < recallCount) removedBeforeRecall++;
        }
        var kept = new List<ChatItem>(items.Count);
        for (var i = 0; i < items.Count; i++) if (!drop[i]) kept.Add(items[i]);
        return (kept, removedBeforeRecall);
    }

    /// <summary>The chat saved in <paramref name="file"/>, or null when it can't be read.</summary>
    public static Conversation? Read(string file)
    {
        try
        {
            if (SafeFile.Read(file) is not { } json || JsonSerializer.Deserialize<Conversation>(json) is not { } conv) return null;
            conv.Items ??= [];
            conv.File = file;
            conv.SavedItems = JsonSerializer.Serialize(conv.Items);
            conv.SavedJson = JsonSerializer.Serialize(conv);
            conv.SavedStamp = File.GetLastWriteTimeUtc(file);
            return conv;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException) { return null; }
    }

    /// <summary>Every saved chat (all models), unreadable files skipped.</summary>
    public static List<Conversation> All()
    {
        var list = new List<Conversation>();
        try
        {
            if (!Directory.Exists(Folder)) return list;
            foreach (var file in Directory.GetFiles(Folder, "*.json"))
                if (Read(file) is { } conv) list.Add(conv);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return list;
    }

    /// <summary>Every chat of one model, newest first.</summary>
    public static List<Conversation> ForModel(string key) =>
        All().Where(c => string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase)).OrderByDescending(c => c.Updated).ToList();

    /// <summary>Every saved chat as the history drawer lists it. Reads every file: call it off the UI thread.</summary>
    public static List<ChatSummary> Summaries() => All().Where(c => c.Items.Count > 0).Select(ChatHistory.Summarize).ToList();

    /// <summary>
    /// Saves a chat; a chat with nothing in it yet is not written, nor one that hasn't changed since it was read or
    /// saved. Its date moves only when its messages changed (and <paramref name="touch"/> is on), so opening, switching
    /// or closing a chat never moves it up the history; rename and pin pass touch off.
    /// </summary>
    public static void Save(Conversation conversation, bool touch = true)
    {
        if (conversation.Items.Count == 0 && conversation.SessionId.Length == 0) return;
        try
        {
            // Another Revit window with the same chat open (two locals of one central share its key) saved it since this
            // copy read it: its newer messages and questions are kept, not written over (bug 165).
            if (conversation.File.Length > 0 && conversation.SavedStamp != default && File.Exists(conversation.File)
                && File.GetLastWriteTimeUtc(conversation.File) > conversation.SavedStamp && Read(conversation.File) is { } theirs)
                MergeNewer(conversation, theirs, jobsHeldByThem: ChatLease.HeldElsewhere(conversation.File));
            if (conversation.Items.Count > MaxItems)
            {
                var (kept, removedBeforeRecall) = Trim(conversation.Items, MaxItems, conversation.RecallCount);
                // In place: the pane holds this list.
                conversation.Items.Clear();
                conversation.Items.AddRange(kept);
                conversation.RecallCount = Math.Max(0, conversation.RecallCount - removedBeforeRecall);
            }
            var items = JsonSerializer.Serialize(conversation.Items);
            var dirty = items != conversation.SavedItems;
            if (touch && dirty) conversation.Updated = DateTime.UtcNow;
            else if (conversation.Updated == default)
                conversation.Updated = conversation.File.Length > 0 && File.Exists(conversation.File) ? File.GetLastWriteTimeUtc(conversation.File) : DateTime.UtcNow;
            var legacy = conversation.Id.Length == 0 ? FileFor(conversation) : null;
            if (conversation.Id.Length == 0) conversation.Id = MigratedId(conversation.Key);
            conversation.Name = ChatHistory.NameFor(conversation);
            var file = FileFor(conversation);
            var json = JsonSerializer.Serialize(conversation);
            if (json == conversation.SavedJson && string.Equals(file, conversation.File, StringComparison.OrdinalIgnoreCase) && File.Exists(file)) return;
            SafeFile.Write(file, json);
            conversation.File = file;
            conversation.SavedStamp = File.GetLastWriteTimeUtc(file);
            conversation.SavedItems = items;
            conversation.SavedJson = json;
            if (legacy is not null && File.Exists(legacy)) File.Delete(legacy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { /* not saved: the chat still works */ }
    }

    /// <summary>
    /// Adds to <paramref name="mine"/> (in place: the pane holds its lists) the messages and questions that another copy of
    /// the same chat saved and this one doesn't have, in time order (bug 165). On 30 Dec two Revit windows on locals of one
    /// central held one chat; the window that hadn't seen the user's message with the WE drawing could save over it. What
    /// both have stays as this copy holds it. Returns how many were added.
    /// </summary>
    internal static int MergeNewer(Conversation mine, Conversation theirs, bool jobsHeldByThem = false)
    {
        // The jobs belong to the window that holds the chat (ChatLease, bug 166): a window that doesn't hold it writes the
        // holder's jobs as they are, never its own older copy (bug 167: an update in the other window dropped jobs 4 to 10).
        if (jobsHeldByThem && theirs.Jobs.Count > 0)
        {
            // Theirs, plus any job only this copy has (never dropped).
            var only = mine.Jobs.Where(j => theirs.Jobs.All(t => t.Number != j.Number)).ToList();
            mine.Jobs.Clear();
            mine.Jobs.AddRange(theirs.Jobs.Concat(only).OrderBy(j => j.Number));
        }
        else
        {
            // This window holds the jobs, but a job the other copy added while it held the chat is kept too (bug 189: after
            // an update the window that took the chat back had an older list, and jobs 31 and 32 had no window to run them).
            var newJobs = theirs.Jobs.Where(t => mine.Jobs.All(j => j.Number != t.Number)).ToList();
            if (newJobs.Count > 0)
            {
                var all = mine.Jobs.Concat(newJobs).OrderBy(j => j.Number).ToList();
                mine.Jobs.Clear();
                mine.Jobs.AddRange(all);
            }
        }
        static string Id(ChatItem i) => $"{i.Time.Ticks}|{i.Kind}|{i.Job}|{(i.Text ?? "").Length}";
        var have = new HashSet<string>(mine.Items.Select(Id), StringComparer.Ordinal);
        var added = theirs.Items.Where(i => have.Add(Id(i))).ToList();
        if (added.Count > 0)
        {
            var all = mine.Items.Concat(added).Select((item, at) => (item, at)).OrderBy(x => x.item.Time).ThenBy(x => x.at).Select(x => x.item).ToList();
            mine.Items.Clear();
            mine.Items.AddRange(all);
        }
        var asked = new HashSet<int>(mine.Questions.Select(q => q.Number));
        var questions = theirs.Questions.Where(q => asked.Add(q.Number)).ToList();
        mine.Questions.AddRange(questions);
        MergeAnswers(mine, theirs);
        if (mine.Recall.Length == 0 && theirs.Recall.Length > 0) (mine.Recall, mine.RecallCount) = (theirs.Recall, theirs.RecallCount);
        return added.Count + questions.Count;
    }

    /// <summary>
    /// A question this copy still shows as open that the other copy has answered or closed takes that answer (bug 167): on
    /// 30 Dec the user answered Q1 in one Revit window and the other window kept showing it, so it was answered twice.
    /// Returns how many changed.
    /// </summary>
    internal static int MergeAnswers(Conversation mine, Conversation theirs)
    {
        var changed = 0;
        foreach (var q in mine.Questions)
        {
            if (!q.Open || theirs.Questions.FirstOrDefault(t => t.Number == q.Number) is not { } other || other.Open) continue;
            if (other.Version != q.Version) continue; // a different question under the same number
            (q.Answer, q.AnsweredAt, q.Closed, q.Sent, q.Unclear) = (other.Answer, other.AnsweredAt, other.Closed, true, false);
            changed++;
        }
        return changed;
    }

    /// <summary>
    /// Moves every chat of model <paramref name="from"/> to model <paramref name="to"/> (an unsaved model saved to a file, a
    /// local copy's chats going to its central's; ChatModelKeys). Returns how many moved.
    /// </summary>
    public static int Rekey(string from, string to)
    {
        if (from.Length == 0 || to.Length == 0 || string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return 0;
        var moved = 0;
        try
        {
            if (!Directory.Exists(Folder)) return 0;
            var hash = Hash(from);
            foreach (var file in Directory.GetFiles(Folder, hash + "*.json"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (name != hash && !name.StartsWith(hash + "-", StringComparison.Ordinal)) continue;
                if (Read(file) is not { } conv || !string.Equals(conv.Key, from, StringComparison.OrdinalIgnoreCase)) continue;
                conv.Key = to;
                Save(conv, touch: false);
                if (string.Equals(conv.File, file, StringComparison.OrdinalIgnoreCase)) continue; // not written (empty): left as it was
                File.Delete(file);
                moved++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return moved;
    }

    /// <summary>Deletes a saved chat; false when the file couldn't be deleted.</summary>
    public static bool Delete(string file)
    {
        try
        {
            if (File.Exists(file)) File.Delete(file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
