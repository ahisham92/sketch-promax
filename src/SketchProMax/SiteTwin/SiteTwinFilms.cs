using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SketchProMax.SiteTwin;

/// <summary>
/// Sketch ProMax tab > SiteTwin films (0.35.135): the free construction films asked for on the SiteTwin website are
/// made on this PC. The website's Film tab copies a one-time line "SITETWIN-CONNECT &lt;site&gt; &lt;code&gt;"; this pairs
/// with it (POST /api/pair) and keeps the PC's own token, encrypted for this Windows user. The renderer itself is a
/// separate, hidden, low-priority PowerShell process (sitetwin-films.ps1) that sets itself up the first time in
/// %LOCALAPPDATA%\SketchProMax\SiteTwin and then runs SiteTwin's worker: nothing heavy runs inside Revit. It starts
/// again whenever Revit opens while it is switched on, and keeps going when Revit closes, so a long film finishes.
/// </summary>
internal static class SiteTwinFilms
{
    internal const string MutexName = @"Local\SketchProMax.SiteTwin";

    /// <summary>Where the renderer lives; a test may point it elsewhere.</summary>
    internal static string? FolderForTests;

    public static string Folder => FolderForTests ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SketchProMax", "SiteTwin");

    private static string StateFile => Path.Combine(Folder, "connection.json");
    private static string ScriptFile => Path.Combine(Folder, "sitetwin-films.ps1");

    internal sealed class State
    {
        public string Site { get; set; } = "";
        public string Token { get; set; } = ""; // protected with Windows' data protection, base64
        public bool On { get; set; }
        public string Name { get; set; } = "";
        public bool Connected => Site.Length > 0 && Token.Length > 0;
    }

    private static readonly Regex ConnectLine = new(@"SITETWIN-CONNECT\s+(https?://[^\s]+?)/?\s+([A-Za-z0-9_\-]{6,64})(?:\s|$)",
        RegexOptions.CultureInvariant);

