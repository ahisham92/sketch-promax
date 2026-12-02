using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

/// <summary>
/// The CDT SDK (a private repository) inside Sketch ProMax: its compiled DLLs (lib/cdt-sdk, built from the pinned commit) merged into
/// SketchProMax.dll (no CDT.Wpf.dll beside it for another add-in to swap), its theme XAML inside the DLL, and every
/// window themed by it through Brand (UI/CdtTheme.cs). No SDK source is committed to this public repository.
/// </summary>
internal static class CdtSdkTests
{
    public static void Run(string repoRoot, Action<string, bool, string> check)
    {
        var refFile = Path.Combine(repoRoot, "cdt-sdk.ref");
        var pin = File.Exists(refFile) ? File.ReadAllText(refFile).Trim() : "";
        check("cdt sdk: the build pins one SDK commit (cdt-sdk.ref)", System.Text.RegularExpressions.Regex.IsMatch(pin, "^[0-9a-f]{40}$"), pin);

        var libDir = Path.Combine(repoRoot, "lib", "cdt-sdk");
        var missing = new[] { "net48", "net8.0-windows", "net10.0-windows" }
            .SelectMany(f => new[] { "CDT.Core.dll", "CDT.Wpf.dll" }.Select(d => Path.Combine(f, d)))
            .Where(p => !File.Exists(Path.Combine(libDir, p))).ToList();
        check("cdt sdk: its compiled DLLs are in lib/cdt-sdk for every Revit framework", missing.Count == 0, string.Join(", ", missing));
        var source = Directory.Exists(libDir)
            ? Directory.GetFiles(libDir, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).Select(Path.GetFileName).ToList()
            : new List<string?>();
        check("cdt sdk: only its DLLs are committed, never its source (the repository is public)", source.Count == 0, string.Join(", ", source));

        var release = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "release.yml"));
        check("cdt sdk: the release build needs no secret or private checkout for it",
            !release.Contains("CDT_SDK_TOKEN") && !release.Contains("/CDT-SDK"), "");

        var brand = File.ReadAllText(Path.Combine(repoRoot, "src", "SketchProMax", "UI", "Brand.cs"));
        check("cdt sdk: every themed window gets its style sheet and palette",
            brand.Contains("CdtTheme.Styles") && brand.Contains("CdtTheme.WritePalette") && brand.Contains("\"CDT.PrimaryButton\"") && brand.Contains("\"CDT.TextBox\""), "");
        check("cdt sdk: a button label with a shortcut letter is AccessText, never a plain string (bug 145: \"S_top\" showed its underscore)",
            brand.Contains("new AccessText { Text = text }") && brand.Contains("SetLabel(button, text)"), "");
        var src = Directory.GetFiles(Path.Combine(repoRoot, "src", "SketchProMax"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar));
        var raw = src.Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"\.Content\s*=\s*\$?""[^""]*_[A-Za-z]")).Select(Path.GetFileName).ToList();
        check("cdt sdk: no button sets a \"_\" label as plain text (use Brand.SetLabel)", raw.Count == 0, string.Join(", ", raw));
        var ui = Directory.GetFiles(Path.Combine(repoRoot, "src", "SketchProMax", "UI"), "*.cs");
        var system = ui.Where(f => File.ReadAllText(f).Contains("System.Windows.MessageBox.Show")).Select(Path.GetFileName).ToList();
        check("cdt sdk: windows' message boxes are the SDK's (UI.MessageBox), never the plain Windows one", system.Count == 0, string.Join(", ", system));
    }

    /// <summary>The built DLL: SDK merged in, none of its DLLs beside it.</summary>
    public static void RunAddin(string addinFolder, Action<string, bool, string> check)
    {
        var beside = new[] { "CDT.Core.dll", "CDT.Wpf.dll", "WpfMath.dll", "XamlMath.Shared.dll" }.Where(f => File.Exists(Path.Combine(addinFolder, f))).ToList();
        check("cdt sdk: merged into SketchProMax.dll (no SDK DLL beside it)", beside.Count == 0, string.Join(", ", beside));
        var dll = Path.Combine(addinFolder, "SketchProMax.dll");
        if (!File.Exists(dll)) { check("cdt sdk: SketchProMax.dll found", false, dll); return; }
        using var pe = new PEReader(File.OpenRead(dll));
        var md = pe.GetMetadataReader();
        var refs = md.AssemblyReferences.Select(h => md.GetString(md.GetAssemblyReference(h).Name)).ToList();
        var types = md.TypeDefinitions.Select(h => md.GetTypeDefinition(h)).Select(t => md.GetString(t.Namespace) + "." + md.GetString(t.Name)).ToHashSet();
        check("cdt sdk: the DLL holds the SDK's types and references no CDT assembly",
            types.Contains("CDT.Wpf.ThemeManager") && types.Contains("CDT.Wpf.CdtMessageBox") && types.Contains("CDT.Wpf.NumberBox") && !refs.Any(r => r.StartsWith("CDT.")),
            string.Join(", ", refs.Where(r => r.StartsWith("CDT."))));
        var bytes = File.ReadAllBytes(dll);
        // The .g.resources table names its entries in UTF-16.
        var needle = System.Text.Encoding.Unicode.GetBytes("cdt.wpf/themes/modernresources.light.baml");
        check("cdt sdk: the theme's XAML is inside the DLL", bytes.AsSpan().IndexOf(needle) >= 0, "");
    }
}
