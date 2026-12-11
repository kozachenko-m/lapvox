using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using RaceEngineer.Engine;
using RaceEngineer.Engine.Agents;
using RaceEngineer.Engine.Laps;
using RaceEngineer.Engine.Voice;

namespace RaceEngineer;

public record Probe(AgentStatus Claude, List<AudioDevice> Inputs, List<AudioDevice> Outputs, List<string> Languages);

public record KeyCheck(bool Ok, string Note);

/// <summary>
/// Everything the window does outside itself: the coach engine (RaceEngineer.Engine, in this process),
/// the user's data folder, ElevenLabs. No UI code here.
/// </summary>
public class Backend
{
    public string DataDir => Paths.Data;
    private readonly string _envFile = Paths.EnvFile, _localCfg = Paths.LocalConfig, _defaultsCfg = Paths.DefaultConfig;
    private readonly string _logFile = Path.Combine(Paths.Logs, "bridge.log");
    private readonly object _gate = new();
    private CoachHost? _coach;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public const string KeysUrl = "https://elevenlabs.io/app/settings/api-keys";
    public const string Garage61Url = Garage61.TokensUrl;
    private const string InstallCommand = "irm https://claude.ai/install.ps1 | iex";   // Anthropic's installer

    /// <summary>A Claude child must use its own login, not a session this app may have been started from.</summary>
    private static void Clean(ProcessStartInfo psi) => ClaudeCodeBackend.CleanEnvironment(psi);

    public async Task<Probe?> ProbeAsync()
    {
        try
        {
            var p = await Task.Run(() => CoachHost.Probe());
            return new Probe(p.Agent, p.Inputs, p.Outputs, p.Languages);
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
            return await Task.Run(() => Controllers.Capture());
        }
        catch (Exception e)
        {
            Log.Error("cannot read the controllers", e);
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

    public bool CoachRunning => _coach is { Running: true };

    public void StartCoach()
    {
        lock (_gate)
        {
            if (CoachRunning) return;
            _coach = new CoachHost();
            _coach.Start();
        }
    }

    public void StopCoach()
    {
        CoachHost? coach;
        lock (_gate) (coach, _coach) = (_coach, null);
        coach?.StopAsync().Wait(TimeSpan.FromSeconds(8));
    }

    public Task SendTextAsync(string phrase, string? lang = null)
    {
        CoachHost? coach;
        lock (_gate) coach = _coach;
        if (coach is not { Running: true }) return Task.CompletedTask;
        return coach.Text(phrase, lang);
    }

    /// <summary>Short live session badge ("Toyota GR86 · Rudskogen · Ref 1:33.3") when connected to iRacing.</summary>
    public string SessionSummary()
    {
        CoachHost? coach;
        lock (_gate) coach = _coach;
        var tel = coach?.Coach?.Tel;
        if (tel is null || !tel.Connected || string.IsNullOrWhiteSpace(tel.TrackName)) return "";
        var car = tel.CarName.Trim();
        var track = tel.TrackName.Trim();
        var refTxt = tel.RefTime is { } rt
            ? $" · Ref {(int)(rt / 60)}:{rt % 60:00.0}"
            : "";
        return $"{car} · {track}{refTxt}";
    }

    public List<AudioDevice> ListInputs() => Audio.List(NAudio.CoreAudioApi.DataFlow.Capture);
    public List<AudioDevice> ListOutputs() => Audio.List(NAudio.CoreAudioApi.DataFlow.Render);

    public async Task RadioCheckAsync(string lang)
    {
        try { await CoachHost.Say("Radio check. Loud and clear.", lang); }
        catch (Exception e) { Log.Error("radio check failed", e); }
    }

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

    // ---- ElevenLabs & optional Garage 61 keys

    private string ReadEnvKey(string name)
    {
        var prefix = name + "=";
        try
        {
            foreach (var l in File.ReadAllLines(_envFile))
                if (l.StartsWith(prefix, StringComparison.Ordinal)) return l[prefix.Length..].Trim();
        }
        catch { }
        return Environment.GetEnvironmentVariable(name) ?? "";
    }

    private void WriteEnvKey(string name, string key)
    {
        var prefix = name + "=";
        var lines = File.Exists(_envFile)
            ? File.ReadAllLines(_envFile).Where(l => !l.StartsWith(prefix, StringComparison.Ordinal)).ToList()
            : new List<string>();
        if (!string.IsNullOrWhiteSpace(key)) lines.Add(prefix + key.Trim());
        File.WriteAllLines(_envFile, lines, new UTF8Encoding(false));
    }

    public string ReadKey() => ReadEnvKey("ELEVENLABS_API_KEY");
    public void WriteKey(string key) => WriteEnvKey("ELEVENLABS_API_KEY", key);

    public string ReadGarage61Key() => ReadEnvKey("GARAGE61_API_KEY");
    public void WriteGarage61Key(string key) => WriteEnvKey("GARAGE61_API_KEY", key);

    public static async Task<KeyCheck> CheckGarage61KeyAsync(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return new KeyCheck(true, "Optional");
        var res = await Garage61.CheckTokenAsync(key);
        return new KeyCheck(res.Ok, res.Note);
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

    // ---- settings: defaults ship with the engine, the user's changes live in Documents\LapVox\config.json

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
