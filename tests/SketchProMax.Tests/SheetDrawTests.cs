using System.Text.RegularExpressions;

/// <summary>
/// Bug 196 (and issue_check, submission_format before it): no built-in tool reads a sheet with a collector of the sheet's
/// view, which makes Revit draw the sheet and every view on it; SheetElements.Of finds a sheet's elements without drawing.
/// </summary>
internal static class SheetDrawTests
{
    private static readonly Regex SheetScoped = new(@"new FilteredElementCollector\(\s*\w+\s*,\s*(sheet|s|sh|viewSheet|sheetId|sheet\.Id\.Value)\s*(\.Id)?\s*\)", RegexOptions.Compiled);

    public static void Run(Action<string, bool, string> check)
    {
        var root = BuildOnTests.Root();
        var bad = new List<string>();
        foreach (var file in Directory.GetFiles(Path.Combine(root, "src", "SketchProMax"), "*.cs", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith("FieldTest", StringComparison.Ordinal)) continue; // field tests run on a detached copy, one sheet at a time
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (SheetScoped.IsMatch(lines[i])) bad.Add($"{name}:{i + 1}");
                // A view's collector inside a loop over the model's sheets draws every one of them.
                if (lines[i].Contains("foreach") && lines[i].Contains("ViewSheet"))
                    for (var j = i + 1; j < Math.Min(lines.Length, i + 14); j++)
                        if (Regex.IsMatch(lines[j], @"new FilteredElementCollector\(\s*\w+\s*,\s*\w+\.Id\s*\)")) bad.Add($"{name}:{j + 1} (in a loop over sheets)");
            }
        }
        check("sheets: no tool reads a sheet by drawing it (use SheetElements.Of)", bad.Count == 0, string.Join(", ", bad.Take(10)));
    }
}
