using System.Text.Json;

namespace SketchProMax.Tools;

/// <summary>Single source for how a tool is described to Claude, used by both the API pane and the MCP bridge.</summary>
internal static class ToolSchema
{
    public static string Description(IRevitTool tool) =>
        tool.Description + (tool.ModifiesModel ? " (Changes the model.)" : "");

    public static Dictionary<string, JsonElement> Properties(IRevitTool tool)
    {
        var props = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(tool.PropertiesJson) ?? [];
        // The reads a job may send to the reader copy (bug 195): only while the setting is on.
        if (Bridge.ReaderCopyMath.ReadTools.Contains(tool.Name) && Revit.ReaderCopy.SettingOn && !props.ContainsKey("from_copy")) props["from_copy"] = FromCopy;
        return props;
    }

    private static readonly JsonElement FromCopy = JsonSerializer.SerializeToElement(new
    {
        type = "boolean",
        description = "Jobs: true reads the reader copy of the model (as of the last sync) in a second Revit, so the user's Revit isn't held. " +
                      "Use it for finished berths, reference sheets, comparisons and anything you didn't change since the last sync; " +
                      "read your own fresh changes live (leave it out). Falls back to live when the copy isn't ready.",
    });

    public static object InputSchema(IRevitTool tool) => new
    {
        type = "object",
        properties = Properties(tool),
        required = tool.Required,
    };
}
