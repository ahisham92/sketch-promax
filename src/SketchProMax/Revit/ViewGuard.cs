using System.Text.Json;
using System.Text.RegularExpressions;

namespace SketchProMax.Revit;

/// <summary>
/// Views the chat must not keep hammering (bug 171, 30 Dec 2026: a chat-written learned tool re-annotating a copied pile
/// section kept adding spot levels whose column reference the copy had lost, and dimensions Revit called "no longer
/// parallel"; every refused try rolled back and regenerated the view again, and on one of those tries Revit closed with an
/// access violation, losing the five minutes since the last sync). Two guards, both before Revit is asked anything:
/// <list type="bullet">
/// <item>after Revit refuses a spot level that lost its reference, or a dimension that is no longer parallel, on a view, the
/// next call that would add that kind of annotation on the same view is held with "skip them and list them"
/// (<see cref="Refused"/>, <see cref="Before"/>); <c>skip_refused: true</c> says the call leaves them out and runs it;</item>
/// <item>the view ids a call names are read from its arguments (<see cref="ViewIds(string)"/>), so a call Revit closed
/// during keeps its views for <see cref="CrashedCode"/>.</item>
/// </list>
/// No Revit API, so the tests run it.
/// </summary>
internal static class ViewGuard
{
    internal const string Spot = "spot";
    internal const string Parallel = "parallel";

    /// <summary>How long a refused view stays held: a working day.</summary>
    internal static readonly TimeSpan KeepFor = TimeSpan.FromHours(12);

    private sealed record Refusal(string Model, long View, string Kind, string Tool, string Error, DateTime At);

    private static readonly object Gate = new();
    private static readonly List<Refusal> List = new();

    /// <summary>The kind of refusal a Revit message is (<see cref="Spot"/> or <see cref="Parallel"/>), or null.</summary>
    internal static string? KindOf(string error)
    {
        var e = error ?? "";
        if (e.IndexOf("does not lie on its reference", StringComparison.OrdinalIgnoreCase) >= 0
            || e.IndexOf("spot", StringComparison.OrdinalIgnoreCase) >= 0 && e.IndexOf("reference", StringComparison.OrdinalIgnoreCase) >= 0)
            return Spot;
        if (e.IndexOf("no longer parallel", StringComparison.OrdinalIgnoreCase) >= 0) return Parallel;
        return null;
    }

    // A key with "view" in its name, then a number, a numeric string or a list of them (truncated arguments too).
    private static readonly Regex ViewValue = new("\"(?<k>[^\"]*view[^\"]*)\"\\s*:\\s*(?<v>\\[[^\\]]*\\]?|\"\\d+\"|\\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Id = new(@"\d{3,}", RegexOptions.Compiled);

    /// <summary>The view ids an arguments JSON names (keys such as view_id, dst_view_id or views).</summary>
    internal static List<long> ViewIds(string? argumentsJson)
    {
        var ids = new List<long>();
        if (string.IsNullOrEmpty(argumentsJson)) return ids;
        foreach (Match m in ViewValue.Matches(argumentsJson))
        {
            // "view_template" and "viewport" name other things.
            var key = m.Groups["k"].Value.ToLowerInvariant();
            if (key.Contains("template") || key.Contains("viewport") || key.Contains("name")) continue;
            // The view copied from is only read: the refusal and the crash belong to the view being changed.
            if (key.StartsWith("src") || key.Contains("source") || key.StartsWith("from")) continue;
            foreach (Match d in Id.Matches(m.Groups["v"].Value))
                if (long.TryParse(d.Value, out var id) && !ids.Contains(id)) ids.Add(id);
        }
        return ids;
    }

    internal static List<long> ViewIds(IReadOnlyDictionary<string, JsonElement>? args)
    {
        if (args is null || args.Count == 0) return new();
        try { return ViewIds(JsonSerializer.Serialize(args)); }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException) { return new(); }
    }

    /// <summary>Whether a call says it leaves the refused annotations out.</summary>
    internal static bool Skips(IReadOnlyDictionary<string, JsonElement>? args) =>
        args is not null && args.TryGetValue("skip_refused", out var s) && (s.ValueKind == JsonValueKind.True || s.ValueKind == JsonValueKind.String && s.GetString() is "true" or "yes");

