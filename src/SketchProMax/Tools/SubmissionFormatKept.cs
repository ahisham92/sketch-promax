namespace SketchProMax.Tools;

/// <summary>
/// Bug 164: the sheets a submission_format check read in full, per model, kept while the model is unchanged (the key is
/// IssueGateReuse.Key with ChangeTracker's version), so the next check of any chat job reads only what is not kept yet.
/// Two hours at most, like the issue check's kept results. No Revit here (the unit tests compile this file on its own).
/// </summary>
internal sealed class SubmissionFormatKept
{
    private readonly Dictionary<string, (string Key, DateTime At, Dictionary<string, SubmissionFormat.Sheet> Sheets)> _kept = new(StringComparer.Ordinal);

    /// <summary>The sheets kept for this key (empty when none, the model changed, or they are too old).</summary>
    public Dictionary<string, SubmissionFormat.Sheet> Find(string model, string? key, DateTime now)
    {
        lock (_kept)
        {
            if (key is null || !_kept.TryGetValue(model, out var k)) return new(StringComparer.OrdinalIgnoreCase);
            if (k.Key != key || now - k.At > IssueGateReuse.KeepFor || now < k.At) { _kept.Remove(model); return new(StringComparer.OrdinalIgnoreCase); }
            return new(k.Sheets, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Adds what a check read in full, unless the model changed while it read (then all kept goes).</summary>
    public bool Keep(string model, string? keyBefore, string? keyAfter, IEnumerable<SubmissionFormat.Sheet> sheets, DateTime now)
    {
        lock (_kept)
        {
            if (keyBefore is null || keyBefore != keyAfter) { _kept.Remove(model); return false; }
            var at = now;
            if (!_kept.TryGetValue(model, out var k) || k.Key != keyBefore) k = (keyBefore, now, new(StringComparer.OrdinalIgnoreCase));
            else at = k.At;
            foreach (var s in sheets) k.Sheets[s.Number] = s;
            _kept[model] = (keyBefore, at, k.Sheets);
            return true;
        }
    }

    public void Clear() { lock (_kept) _kept.Clear(); }
}
