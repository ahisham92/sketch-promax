using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SketchProMax.Tools;

/// <summary>
/// Every new job starts from the closest finished example, and Sketch ProMax holds it to that (bug 207, 31 Dec 2026). The
/// owner: "fix its code not for just the berth things but any new job to follow to make it easier and do it instead of
/// taking so so long". Overnight on 30-31 Dec, 1,018 job code calls (1.16 million characters of code) went on two
/// port models: 398 of them read a finished berth's sheet to redo one thing of it on another berth, and 190 were code
/// 70% or more the same as code that had already worked. Jobs were told of the finished examples in their task and
/// ignored it (a kept-code id was used 0 times in 1,162 calls). So the example is now the job's first step: before it,
/// the job's code and changes are refused with the ready call; a job that finds the example doesn't fit says why in
/// one argument, which is kept and shown to its check. A check job's first step is the same call with check_only, so
/// it checks against the example once, with one list. No Revit here (the tests compile it).
/// </summary>
internal static partial class JobExample
{
    public const string FromBerth = "copy_sheet_from_berth", Like = "copy_sheet_like";

    private static readonly Regex SheetWords = new(@"\b(sheets?|drawings?|views?|plans?|elevations?|sections?|tags?|tagging|dimensions?|dims?|annotat\w*|titles?|layouts?|legends?|details?|spots?|grid heads?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LikeBerth = new(@"\b(?:like|as (?:on |in |for )?|same as|match(?:es|ing)?|from|copy(?:ing)? of|based on|against|vs\.?|versus|compared (?:with|to))\s+(?:the\s+)?(?:finished\s+|done\s+)?(?:B|Berth\s*)0?(\d{1,2})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BerthSheet = new(@"\b(\d{2})-([A-Z]{2})-(\d{3})\b", RegexOptions.CultureInvariant);
    private static readonly Regex SheetNumber = new(@"(?<![A-Za-z0-9-])[A-Z0-9]{1,8}(?:[-_.][A-Z0-9]{1,8}){1,4}(?![A-Za-z0-9-])", RegexOptions.CultureInvariant);
    private static readonly Regex LikeWord = new(@"\b(?:like|as (?:on |in |for )?|same as|match(?:es|ing)?|copy(?:ing)? of|based on|against|vs\.?|versus|compared (?:with|to))\s+(?:the\s+)?(?:finished\s+|done\s+)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Part = new(@"\b(ZONE|LEVEL|BLOCK|BUILDING|PHASE|AREA|PART|WING|TOWER|FLOOR|SECTOR|PLOT|UNIT|STAGE)\s+([A-Z0-9]{1,4})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The first step of a job titled <paramref name="title"/> with <paramref name="task"/>, or null when nothing
    /// finished is close: sheet work like a finished berth (copy_sheet_from_berth), like a finished sheet or zone,
    /// level, building (copy_sheet_like), then a saved tool that does this kind of work, then an earlier job's steps.
    /// <paramref name="check"/>: for a check job, only the copy (with check_only) counts as its one check.
    /// </summary>
    public static FirstStep? For(string title, string task, IEnumerable<WorkedCode.ReadyTool>? tools, (JobRecipes.Recipe Recipe, JobRecipes.Step Step)? done, bool check = false)
    {
        var text = (title ?? "") + "\n" + (task ?? "");
        if (Copy(title ?? "", text, check) is { } copy) return copy;
        if (check) return null;
        var about = (title ?? "") + " " + FirstSentence(task ?? "");
        if (tools is not null && WorkedCode.RankTools(tools, about).FirstOrDefault(f => f.Shared >= 3 && f.InName >= 2) is { Tool: not null } t)
            return new FirstStep(t.Tool.Name, "{" + string.Join(", ", (t.Tool.Inputs ?? "").Split(',').Select(i => i.Trim()).Where(i => i.Length > 0).Select(i => $"\"{i.Split(' ')[0]}\": …")) + "}",
                $"the saved tool {t.Tool.Name} does this kind of work ({OneLine(t.Tool.Summary, 140)}, used {t.Tool.Uses}x)", [t.Tool.Name, "run_learned_tool:" + t.Tool.Name]);
        if (done is { } d)
        {
            var id = $"{d.Recipe.Key}#1";
            var isCode = d.Step.Tool is "run_revit_code" or "run_revit_query_code";
            return new FirstStep(d.Step.Tool, isCode ? JsonSerializer.Serialize(new { from = id }) : d.Step.Input,
                $"the job \"{OneLine(d.Recipe.Title, 90)}\" ({d.Recipe.Ended:yyyy-MM-dd}) did this; its first step again (then its next steps by id {d.Recipe.Key}#2 and on)",
                isCode ? ["from:" + d.Recipe.Key + "#"] : [d.Step.Tool, "from:" + d.Recipe.Key + "#"]);
        }
        return null;
    }

    private static readonly Regex SourceAfter = new(@"\b(?:(?:B|Berth\s*)0?(\d{1,2})|(\d{2})-[A-Z]{2}-\d{3})\b[^.\n]{0,50}?\b(?:are|is|as)\s+(?:the\s+)?(?:read-only\s+)?(?:source|reference|example|template)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SourceBefore = new(@"\b(?:source|reference)(?:\s+berth)?\s*(?:=|:|is)\s*(?:the\s+)?(?:B|Berth\s*)0?(\d{1,2})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TheWay = new(@"\b(?:the way|as)\s+(?:B|Berth\s*)0?(\d{1,2})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SheetEnd = new(@"\b([A-Z]{2})-(\d{3})(?:\s*(?:\.\.|to|–)\s*(?:[A-Z]{2}-)?(\d{3}))?\b", RegexOptions.CultureInvariant);

    /// <summary>
    /// Sheet work named after a finished one in the job's words, as the copy call to start from. Only when its title (or
    /// its task's first sentence) is about drawings: a model comparison that mentions views is not sheet work. Of the ways
    /// the finished one is named ("like B7", "the way Berth 3 shows", "07-SC-101 to 103 as the source", "like 00-SC-201",
    /// "like Zone A"), the first in the job's words counts.
    /// </summary>
    private static FirstStep? Copy(string title, string text, bool check)
    {
        var task = text.Length > title.Length ? text.Substring(title.Length) : "";
        // Only the ask itself: what a task says after it (how it is checked, facts, notes) names finished things in passing.
        var end = Regex.Match(task, @"\n\s*(Done when|Facts|Notes?|Rules?|Context)\b", RegexOptions.IgnoreCase);
        task = end.Success ? task.Substring(0, end.Index) : task;
        if (task.Length > 1200) task = task.Substring(0, 1200);
        text = title + "\n" + task;
        if (!SheetWords.IsMatch(title) && !SheetEnd.IsMatch(title) && !SheetWords.IsMatch(FirstSentence(task.Trim()))) return null;
        const string only = ", \"check_only\": true"; // a list of what differs first, for a job and for its check
        var then = check ? " (your one check)" : "; then run it without check_only to make them alike in one go";
        var anchors = new List<(int At, string Kind, Match M)>();
        void Add(Regex r, string kind) { foreach (Match m in r.Matches(text)) anchors.Add((m.Index, kind, m)); }
        Add(LikeBerth, "berth"); Add(TheWay, "berth"); Add(SourceAfter, "source"); Add(SourceBefore, "berth");
        foreach (Match m in LikeWord.Matches(text))
        {
            var at = m.Index + m.Length;
            if (BerthSheet.Match(text, at) is { Success: true } bs && bs.Index == at) anchors.Add((m.Index, bs.Groups[1].Value == "00" ? "sheet" : "berthsheet", bs));
            else if (SheetNumber.Match(text, at) is { Success: true } sn && sn.Index == at && sn.Value.Any(char.IsDigit)) anchors.Add((m.Index, "sheet", sn));
            else if (Part.Match(text, at) is { Success: true } pm && pm.Index == at) anchors.Add((m.Index, "part", pm));
        }
        foreach (var (_, kind, m) in anchors.OrderBy(x => x.At))
        {
            switch (kind)
            {
                case "berth" or "berthsheet" or "source":
                {
                    var from = kind == "berth" ? Num(m.Groups[1].Value) : kind == "berthsheet" ? Num(m.Groups[1].Value) : Num(m.Groups[1].Value.Length > 0 ? m.Groups[1].Value : m.Groups[2].Value);
                    if (from <= 0) continue;
                    var named = JobRecipes.BerthsOf(title)?.Where(b => b != from).ToList();
                    var targets = named is { Count: > 0 } ? named
                        : (JobRecipes.BerthsOf(text.Replace(m.Value, " ")) ?? []).Where(b => b != from)
                            .Concat(BerthSheet.Matches(text).Cast<Match>().Select(x => Num(x.Groups[1].Value)).Where(b => b > 0 && b != from)).Distinct().OrderBy(b => b).ToList();
                    if (targets.Count == 0) continue;
                    var sheets = Ends(title);
                    if (sheets.Count == 0)
                        sheets = BerthSheet.Matches(text).Cast<Match>().Where(x => Num(x.Groups[1].Value) is var b && (b == from || targets.Contains(b)) && !Excepted(text, x.Index))
                            .Select(x => $"{x.Groups[2].Value}-{x.Groups[3].Value}").Distinct().ToList();
                    var args = $"{{\"source_berth\": {from}, \"source_sheets\": {JsonSerializer.Serialize(sheets.Count > 0 ? sheets : ["all"])}, \"target_berths\": {JsonSerializer.Serialize(targets)}{only}}}";
                    return new FirstStep(FromBerth, args,
                        $"the work is berth {string.Join(",", targets)}'s sheets like finished berth {from}: this lists every difference at once{then}", [FromBerth, Like]);
                }
                case "sheet":
                {
                    var src = m.Value;
                    var shape = Shape(src);
                    var inTitle = SheetNumber.Matches(title).Cast<Match>().Select(x => x.Value).Where(v => v != src && Shape(v) == shape).Distinct().ToList();
                    var targets = inTitle.Count > 0 ? inTitle
                        : SheetNumber.Matches(text).Cast<Match>().Where(x => !Excepted(text, x.Index)).Select(x => x.Value).Where(v => v != src && Shape(v) == shape).Distinct().ToList();
                    if (targets.Count == 0) continue;
                    return new FirstStep(Like,
                        $"{{\"source_sheets\": {JsonSerializer.Serialize(targets.Select(_ => src))}, \"target_sheets\": {JsonSerializer.Serialize(targets)}{only}}}",
                        $"the work is sheet{(targets.Count > 1 ? "s" : "")} {string.Join(", ", targets)} like finished sheet {src}: this lists every difference at once{then}", [Like, FromBerth]);
                }
                case "part":
                {
                    var word = m.Groups[1].Value.ToUpperInvariant();
                    var fromName = $"{word} {m.Groups[2].Value.ToUpperInvariant()}";
                    var others = Part.Matches(text).Cast<Match>().Where(x => x.Groups[1].Value.Equals(word, StringComparison.OrdinalIgnoreCase) && !x.Groups[2].Value.Equals(m.Groups[2].Value, StringComparison.OrdinalIgnoreCase))
                        .Select(x => $"{word} {x.Groups[2].Value.ToUpperInvariant()}").Distinct().ToList();
                    if (others.Count != 1) continue;
                    return new FirstStep(Like,
                        $"{{\"swap\": [{{\"from\": {JsonSerializer.Serialize(fromName)}, \"to\": {JsonSerializer.Serialize(others[0])}}}]{only}}}",
                        $"the work is {others[0]}'s sheets like finished {fromName}: this lists every difference at once{then}", [Like, FromBerth]);
                }
            }
        }
        return null;
    }

    /// <summary>A sheet named only to be left out ("except 01-SC-112", "not 02-SC-113", "leave … untouched").</summary>
    private static bool Excepted(string text, int at)
    {
        var before = text.Substring(Math.Max(0, at - 40), Math.Min(40, at));
        return Regex.IsMatch(before, @"\b(except|not|NOT|leave|other than|without|apart from|but)\b[^.;\n]*$", RegexOptions.IgnoreCase);
    }

    private static int Num(string s) => int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;

    /// <summary>The sheet number ends a title names: "SC-101..103" is SC-101, SC-102 and SC-103.</summary>
    private static List<string> Ends(string title)
    {
        var list = new List<string>();
        foreach (Match m in SheetEnd.Matches(title ?? ""))
        {
            var a = Num(m.Groups[2].Value);
            var b = m.Groups[3].Success ? Num(m.Groups[3].Value) : a;
            for (var n = a; n <= b && n - a < 20; n++) list.Add($"{m.Groups[1].Value}-{n:000}");
        }
        // "SC-100, 301, 401": the bare numbers after one with letters.
        foreach (Match m in Regex.Matches(title ?? "", @"\b([A-Z]{2})-\d{3}((?:\s*,\s*\d{3})+)"))
            foreach (Match n in Regex.Matches(m.Groups[2].Value, @"\d{3}")) list.Add($"{m.Groups[1].Value}-{n.Value}");
        return list.Distinct().ToList();
    }

    /// <summary>A sheet number's shape: letters as A, digits as 9 ("00-SC-201": "99-AA-999"), so only alike numbers pair.</summary>
    private static string Shape(string number) => new((number ?? "").Select(c => char.IsDigit(c) ? '9' : char.IsLetter(c) ? 'A' : c).ToArray());

    private static string FirstSentence(string text)
    {
        var t = (text ?? "").Trim();
        var i = t.IndexOfAny(['.', '\n']);
        return i > 0 ? t.Substring(0, i) : t;
    }

    private static string OneLine(string s, int max)
    {
        var t = Regex.Replace(s ?? "", @"\s+", " ").Trim();
        return t.Length <= max ? t : t.Substring(0, max - 1) + "…";
    }
}
