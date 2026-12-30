using System.Text.RegularExpressions;

namespace SketchProMax.Tools;

/// <summary>
/// The folders a code step writes to, made before it runs (bug 190, 30 Dec 2026: two checks did all their reading, held
/// Revit 11-21 s, then failed at the last line with DirectoryNotFoundException because their job's work folder,
/// ...\chat\work\job23_..., or ...\Documents\SketchProMax\job15, didn't exist; each was run again). Only literal paths
/// in the user's own folders are made: a file path makes its folder, and a folder path under a SketchProMax folder is
/// made itself. Pure (the tests compile it).
/// </summary>
internal static class WorkFolderMath
{
    // "C:\..." and @"C:\...", in plain (doubled backslashes) and verbatim strings.
    private static readonly Regex Literal = new("@?\"([A-Za-z]:(?:\\\\\\\\|\\\\|/)[^\"\\r\\n<>|*?]*)\"", RegexOptions.Compiled);

    /// <summary>The folders to make for <paramref name="code"/>, given the user's home folder.</summary>
    public static List<string> Folders(string? code, string home)
    {
        var found = new List<string>();
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(home)) return found;
        var root = home.TrimEnd('\\', '/') + "\\";
        foreach (Match m in Literal.Matches(code))
        {
            var verbatim = m.Value.StartsWith("@", StringComparison.Ordinal);
            var path = (verbatim ? m.Groups[1].Value : m.Groups[1].Value.Replace("\\\\", "\\")).Replace('/', '\\').TrimEnd('\\');
            if (path.IndexOf("\\..", StringComparison.Ordinal) >= 0) continue;
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            var last = path.Substring(path.LastIndexOf('\\') + 1);
            string folder;
            if (Regex.IsMatch(last, @"\.[A-Za-z0-9]{1,5}$")) folder = path.Substring(0, path.LastIndexOf('\\'));
            else if (path.IndexOf("\\SketchProMax\\", StringComparison.OrdinalIgnoreCase) >= 0) folder = path;
            else continue;
            if (folder.Length <= root.Length - 1 || found.Contains(folder, StringComparer.OrdinalIgnoreCase)) continue;
            found.Add(folder);
        }
        return found;
    }

    /// <summary>As <see cref="Folders(string?, string)"/>, for the code and the text values it is given (a learned tool's folder or out_tsv).</summary>
    public static List<string> Folders(string? code, IEnumerable<string?> values, string home)
    {
        var text = (code ?? "") + "\n" + string.Join("\n", values.Where(v => !string.IsNullOrEmpty(v) && v!.IndexOf('"') < 0).Select(v => "@\"" + v + "\""));
        return Folders(text, home);
    }
}

/// <summary>
/// The same picture again of an unchanged model is answered from the last export (bug 190, 30 Dec 2026: 60 of 322
/// pictures were the same view with the same options; an export held Revit 30-110 s). Only exports are kept: a screen
/// grab shows the screen, which changes without the model. Pure and thread-safe (the tests compile it).
/// </summary>
internal sealed class PictureReuseMath
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(30);
    public const int Most = 24;

    public const string Note = "Same picture, and the model hasn't changed since it was exported: this is that export; Revit wasn't asked again. ";

    private readonly Dictionary<string, (string Text, byte[] Png, DateTime At)> _kept = new(StringComparer.Ordinal);

    public static string Key(string model, long version, string arguments) => model + "|" + version + "|" + arguments;

    public (string Text, byte[] Png)? Find(string key, DateTime now)
    {
        lock (_kept)
        {
            if (!_kept.TryGetValue(key, out var k)) return null;
            if (now - k.At > KeepFor || now < k.At) { _kept.Remove(key); return null; }
            return (k.Text, k.Png);
        }
    }

    /// <summary>Keeps an export, unless the model changed while it ran (<paramref name="keyAfter"/> differs).</summary>
    public void Keep(string key, string keyAfter, string text, byte[] png, DateTime now)
    {
        if (key != keyAfter || png.Length == 0) return;
        lock (_kept)
        {
            if (_kept.Count >= Most)
                foreach (var old in _kept.OrderBy(kv => kv.Value.At).Take(_kept.Count - Most + 1).Select(kv => kv.Key).ToList()) _kept.Remove(old);
            _kept[key] = (text, png, now);
        }
    }

    public int Count { get { lock (_kept) return _kept.Count; } }
}
