namespace SketchProMax.Tools;

/// <summary>Which sheets and fields sheet_readback takes: Revit-free, so it is tested.</summary>
internal static class SheetPick
{
    public static bool Matches(string number, string name, ICollection<string> numbers, string? starts, string? named) =>
        (numbers.Count > 0 && numbers.Contains(number))
        || (!string.IsNullOrEmpty(starts) && number.StartsWith(starts, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrEmpty(named) || name.IndexOf(named, StringComparison.OrdinalIgnoreCase) >= 0))
        || (string.IsNullOrEmpty(starts) && !string.IsNullOrEmpty(named) && name.IndexOf(named, StringComparison.OrdinalIgnoreCase) >= 0);

    public static bool Wanted(string parameter, IReadOnlyCollection<string> fields) =>
        fields.Count == 0 || fields.Any(f => string.Equals(f, parameter, StringComparison.OrdinalIgnoreCase));
}
