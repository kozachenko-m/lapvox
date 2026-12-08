using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RaceEngineer;

public record Device(string Id, string Name);

public record ClaudeStatus(bool Found, string Path, string Version, bool LoggedIn, string Error)
{
    public bool Ok => Found && LoggedIn && Error == "";
}

public record Probe(ClaudeStatus Claude, List<Device> Inputs, List<Device> Outputs, List<string> Languages,
    string EngineError);

public record KeyCheck(bool Ok, string Note);

/// <summary>
/// Everything the window does outside itself: the coach engine (the Python bridge, packaged next to the app),
/// the user's data folder, ElevenLabs. No UI code here.
/// </summary>
public class Backend
{
    public string DataDir { get; }
    private readonly string _envFile, _localCfg, _logFile, _pidFile;
    private readonly string _engineExe, _engineArgs, _engineCwd, _defaultsCfg;
    private Process? _coach;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public const string KeysUrl = "https://elevenlabs.io/app/settings/api-keys";
    private const string InstallCommand = "irm https://claude.ai/install.ps1 | iex";   // Anthropic's installer

    public Backend()
    {
        DataDir = Environment.GetEnvironmentVariable("RACE_ENGINEER_HOME") is { Length: > 0 } home
            ? home
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "RaceEngineer");
        Directory.CreateDirectory(DataDir);
        _envFile = Path.Combine(DataDir, ".env");
        _localCfg = Path.Combine(DataDir, "config.json");
        _logFile = Path.Combine(DataDir, "logs", "bridge.log");
        _pidFile = Path.Combine(DataDir, "bridge.pid");

