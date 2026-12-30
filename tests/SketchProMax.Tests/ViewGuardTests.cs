using System.Text.Json;
using SketchProMax.Revit;

/// <summary>Bug 168: annotations Revit refused on a view are not retried, and a view Revit closed on is not changed again by itself.</summary>
internal static class ViewGuardTests
{
    private static Dictionary<string, JsonElement> Args(object o) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(o))!;

    public static void Run(string repoRoot, Action<string, bool, string> check)
    {
        string Src(params string[] parts) => File.ReadAllText(Path.Combine([repoRoot, "src", "SketchProMax", .. parts])).Replace("\r\n", "\n");
        var app = Src("App.cs");
        var stop = app.Substring(app.IndexOf("internal static void StopCore", StringComparison.Ordinal));
        stop = stop.Substring(0, stop.IndexOf("internal static void ShutdownCore", StringComparison.Ordinal));
        check("lifeline: an update closes this core's Lifeline window, which could no longer reach Revit", stop.Contains("RecoverWindow.HandOver()"), "");
        check("lifeline: the next core opens the Lifeline window again", app.Contains("RecoverWindow.ReopenAfterUpdate()"), "");
        var bridge = Src("Bridge", "BridgeServer.cs");
        check("view guard: chat calls are held before Revit is asked and refusals are noted after",
            bridge.Contains("CrashedCode.ViewRefusal(") && bridge.Contains("ViewGuard.Before(") && bridge.Contains("ViewGuard.Refused("), "");

        ViewGuard.ResetForTest();
        var now = new DateTime(2026, 12, 30, 12, 40, 0, DateTimeKind.Utc);
        const string model = "Sample quay";
        const string tool = "reannotate_copy_sample";
        var call = Args(new { src_view_id = 1001, dst_view_id = 2002, kinds = "spot" });

        var ids = ViewGuard.ViewIds(call);
        check("view guard: view ids are read from keys with view in their name, not the source view copied from", ids.Count == 1 && ids.Contains(2002), string.Join(",", ids));
        var lists = ViewGuard.ViewIds("{\"views\":[3003,\"4004\"],\"view_template_id\":5005,\"viewport_id\":6006,\"count\":7007}");
        check("view guard: lists and numeric strings count, templates, viewports and other keys don't", lists.Count == 2 && lists.Contains(3003) && lists.Contains(4004), string.Join(",", lists));
        check("view guard: truncated arguments still give their views", ViewGuard.ViewIds("{\"view_id\":8008,\"notes\":\"long te…").Contains(8008), "");

        check("view guard: a lost spot reference is a spot refusal", ViewGuard.KindOf("Spot Dimension does not lie on its reference.") == ViewGuard.Spot, "");
        check("view guard: non-parallel references are a dimension refusal", ViewGuard.KindOf("References are no longer parallel.") == ViewGuard.Parallel, "");
        check("view guard: other refusals are not held", ViewGuard.KindOf("Elements have duplicate Type Mark values.") is null, "");

        check("view guard: nothing is held before a refusal", ViewGuard.Before(model, tool, call, "", now) is null, "");
        var first = ViewGuard.Refused(model, tool, call, ["Spot Dimension does not lie on its reference."], now) ?? "";
        check("view guard: the first refusal tells the chat to list them, not retry", first.Contains("Don't add them again") && first.Contains("skip_refused"), first);
        check("view guard: the same refusal again adds no second line", ViewGuard.Refused(model, tool, call, ["Spot Dimension does not lie on its reference."], now) is null, "");

        var held = ViewGuard.Before(model, tool, call, "", now.AddMinutes(1)) ?? "";
        check("view guard: the same tool on that view is held after the refusal", held.StartsWith("Not run: Revit already refused spot levels") && held.Contains("2002"), held);
        check("view guard: a spot tool on that view is held too", ViewGuard.Before(model, "add_spot_elevations", Args(new { view_id = 2002 }), "", now) is not null, "");
        check("view guard: code adding spot levels on that view is held", ViewGuard.Before(model, "run_revit_code", Args(new { code = "x" }), "var v = doc.GetElement(new ElementId(2002)); doc.Create.NewSpotElevation(v, r, p, p, p, p, true);", now) is not null, "");
        check("view guard: code doing other work on that view runs", ViewGuard.Before(model, "run_revit_code", Args(new { code = "x" }), "var v = doc.GetElement(new ElementId(2002)); v.Name = \"A\";", now) is null, "");
        check("view guard: a dimension tool on that view is not held for spot levels", ViewGuard.Before(model, "add_dimensions", Args(new { view_id = 2002 }), "", now) is null, "");
        check("view guard: other views run", ViewGuard.Before(model, tool, Args(new { dst_view_id = 9009 }), "", now) is null, "");
        check("view guard: another model runs", ViewGuard.Before("Other model", tool, call, "", now) is null, "");
        check("view guard: skip_refused runs it", ViewGuard.Before(model, tool, Args(new { dst_view_id = 2002, skip_refused = true }), "", now) is null, "");
        check("view guard: a hold ends after a working day", ViewGuard.Before(model, tool, call, "", now.AddHours(13)) is null, "");

        ViewGuard.ResetForTest();
        ViewGuard.Refused(model, tool, Args(new { view_id = 2002 }), ["References are no longer parallel."], now);
        check("view guard: after non-parallel dimensions, a dimension tool on that view is held", ViewGuard.Before(model, "copy_dimensions", Args(new { view_id = 2002 }), "", now) is not null, "");
        check("view guard: a call naming no view is never held", ViewGuard.Refused(model, tool, Args(new { count = 3 }), ["References are no longer parallel."], now) is null, "");
        ViewGuard.ResetForTest();
    }
}
