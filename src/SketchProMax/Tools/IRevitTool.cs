using System.Text.Json;
using Autodesk.Revit.UI;

namespace SketchProMax.Tools;

/// <summary>
/// One operation the agent can perform in Revit. Each tool is exposed to Claude as a
/// client tool (name + description + JSON schema). Execute always runs on Revit's main
/// thread via <see cref="Revit.RevitDispatcher"/>.
/// </summary>
public interface IRevitTool
{
    string Name { get; }
    string Description { get; }

    /// <summary>JSON Schema "properties" object for the tool input.</summary>
    string PropertiesJson { get; }

    string[] Required { get; }

    /// <summary>True when the tool changes the model. Such calls go through the approval gate.</summary>
    bool ModifiesModel { get; }

    ToolResult Execute(UIApplication app, ToolArgs args);
}

public sealed record ToolResult(string Text, bool IsError = false, byte[]? PngImage = null)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public static ToolResult Ok(object payload) => new(JsonSerializer.Serialize(payload, Json));
    public static ToolResult Error(string message) => new(message, IsError: true);
}

/// <summary>
/// Typed access to the tool_use input Claude sent. A list or object sent as a JSON string ("[{...}]", as the Claude app
/// does while it still holds an older copy of a tool's schema: find_clashes' checks on 9 Dec 2026), a number sent as
/// "1600" and a yes/no sent as "true" are read as what they say, instead of failing the call.
/// </summary>
public sealed class ToolArgs(IReadOnlyDictionary<string, JsonElement> sent)
{
    private readonly IReadOnlyDictionary<string, JsonElement> raw = Unstring(sent);

    public IReadOnlyDictionary<string, JsonElement> Raw => raw;

    /// <summary>The arguments with each string holding a JSON list or object turned into that list or object.</summary>
    internal static IReadOnlyDictionary<string, JsonElement> Unstring(IReadOnlyDictionary<string, JsonElement> sent)
    {
        Dictionary<string, JsonElement>? copy = null;
        foreach (var pair in sent)
        {
            var (key, value) = (pair.Key, pair.Value);
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 1 } text) continue;
            var t = text.Trim();
            if (t.Length < 2 || !(t[0] == '[' && t[t.Length - 1] == ']' || t[0] == '{' && t[t.Length - 1] == '}')) continue;
            try
            {
                using var parsed = JsonDocument.Parse(t);
                copy ??= sent.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
                copy[key] = parsed.RootElement.Clone();
            }
            catch (JsonException) { /* plain text that only looks like JSON: kept as sent */ }
        }
        return copy ?? sent;
    }

    private static double Number(JsonElement e) =>
        e.ValueKind == JsonValueKind.String && double.TryParse(e.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)
            ? d : e.GetDouble();

    private static long Whole(JsonElement e) =>
        e.ValueKind == JsonValueKind.String && long.TryParse(e.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var l)
            ? l : e.GetInt64();

    private static bool YesNo(JsonElement e) =>
        e.ValueKind == JsonValueKind.String && bool.TryParse(e.GetString()?.Trim(), out var b) ? b : e.GetBoolean();

    public bool Has(string key) =>
        raw.TryGetValue(key, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    public string String(string key) =>
        Has(key) ? (raw[key].ValueKind == JsonValueKind.String ? raw[key].GetString()! : raw[key].GetRawText())
                 : throw new ArgumentException($"Missing required argument '{key}'.");

    public string? OptString(string key) => Has(key) ? String(key) : null;

    public double Double(string key) => Has(key) ? Number(raw[key]) : throw new ArgumentException($"Missing '{key}'.");
    public double? OptDouble(string key) => Has(key) ? Number(raw[key]) : null;

    public long? OptLong(string key) => Has(key) ? Whole(raw[key]) : null;

    public bool OptBool(string key, bool fallback = false) => Has(key) ? YesNo(raw[key]) : fallback;

    public List<long> LongList(string key) =>
        Has(key) ? raw[key].EnumerateArray().Select(Whole).ToList() : [];

    public List<string> StringList(string key) =>
        Has(key) ? raw[key].EnumerateArray().Select(e => e.GetString() ?? "").ToList() : [];

    public IEnumerable<JsonElement> Array(string key) =>
        Has(key) ? raw[key].EnumerateArray() : [];
}
