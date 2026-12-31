using Autodesk.Revit.DB;

namespace SketchProMax.Tools;

/// <summary>
/// What copy_sheet_from_berth and copy_sheet_like made, per model (by UniqueId), so a later run never takes it for part
/// of a finished example. The first real runs (31 Dec 2026) read a shared parent plan's lines that earlier runs had made
/// and copied them again, doubling them on every run. Kept in memory and in a small file per model, so it lasts across
/// Revit sessions.
/// </summary>
internal static class SheetCopyLedger
{
    private static readonly Dictionary<string, HashSet<string>> Models = new(StringComparer.OrdinalIgnoreCase);

    private static string Key(Document doc) => string.IsNullOrEmpty(doc.PathName) ? doc.Title : doc.PathName;

    private static string FileOf(string key)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(key.ToUpperInvariant()))).Replace("-", "").Substring(0, 16);
        return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SketchProMax", "copy-sheet", $"made-{hash}.txt");
    }

    private static HashSet<string> Of(Document doc)
    {
        var key = Key(doc);
        lock (Models)
        {
            if (Models.TryGetValue(key, out var set)) return set;
            set = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var file = FileOf(key);
                if (System.IO.File.Exists(file)) foreach (var line in System.IO.File.ReadAllLines(file)) if (line.Trim().Length > 0) set.Add(line.Trim());
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
            return Models[key] = set;
        }
    }

    /// <summary>True when this tool made the element in an earlier run (or earlier in this one).</summary>
    public static bool Made(Document doc, string uniqueId)
    {
        var set = Of(doc);
        lock (Models) return set.Contains(uniqueId);
    }

    /// <summary>Notes what was made, in memory at once and in the model's file.</summary>
    public static void Add(Document doc, IEnumerable<string> uniqueIds)
    {
        var set = Of(doc);
        var added = new List<string>();
        lock (Models) foreach (var id in uniqueIds) if (set.Add(id)) added.Add(id);
        if (added.Count == 0) return;
        try
        {
            var file = FileOf(Key(doc));
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
            System.IO.File.AppendAllLines(file, added);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
    }
}
