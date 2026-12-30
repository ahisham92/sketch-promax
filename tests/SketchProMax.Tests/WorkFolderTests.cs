using SketchProMax.Tools;

/// <summary>Bug 190: folders a step writes to are made first; an unchanged picture is not exported again.</summary>
internal static class WorkFolderTests
{
    public static void Run(Action<string, bool, string> check)
    {
        const string home = @"C:\Users\someone";
        var learned = WorkFolderMath.Folders("var x = 1;", [@"C:\Users\someone\AppData\Local\SketchProMax\chat\work\job7_checks", @"C:\Users\someone\Documents\SketchProMax\job3\pairs.tsv", "5"], home);
        check("folders: a learned tool's folder and out file get their folders",
            learned.Count == 2 && learned[0].EndsWith(@"chat\work\job7_checks") && learned[1] == @"C:\Users\someone\Documents\SketchProMax\job3", string.Join(" | ", learned));
        var code = "File.WriteAllText(\"C:\\\\Users\\\\someone\\\\Desktop\\\\out\\\\a.csv\", s); var p = @\"C:\\Users\\someone\\Desktop\\keep\";";
        var plain = WorkFolderMath.Folders(code, home);
        check("folders: a file path in plain code makes its folder; a bare folder outside SketchProMax doesn't",
            plain.Count == 1 && plain[0] == @"C:\Users\someone\Desktop\out", string.Join(" | ", plain));
        check("folders: nothing outside the user's own folders, and no ..",
            WorkFolderMath.Folders(@"var a = @""C:\Windows\Temp\x.txt""; var b = @""C:\Users\someone\SketchProMax\..\..\x.txt"";", home).Count == 0, "");
        check("folders: the home folder itself is never 'made'", WorkFolderMath.Folders(@"var a = @""C:\Users\someone\x.txt"";", home).Count == 0, "");

        var kept = new PictureReuseMath();
        var now = DateTime.UtcNow;
        var key = PictureReuseMath.Key("m", 4, "12|view_id=12");
        kept.Keep(key, key, "Image of view 'A' (Revit image export).", [1, 2, 3], now);
        check("pictures: the same export of an unchanged model is answered from the last one", kept.Find(key, now.AddMinutes(5)) is { Png.Length: 3 }, "");
        check("pictures: a changed model is exported again", kept.Find(PictureReuseMath.Key("m", 5, "12|view_id=12"), now) is null, "");
        kept.Keep(PictureReuseMath.Key("m", 6, "v"), PictureReuseMath.Key("m", 7, "v"), "x", [1], now);
        check("pictures: not kept when the model changed while it exported", kept.Find(PictureReuseMath.Key("m", 6, "v"), now) is null, "");
        check("pictures: kept 30 minutes only", kept.Find(key, now.AddMinutes(31)) is null, "");
        for (var i = 0; i < 40; i++) kept.Keep("k" + i, "k" + i, "t", [1], now.AddSeconds(i));
        var counts = new PictureCountMath();
        check("pictures: a job looks at an unchanged view twice at most",
            counts.Allow("j1", "m", 5, 7, now) && counts.Allow("j1", "m", 5, 7, now.AddSeconds(10)) && !counts.Allow("j1", "m", 5, 7, now.AddSeconds(20)), "");
        check("pictures: after a change, another job, another view or 10 minutes it may look again",
            counts.Allow("j1", "m", 5, 8, now.AddSeconds(30)) && counts.Allow("j2", "m", 5, 7, now) && counts.Allow("j1", "m", 6, 7, now)
            && counts.Allow("j1", "m", 5, 8, now.AddMinutes(11)), "");
        check("pictures: at most 24 kept", kept.Count == PictureReuseMath.Most && kept.Find("k39", now.AddSeconds(40)) is not null && kept.Find("k0", now.AddSeconds(40)) is null, kept.Count.ToString());
    }
}
