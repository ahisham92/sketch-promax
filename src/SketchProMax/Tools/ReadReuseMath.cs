using System.Security.Cryptography;
using System.Text;

namespace SketchProMax.Tools;

/// <summary>
/// The same read again on an unchanged model is answered from the last run (bug 186, 30 Dec 2026: 47 of 787 reads were the
/// same code on the same model, each holding Revit again). Only code that reads the model alone is kept: code that looks
/// at the screen, the selection, the clock, files or chance gives another answer with the model unchanged. The model's
/// version comes from ChangeTracker (raised at every change, by anyone). Pure and thread-safe (the tests compile it).
/// </summary>
internal sealed class ReadReuseMath
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(30);
    public const int Most = 200;

    private static readonly string[] Outside =
        ["uidoc", "ActiveView", "Selection", "DateTime", "Random", "Guid", "File.", "Directory", "Environment", "Process",
         "Stopwatch", "PostCommand", "Path.", "Console", "Thread", "Task."];

    /// <summary>True when the code's answer depends on the model alone, so an unchanged model gives the same answer.</summary>
    public static bool Keepable(string? code) =>
        !string.IsNullOrWhiteSpace(code) && !Outside.Any(w => code!.IndexOf(w, StringComparison.Ordinal) >= 0);

    public static string Key(string model, long version, string code)
    {
        using var sha = SHA256.Create();
        var hash = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(code))).Replace("-", "");
        return model + "|" + version + "|" + hash;
    }

    /// <summary>What a kept answer starts with.</summary>
    public const string Note = "Same code, and the model hasn't changed since it last ran: this is that run's answer; Revit wasn't read again.\n\n";

    private readonly Dictionary<string, (string Text, DateTime At)> _kept = new(StringComparer.Ordinal);

    public string? Find(string key, DateTime now)
    {
        lock (_kept)
        {
            if (!_kept.TryGetValue(key, out var k)) return null;
            if (now - k.At > KeepFor || now < k.At) { _kept.Remove(key); return null; }
            return k.Text;
        }
    }

    /// <summary>Keeps an answer, unless the model changed while the code ran (<paramref name="keyAfter"/> differs).</summary>
    public void Keep(string key, string keyAfter, string text, DateTime now)
    {
        if (key != keyAfter) return;
        lock (_kept)
        {
            if (_kept.Count >= Most)
                foreach (var old in _kept.OrderBy(kv => kv.Value.At).Take(_kept.Count - Most + 1).Select(kv => kv.Key).ToList()) _kept.Remove(old);
            _kept[key] = (text, now);
        }
    }
}
