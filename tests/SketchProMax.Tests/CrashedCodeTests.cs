using System.Text.Json;
using SketchProMax.Revit;

/// <summary>Code that closed Revit (bug 139): remembered at the next start, refused if sent again, the chat told once, and whole-model scans held once.</summary>
internal static class CrashedCodeTests
{
    public static void Run(Action<string, bool, string> check)
    {
        var folder = Path.Combine(Path.GetTempPath(), "spm-crashed-" + Guid.NewGuid().ToString("N"));
        CrashedCode.FolderOverride = folder;
        RunningCall.FolderOverride = folder;
        CrashedCode.ResetForTest();
        try
        {
            // The scan that closed Revit on 29 Nov 2026, in short.
            const string scan = "var all = new FilteredElementCollector(doc).WhereElementIsNotElementType().ToElements();\n" +
                                "foreach (var e in all) foreach (Parameter p in e.Parameters) if (p.StorageType == StorageType.String) hits.Add(p.AsString());\n" +
                                "foreach (var vs in new FilteredElementCollector(doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>()) { var t = vs.GetTableData(); /* … */ vs.GetCellText(SectionType.Body, 0, 0); }";
            check("crashed code: the same code gives the same key whatever its line endings",
                CrashedCode.Key(scan) == CrashedCode.Key(scan.Replace("\n", "\r\n  ")), "");

            var args = new Dictionary<string, JsonElement> { ["code"] = JsonSerializer.SerializeToElement(scan) };
            RunningCall.Enabled = true;
            RunningCall.Begin("the chat", "run_revit_query_code", "Big model", args);
            var self = System.Diagnostics.Process.GetCurrentProcess().Id;
            var left = RunningCall.FileOf(self);
            var gone = RunningCall.FileOf(999_999_139);
            File.Copy(left, gone, true);
            RunningCall.Clear();
            check("crashed code: a test's recovery remembers nothing", RunningCall.Recover(1, _ => false).Count == 1 && CrashedCode.TakeNote() is null && CrashedCode.Refusal("run_revit_query_code", scan) is null, "");

            RunningCall.Begin("the chat", "run_revit_query_code", "Big model", args);
            File.Copy(left, gone, true);
            RunningCall.Clear();
            RunningCall.Recover(1, _ => false, CrashedCode.Remember);
            var refusal = CrashedCode.Refusal("run_revit_query_code", scan.Replace("\n", "\r\n")) ?? "";
            check("crashed code: the code Revit closed during is refused when sent again", refusal.StartsWith("Not run: this exact code closed Revit"), refusal);
            check("crashed code: other code still runs", CrashedCode.Refusal("run_revit_query_code", "return 1;") is null, "");
            var note = CrashedCode.TakeNote() ?? "";
            check("crashed code: the chat is told once that Revit closed during the call", note.Contains("Revit closed by itself while run_revit_query_code") && note.Contains("Big model") && CrashedCode.TakeNote() is null, note);

            // Bug 168: a learned tool Revit closed during, while it changed a copied view.
            CrashedCode.ResetForTest();
            var viewArgs = new Dictionary<string, JsonElement> { ["src_view_id"] = JsonSerializer.SerializeToElement(1001), ["dst_view_id"] = JsonSerializer.SerializeToElement(2002) };
            RunningCall.Begin("the chat", "reannotate_copy_sample", "Sample quay", viewArgs);
            File.Copy(left, gone, true);
            RunningCall.Clear();
            RunningCall.Recover(1, _ => false, CrashedCode.Remember);
            var viewNote = CrashedCode.TakeNote() ?? "";
            check("crashed view: the chat is told which views Revit closed on, and not to go back", viewNote.Contains("2002") && viewNote.Contains("Don't go back"), viewNote);
            var again = CrashedCode.ViewRefusal("reannotate_copy_sample", "Sample quay", new Dictionary<string, JsonElement> { ["dst_view_id"] = JsonSerializer.SerializeToElement(2002) }, "") ?? "";
            check("crashed view: a call changing that view after the restart is held", again.StartsWith("Not run: Revit closed") && again.Contains("user_asked_retry"), again);
            check("crashed view: another tool changing it is held too", CrashedCode.ViewRefusal("add_spot_elevations", "Sample quay", new Dictionary<string, JsonElement> { ["view_id"] = JsonSerializer.SerializeToElement(2002) }, "") is not null, "");
            check("crashed view: the source view it copied from is not held", CrashedCode.ViewRefusal("add_spot_elevations", "Sample quay", new Dictionary<string, JsonElement> { ["view_id"] = JsonSerializer.SerializeToElement(1001) }, "") is null, "");
            check("crashed view: code naming that view is held", CrashedCode.ViewRefusal("run_revit_code", "Sample quay", new Dictionary<string, JsonElement>(), "doc.GetElement(new ElementId(2002))") is not null, "");
            check("crashed view: other views run", CrashedCode.ViewRefusal("reannotate_copy_sample", "Sample quay", new Dictionary<string, JsonElement> { ["dst_view_id"] = JsonSerializer.SerializeToElement(3003) }, "") is null, "");
            check("crashed view: another model runs", CrashedCode.ViewRefusal("reannotate_copy_sample", "Other model", new Dictionary<string, JsonElement> { ["dst_view_id"] = JsonSerializer.SerializeToElement(2002) }, "") is null, "");
            check("crashed view: the user asking in words runs it", CrashedCode.ViewRefusal("reannotate_copy_sample", "Sample quay", new Dictionary<string, JsonElement> { ["dst_view_id"] = JsonSerializer.SerializeToElement(2002), ["user_asked_retry"] = JsonSerializer.SerializeToElement(true) }, "") is null, "");
            check("crashed view: the hold ends after three days", CrashedCode.ViewRefusal("reannotate_copy_sample", "Sample quay", new Dictionary<string, JsonElement> { ["dst_view_id"] = JsonSerializer.SerializeToElement(2002) }, "", DateTime.Now.AddDays(4)) is null, "");

            CrashedCode.ResetForTest();
            var held = CrashedCode.WholeModelScan("run_revit_query_code", scan) ?? "";
            check("whole-model scan: every parameter of every element and every schedule cell is held once", held.StartsWith("Not run yet") && held.Contains("every cell of every schedule"), held);
            check("whole-model scan: sent again, it runs", CrashedCode.WholeModelScan("run_revit_query_code", scan) is null, "");
            const string narrow = "foreach (var e in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Sheets).WhereElementIsNotElementType()) foreach (Parameter p in e.Parameters) { }";
            check("whole-model scan: a collector narrowed to one category is not held", CrashedCode.WholeModelScan("run_revit_query_code", narrow) is null, "");
            const string inView = "foreach (var e in new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType()) foreach (Parameter p in e.Parameters) { }";
            check("whole-model scan: a collector of one view is not held", CrashedCode.WholeModelScan("run_revit_query_code", inView) is null, "");
            const string noParams = "return new FilteredElementCollector(doc).WhereElementIsNotElementType().GetElementCount();";
            check("whole-model scan: counting every element is not held", CrashedCode.WholeModelScan("run_revit_query_code", noParams) is null, "");
            check("whole-model scan: other tools are never held", CrashedCode.WholeModelScan("query_elements", scan) is null, "");
        }
        finally
        {
            RunningCall.Clear();
            RunningCall.FolderOverride = null;
            CrashedCode.FolderOverride = null;
            CrashedCode.ResetForTest();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }
}