    // Code that adds each kind of annotation.
    private static readonly Regex AddsSpot = new(@"NewSpot(Elevation|Coordinate|Slope)\s*\(", RegexOptions.Compiled);
    private static readonly Regex AddsDimension = new(@"NewDimension\s*\(|\.Create\s*\(\s*doc\s*,\s*[^)]*Dimension|NewAlignment\s*\(", RegexOptions.Compiled);

    /// <summary>Whether a call can add the kind of annotation: the same tool, a tool named for it, or code that creates it.</summary>
    private static bool CanAdd(string kind, string tool, string refusedBy, string code)
    {
        if (tool == refusedBy) return true;
        if (kind == Spot && tool.IndexOf("spot", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (kind == Parallel && tool.IndexOf("dimension", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (code.Length == 0) return false;
        return kind == Spot ? AddsSpot.IsMatch(code) : AddsDimension.IsMatch(code);
    }

    /// <summary>
    /// After a call: what Revit refused on the views it named. Returns the line to add to its answer, the first time each
    /// view and kind is refused; null when nothing new was refused.
    /// </summary>
    internal static string? Refused(string model, string tool, IReadOnlyDictionary<string, JsonElement>? args, IEnumerable<string> errors, DateTime now)
    {
        var views = ViewIds(args);
        if (views.Count == 0) return null;
        var found = errors.Select(e => (Kind: KindOf(e), Error: e)).Where(k => k.Kind is not null).GroupBy(k => k.Kind!).ToList();
        if (found.Count == 0) return null;
        var lines = new List<string>();
        lock (Gate)
        {
            List.RemoveAll(r => now - r.At > KeepFor);
            foreach (var kind in found)
            foreach (var view in views)
            {
                if (List.Any(r => r.Model == model && r.View == view && r.Kind == kind.Key)) continue;
                List.Add(new Refusal(model, view, kind.Key, tool, kind.First().Error, now));
                lines.Add(kind.Key == Spot
                    ? $"Sketch ProMax: Revit refused spot levels on view {view} because they lost their reference (the element they sat on is not cut the same way in this view). Don't add them again on this view: list each one as left for the user (which element, which level) and go on with the rest."
                    : $"Sketch ProMax: Revit refused dimensions on view {view} because their references are no longer parallel in this view. Don't add them again on this view: list each one as left for the user and go on with the rest.");
            }
            if (List.Count > 500) List.RemoveRange(0, List.Count - 500);
        }
        if (lines.Count == 0) return null;
        return string.Join("\n", lines) + $"\nEvery refused try makes Revit undo and redraw the view, and on 30 Dec 2026 one of those tries closed Revit. The next call that would add them on {(views.Count == 1 ? "that view" : "those views")} is held; if it leaves them out, send it again and add skip_refused: true.";
    }

    /// <summary>Before a call that changes the model: why it is held (it would add an annotation already refused on its view). null: run it.</summary>
    internal static string? Before(string model, string tool, IReadOnlyDictionary<string, JsonElement>? args, string code, DateTime now)
    {
        if (Skips(args)) return null;
        var views = ViewIds(args);
        List<Refusal> hits;
        lock (Gate)
        {
            List.RemoveAll(r => now - r.At > KeepFor);
            hits = List.Where(r => r.Model == model && (views.Contains(r.View) || code.Length > 0 && Regex.IsMatch(code, $@"\b{r.View}\b"))
                                   && CanAdd(r.Kind, tool, r.Tool, code)).ToList();
        }
        if (hits.Count == 0) return null;
        var h = hits[0];
        var what = h.Kind == Spot ? "spot levels whose reference was lost" : "dimensions that are no longer parallel";
        return $"Not run: Revit already refused {what} on view {h.View} at {h.At.ToLocalTime():HH:mm} ({h.Error.Trim().TrimEnd('.')}). " +
               "Trying them again only makes Revit undo and redraw that view, and a try like it closed Revit on 30 Dec 2026. " +
               "Leave them out: list each one in your answer as left for the user to place by hand. If this call does other work on that view " +
               "and leaves them out, send it again and add skip_refused: true.";
    }

    /// <summary>For tests.</summary>
    internal static void ResetForTest()
    {
        lock (Gate) List.Clear();
    }
}
