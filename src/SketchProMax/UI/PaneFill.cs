namespace SketchProMax.UI;

/// <summary>When a pane tab host (<see cref="LazyPane"/>) makes or takes back its content. Plain logic, unit-tested.</summary>
internal static class PaneFill
{
    /// <summary>
    /// Only the current host for a name (the one the pane shows, its core not stopped), and only when it has no content
    /// yet or its content was taken. A host left behind never fills: on 30 Dec 2026 one filled late after an update and
    /// took the chat and the notes from the shown tabs, which stayed empty while the jobs kept working (bug 153).
    /// </summary>
    public static bool Should(bool current, bool filled, bool hasContent) => current && (!filled || !hasContent);
}