    /// <summary>The website and code in a connect line (the clipboard's text), or null when it holds none.</summary>
    public static (string Site, string Code)? ParseConnect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text!.Length > 2000) return null;
        var m = ConnectLine.Match(text);
        return m.Success ? (m.Groups[1].Value, m.Groups[2].Value) : null;
    }

    public static State Load()
    {
        try { return JsonSerializer.Deserialize<State>(File.ReadAllText(StateFile)) ?? new State(); }
        catch (Exception) { return new State(); }
    }

    private static void Save(State state)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(StateFile, JsonSerializer.Serialize(state));
    }

    /// <summary>Pairs this PC with the website (one network call; run it off Revit's thread). Returns the saved state.</summary>
    public static async Task<State> PairAsync(string site, string code, CancellationToken stop = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var body = JsonSerializer.Serialize(new Dictionary<string, string> { ["code"] = code, ["name"] = Environment.MachineName });
        using var answer = await http.PostAsync(site.TrimEnd('/') + "/api/pair",
            new StringContent(body, Encoding.UTF8, "application/json"), stop).ConfigureAwait(false);
        var text = await answer.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!answer.IsSuccessStatusCode)
            throw new InvalidOperationException((int)answer.StatusCode is 400 or 404
                ? "The code was used already or ran out. Copy a new one on the Film tab."
                : $"The website answered {(int)answer.StatusCode}.");
        using var json = JsonDocument.Parse(text);
        var token = json.RootElement.TryGetProperty("token", out var t) ? t.GetString() ?? "" : "";
        if (token.Length == 0) throw new InvalidOperationException("The website gave no token.");
        var state = new State { Site = site.TrimEnd('/'), Token = Protect(token), On = true, Name = Environment.MachineName };
        Save(state);
        return state;
    }

    /// <summary>Whether the renderer is running (its process holds the named mutex).</summary>
    public static bool Running
    {
        get
        {
            try
            {
                if (!Mutex.TryOpenExisting(MutexName, out var m)) return false;
                m.Dispose();
                return true;
            }
            catch (UnauthorizedAccessException) { return true; }
            catch (Exception) { return false; }
        }
    }

    /// <summary>Starts the renderer (setting up first when needed). Returns null, or why it didn't start.</summary>
    public static string? Start()
    {
        var state = Load();
        if (!state.Connected) return "This PC isn't connected to the SiteTwin website yet.";
        if (!state.On) { state.On = true; Save(state); }
        if (Running) return null;
        string token;
        try { token = Unprotect(state.Token); }
        catch (Exception) { return "The saved connection can't be read on this Windows account. Connect again."; }
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(ScriptFile, Script(), new UTF8Encoding(true)); // the add-in's own copy, each start
            try { File.Delete(Path.Combine(Folder, "stop")); } catch (Exception) { }
            var info = new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{ScriptFile}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Folder,
            };
            info.EnvironmentVariables["SITETWIN_SITE"] = state.Site;
            info.EnvironmentVariables["SITETWIN_WORKER_TOKEN"] = token;
            using var p = Process.Start(info);
            try { if (p is not null) p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { }
            return null;
        }
        catch (Exception e) { return "The renderer didn't start: " + e.Message; }
    }

    /// <summary>Stops the renderer (a film being made is handed back to the website, which waits for the next start).</summary>
    public static void Stop(bool forget = false)
    {
        var state = Load();
        state.On = false;
        if (forget) state = new State();
        if (Directory.Exists(Folder)) Save(state);
        try { Directory.CreateDirectory(Folder); File.WriteAllText(Path.Combine(Folder, "stop"), ""); } catch (Exception) { }
        try
        {
            if (int.TryParse(File.ReadAllText(Path.Combine(Folder, "worker.pid")).Trim(), out var pid))
                using (var p = Process.GetProcessById(pid))
                    if (p.ProcessName.StartsWith("python", StringComparison.OrdinalIgnoreCase)) p.Kill();
        }
        catch (Exception) { /* not running */ }
    }

    /// <summary>At Revit's start (on a background thread): starts the renderer again when it was left on.</summary>
    public static void StartIfOn()
    {
        var state = Load();
        if (state.On && state.Connected && !Running) Start();
    }

    /// <summary>What the renderer is doing: stage (off, setup, running, error) and a line for the person.</summary>
    public static (string Stage, string Text) Status()
    {
        var state = Load();
        if (!state.Connected) return ("off", "Not connected yet.");
        var running = Running;
        var line = "";
        try { line = File.ReadAllText(Path.Combine(Folder, "status.txt")).Trim(); } catch (Exception) { }
        var parts = line.Split(['\t'], 2);
        var stage = parts.Length == 2 ? parts[0] : "";
        var text = parts.Length == 2 ? parts[1] : "";
        if (!running) return stage == "error" ? ("error", text) : ("off", state.On ? "Not running. Press Start." : "Switched off.");
        return stage is "setup" or "running" ? (stage, text) : ("running", "Starting…");
    }

    /// <summary>The worker's last line (what it is rendering now), or "".</summary>
    public static string LastWorkerLine()
    {
        try
        {
            using var stream = new FileStream(Path.Combine(Folder, "worker.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, stream.Length - 4096);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            var lines = reader.ReadToEnd().Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            return lines.Count > 0 ? lines[^1] : "";
        }
        catch (Exception) { return ""; }
    }

    private static string Script()
    {
        using var s = typeof(SiteTwinFilms).Assembly.GetManifestResourceStream("SketchProMax.sitetwin-films.ps1")
            ?? throw new InvalidOperationException("The renderer script is missing from this build.");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    // ---- Windows' data protection (DPAPI), for this Windows user only. P/Invoke, so no extra package on any framework.

    internal static string Protect(string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        return Convert.ToBase64String(Crypt(data, protect: true));
    }

    internal static string Unprotect(string base64) => Encoding.UTF8.GetString(Crypt(Convert.FromBase64String(base64), protect: false));

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size; public IntPtr Data; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref Blob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref Blob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);

    private static byte[] Crypt(byte[] data, bool protect)
    {
        const int UiForbidden = 0x1;
        var input = new Blob { Size = data.Length, Data = Marshal.AllocHGlobal(Math.Max(1, data.Length)) };
        var output = new Blob();
        try
        {
            Marshal.Copy(data, 0, input.Data, data.Length);
            var ok = protect
                ? CryptProtectData(ref input, "SiteTwin films", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, ref output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, ref output);
            if (!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(input.Data);
            if (output.Data != IntPtr.Zero) LocalFree(output.Data);
        }
    }
}