        // Packaged: engine\coach.exe sits next to the app. From a source checkout: the repo's own Python.
        var packaged = Path.Combine(AppContext.BaseDirectory, "engine", "coach.exe");
        if (File.Exists(packaged))
        {
            (_engineExe, _engineArgs, _engineCwd) = (packaged, "", Path.GetDirectoryName(packaged)!);
            _defaultsCfg = Path.Combine(_engineCwd, "_internal", "config.json");
            return;
        }
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            if (!File.Exists(Path.Combine(d.FullName, "bridge", "__main__.py"))) continue;
            _engineExe = Path.Combine(d.FullName, ".venv", "Scripts", "python.exe");
            (_engineArgs, _engineCwd) = ("-m bridge", d.FullName);
            _defaultsCfg = Path.Combine(d.FullName, "config.json");
            return;
        }
        (_engineExe, _engineArgs, _engineCwd, _defaultsCfg) = (packaged, "", AppContext.BaseDirectory, "");
    }

    // ---- child processes

    private ProcessStartInfo Engine(string args, bool visible = false)
    {
        var psi = new ProcessStartInfo(_engineExe, (_engineArgs + " " + args).Trim())
        {
            WorkingDirectory = _engineCwd, UseShellExecute = false, CreateNoWindow = !visible,
        };
        Clean(psi);
        return psi;
    }

    /// <summary>A Claude child must use its own login, not a session this app may have been started from.</summary>
    private static void Clean(ProcessStartInfo psi)
    {
        foreach (var k in psi.Environment.Keys.Where(k =>
                     k.StartsWith("ANTHROPIC_") || k.StartsWith("CLAUDE_CODE_") || k.StartsWith("CLAUDECODE")).ToList())
            psi.Environment.Remove(k);
    }

    public async Task<Probe?> ProbeAsync()
    {
        try
        {
            var psi = Engine("--probe");
            psi.RedirectStandardOutput = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            using var p = Process.Start(psi)!;
            var text = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            var j = JsonNode.Parse(text)!;
            var c = j["claude"]!;
            List<Device> Devs(string k) => j[k]!.AsArray()
                .Select(d => new Device((string)d!["id"]!, (string)d["name"]!)).ToList();
            return new Probe(
                new ClaudeStatus((bool)c["found"]!, (string?)c["path"] ?? "", (string?)c["version"] ?? "",
                    (bool)c["logged_in"]!, (string?)c["error"] ?? ""),
                Devs("inputs"), Devs("outputs"), j["languages"]!.AsArray().Select(l => (string)l!).ToList(),
                (string?)j["engine_error"] ?? "");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The next button pressed on any wheel, button box or gamepad; null if none within 20 s.</summary>
    public async Task<(string Device, string Guid, int Button)?> CaptureButtonAsync()
    {
        try
        {
            var psi = Engine("--capture-button");
            psi.RedirectStandardOutput = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            using var p = Process.Start(psi)!;
            var text = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            return JsonNode.Parse(text) is JsonObject j
                ? ((string)j["device"]!, (string)j["guid"]!, (int)j["button"]!)
                : null;
        }
        catch
        {
            return null;
        }
    }

    public void InstallClaude()
    {
        var psi = new ProcessStartInfo("powershell.exe",
            $"-NoProfile -ExecutionPolicy Bypass -Command \"{InstallCommand}; Write-Host ''; Read-Host 'Press Enter to close'\"")
        { UseShellExecute = false };
        Clean(psi);
        Process.Start(psi);
    }

    public void LoginClaude(string cliPath)
    {
        var psi = new ProcessStartInfo(cliPath, "auth login") { UseShellExecute = false };
        Clean(psi);
        Process.Start(psi);
    }

    public static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

    // ---- the coach

    public bool CoachRunning => CoachPid() != 0;

    private int CoachPid()
    {
        if (_coach is { HasExited: false }) return _coach.Id;
        try                                     // a coach started before this window, or from start.ps1
        {
            var pid = int.Parse(File.ReadAllText(_pidFile).Trim());
            using var p = Process.GetProcessById(pid);
            return p.HasExited ? 0 : pid;
        }
        catch
        {
            return 0;
        }
    }

    public void StartCoach()
    {
        if (!CoachRunning) _coach = Process.Start(Engine(""));
    }

    public void StopCoach()
    {
        var pid = CoachPid();
        if (pid != 0)                           // /T takes the Claude sessions down with it
        {
            using var k = Process.Start(new ProcessStartInfo("taskkill", $"/F /T /PID {pid}")
                { UseShellExecute = false, CreateNoWindow = true });
            k?.WaitForExit(5000);
        }
        try { File.Delete(_pidFile); } catch { }
        _coach = null;
    }

    public void RadioCheck(string lang) =>
        Process.Start(Engine($"--say \"Radio check. Loud and clear.\" --lang {lang}"))?.Dispose();

    public static bool IracingRunning()
    {
        try                                     // the sim publishes telemetry as a named memory map while it runs
        {
            using var m = MemoryMappedFile.OpenExisting("Local\\IRSDKMemMapFileName", MemoryMappedFileRights.Read);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Complete lines the coach wrote since <paramref name="offset"/> (-1: start from now).</summary>
    public List<string> LogTail(ref long offset)
    {
        var lines = new List<string>();
        try
        {
            using var f = new FileStream(_logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (offset < 0 || offset > f.Length) offset = f.Length;
            f.Seek(offset, SeekOrigin.Begin);
            var buf = new byte[f.Length - offset];
            var n = f.Read(buf, 0, buf.Length);
            var cut = Array.LastIndexOf(buf, (byte)'\n', Math.Max(0, n - 1)) + 1;
            offset += cut;
            lines.AddRange(Encoding.UTF8.GetString(buf, 0, cut).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.TrimEnd('\r')));
        }
        catch { }
        return lines;
    }

    // ---- ElevenLabs key

    public string ReadKey()
    {
        try
        {
            foreach (var l in File.ReadAllLines(_envFile))
                if (l.StartsWith("ELEVENLABS_API_KEY=")) return l["ELEVENLABS_API_KEY=".Length..].Trim();
        }
        catch { }
        return Environment.GetEnvironmentVariable("ELEVENLABS_API_KEY") ?? "";
    }

    public void WriteKey(string key)
    {
        var lines = File.Exists(_envFile)
            ? File.ReadAllLines(_envFile).Where(l => !l.StartsWith("ELEVENLABS_API_KEY=")).ToList()
            : new List<string>();
        lines.Add("ELEVENLABS_API_KEY=" + key);
        File.WriteAllLines(_envFile, lines, new UTF8Encoding(false));
    }

    public static string Mask(string key) => key.Length > 4 ? "••••••••" + key[^4..] : "";

    /// <summary>Asks ElevenLabs whether the key is real. A network failure is not a bad key.</summary>
    public static async Task<KeyCheck> CheckKeyAsync(string key)
    {
        if (key == "") return new KeyCheck(false, "No key yet");
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.elevenlabs.io/v1/voices");
            req.Headers.Add("xi-api-key", key);
            using var res = await Http.SendAsync(req);
            if (res.IsSuccessStatusCode) return new KeyCheck(true, "Key works");
            var body = await res.Content.ReadAsStringAsync();
            if (body.Contains("missing_permissions"))           // a real, restricted key
                return new KeyCheck(true, "Key works. Make sure it allows Text to Speech and Speech to Text");
            return new KeyCheck(false, "ElevenLabs does not accept this key");
        }
        catch
        {
            return new KeyCheck(true, "Saved. ElevenLabs is not reachable right now, so it is not verified");
        }
    }

    // ---- settings: defaults ship with the engine, the user's changes live in Documents\RaceEngineer\config.json

    private static JsonObject ReadJson(string path)
    {
        try { return JsonNode.Parse(File.ReadAllText(path))!.AsObject(); }
        catch { return new JsonObject(); }
    }

    public JsonObject Config()
    {
        var cfg = ReadJson(_defaultsCfg);
        foreach (var (k, v) in ReadJson(_localCfg)) cfg[k] = v?.DeepClone();
        return cfg;
    }

    public void Save(params (string Key, JsonNode? Value)[] changes)
    {
        var local = ReadJson(_localCfg);
        foreach (var (k, v) in changes) local[k] = v;
        File.WriteAllText(_localCfg, local.ToJsonString(new JsonSerializerOptions
            { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n",
            new UTF8Encoding(false));
    }
}
