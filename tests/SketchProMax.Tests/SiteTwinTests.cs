using SketchProMax.SiteTwin;

/// <summary>SiteTwin films (0.35.135): the connect line, the renderer script and its place on the ribbon.</summary>
internal static class SiteTwinTests
{
    public static void Run(string repoRoot, Action<string, bool, string> check)
    {
        var line = SiteTwinFilms.ParseConnect("SITETWIN-CONNECT https://example.com/sitetwin/ AbC-12_xyz9");
        check("sitetwin: a connect line gives the site and the code", line is { Site: "https://example.com/sitetwin", Code: "AbC-12_xyz9" }, line?.ToString() ?? "null");
        var inText = SiteTwinFilms.ParseConnect(" Copied. In Revit: Sketch ProMax tab › SiteTwin films. SITETWIN-CONNECT http://localhost:5000 Qw3rty12\r\n");
        check("sitetwin: the line is found inside longer copied text", inText is { Site: "http://localhost:5000", Code: "Qw3rty12" }, inText?.ToString() ?? "null");
        check("sitetwin: other clipboard text is not a connect line",
            SiteTwinFilms.ParseConnect("hello") is null && SiteTwinFilms.ParseConnect("") is null && SiteTwinFilms.ParseConnect(null) is null
            && SiteTwinFilms.ParseConnect("SITETWIN-CONNECT ftp://x.com abcdefgh") is null && SiteTwinFilms.ParseConnect("SITETWIN-CONNECT https://x.com ab") is null, "");

        var script = File.ReadAllText(Path.Combine(repoRoot, "src", "SketchProMax", "SiteTwin", "sitetwin-films.ps1"));
        check("sitetwin: the renderer runs at low priority, once per user, and can be stopped",
            script.Contains("BelowNormal") && script.Contains(SiteTwinFilms.MutexName) && script.Contains("'stop'") && script.Contains("--engine', 'free'"), "");
        check("sitetwin: the renderer never prints or saves the PC's token (the repository is public, and so are logs sent with bugs)",
            !System.Text.RegularExpressions.Regex.IsMatch(script, @"(Write-Host|Say|Set-Content|Add-Content)[^\n]*SITETWIN_WORKER_TOKEN"), "");
        check("sitetwin: no site address is written into the add-in (it comes from the connect line)",
            !script.Contains("pythonanywhere", StringComparison.OrdinalIgnoreCase), "");
        var csproj = File.ReadAllText(Path.Combine(repoRoot, "src", "SketchProMax", "SketchProMax.csproj"));
        check("sitetwin: the script is built into the add-in", csproj.Contains("LogicalName=\"SketchProMax.sitetwin-films.ps1\""), "");
    }
}
