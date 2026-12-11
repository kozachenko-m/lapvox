using System.Collections.Concurrent;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RaceEngineer.Engine;

/// <summary>Where things live. The code folder holds defaults and prompts; everything about a driver is in Data.</summary>
public static class Paths
{
    public static string Root => AppContext.BaseDirectory;
    public static string Prompts => Path.Combine(Root, "engineer");                 // RADIO.md
    public static string Documents => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    public static string Data { get; } = FindData();

    // The app was called Race Engineer before: a data folder or variable with that name still works.
    private static string FindData()
    {
        foreach (var name in new[] { "LAPVOX_HOME", "RACE_ENGINEER_HOME" })
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } home) return home;
        var now = Path.Combine(Documents, "LapVox");
        var old = Path.Combine(Documents, "RaceEngineer");
        return !Directory.Exists(now) && Directory.Exists(old) ? old : now;
    }
    public static string Engineer => Path.Combine(Data, "engineer");               // cwd of the agent sessions
    public static string Tracks => Path.Combine(Engineer, "tracks");               // corner maps, reference and rival laps
    public static string References => Path.Combine(Engineer, "references");       // drop pro / teammate .ibt laps here
    public static string Logs => Path.Combine(Data, "logs");
    public static string Rules => Path.Combine(Engineer, "rules.json");
    public static string Prefs => Path.Combine(Engineer, "prefs.md");
    public static string EnvFile => Path.Combine(Data, ".env");
    public static string LocalConfig => Path.Combine(Data, "config.json");         // this PC's overrides
    public static string DefaultConfig => Path.Combine(Root, "config.json");
    public static string IbtDir => Path.Combine(Documents, "iRacing", "telemetry");

    static Paths()
    {
        foreach (var d in new[] { Engineer, Tracks, References, Logs }) Directory.CreateDirectory(d);
        if (!File.Exists(Prefs))
            File.WriteAllText(Prefs, "# Driver preferences\n\nThe engineer appends one line here whenever the driver asks for " +
                                     "something by voice that has no setting. Edit by hand freely.\n\n", new UTF8Encoding(false));
    }
}

public static class Json
{
    public static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };
    public static readonly JsonSerializerOptions Indented = new(Opts) { WriteIndented = true };

    public static string Str(JsonNode? n) => n is null ? "null" : n.ToJsonString(Opts);
    public static string Str<T>(T value) => JsonSerializer.Serialize(value, Opts);
    public static JsonNode? Node<T>(T value) => JsonSerializer.SerializeToNode(value, Opts);

    public static JsonObject ReadObject(string path)
    {
        try { return JsonNode.Parse(File.ReadAllText(path).TrimStart('﻿'))!.AsObject(); }
        catch { return new JsonObject(); }
    }

    public static string? S(this JsonNode? n, string key) =>
        n is JsonObject o && o[key] is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToString()) : null;

    public static double? D(this JsonNode? n, string key) => n is JsonObject o ? Num(o[key]) : null;

    public static double? Num(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<float>(out var f)) return f;
        if (v.TryGetValue<bool>(out var b)) return b ? 1 : 0;
        return v.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var p) ? p : null;
    }

    public static bool B(this JsonNode? n, string key) => n.D(key) is { } d && d != 0;
}

/// <summary>Defaults shipped with the engine, overlaid with this PC's config.json. Read once per coach start.</summary>
public sealed class Settings
{
    public JsonObject Raw { get; }
    public string ElevenKey { get; }

    public static readonly Dictionary<string, string> LangNames = new()
    {
        ["en"] = "English", ["uk"] = "Ukrainian", ["de"] = "German", ["fr"] = "French", ["es"] = "Spanish",
        ["it"] = "Italian", ["pt"] = "Portuguese", ["pl"] = "Polish", ["nl"] = "Dutch",
    };

    private Settings(JsonObject raw, string key) => (Raw, ElevenKey) = (raw, key);

    public static Settings Load()
    {
        var cfg = Json.ReadObject(Paths.DefaultConfig);
        foreach (var (k, v) in Json.ReadObject(Paths.LocalConfig)) cfg[k] = v?.DeepClone();
        return new Settings(cfg, ReadKey());
    }

    public static string ReadKey() => ReadEnv("ELEVENLABS_API_KEY");
    public static string ReadGarage61Key() => ReadEnv("GARAGE61_API_KEY");

    public static string ReadEnv(string name)
    {
        var env = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        var prefix = name + "=";
        foreach (var f in new[] { Paths.EnvFile, Path.Combine(Paths.Root, ".env") })
        {
            try
            {
                foreach (var l in File.ReadAllLines(f))
                    if (l.TrimStart().StartsWith(prefix, StringComparison.Ordinal))
                        return l[(l.IndexOf('=') + 1)..].Trim();
            }
            catch { }
        }
        return "";
    }

    public string Str(string key, string fallback = "") => Raw.S(key) is { Length: > 0 } s ? s : fallback;
    public string? StrOrNull(string key) => Raw[key] is JsonValue v && v.TryGetValue<string>(out var s) && s != "" ? s : null;
    public double Num(string key, double fallback) => Raw.D(key) ?? fallback;
    public int Int(string key, int fallback) => (int)(Raw.D(key) ?? fallback);
    public int? IntOrNull(string key) => Raw.D(key) is { } d ? (int)d : null;
    public bool Bool(string key, bool fallback) => Raw[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;
    public List<string> List(string key) =>
        Raw[key] is JsonArray a ? a.Select(x => x?.ToString() ?? "").Where(x => x != "").ToList() : new();

    public Dictionary<string, string> Voices =>
        Raw["voices"] is JsonObject o ? o.ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? "") : new();
    public string Language => Str("language", "en");
    public string Driver => Str("driver_name", "the driver");
    public static string LangName(string code) => LangNames.GetValueOrDefault(code, code);
}

/// <summary>How the engineer behaves right now. The driver changes these by voice; they persist in rules.json.</summary>
public sealed class Rules
{
    public string Mode { get; set; } = "coach";               // coach | guide | quiet (quiet = answers only)
    public string Verbosity { get; set; } = "normal";         // short | normal | detailed
    public List<string> MuteCorners { get; set; } = new();
    public List<string> FocusCorners { get; set; } = new();
    public long MuteUntil { get; set; }                       // unix time; proactive speech is off until then
    public string AddressWord { get; set; } = "";             // if set, only phrases containing it reach the engineer

    public static Rules Load()
    {
        try
        {
            var r = JsonSerializer.Deserialize<Rules>(File.ReadAllText(Paths.Rules).TrimStart('﻿'), Json.Opts);
            if (r is not null)
            {
                r.Mode ??= "coach"; r.Verbosity ??= "normal"; r.AddressWord ??= "";
                r.MuteCorners ??= new(); r.FocusCorners ??= new();
                return r;
            }
        }
        catch { }
        return new Rules();
    }

    public void Save() => File.WriteAllText(Paths.Rules, JsonSerializer.Serialize(this, Json.Indented), new UTF8Encoding(false));

    public JsonObject ToJson() => Json.Node(this)!.AsObject();

    /// <summary>Only what differs from the defaults, for the STATE block.</summary>
    public JsonNode NonDefault()
    {
        var (mine, def, o) = (ToJson(), new Rules().ToJson(), new JsonObject());
        foreach (var (k, v) in mine)
            if (Json.Str(v) != Json.Str(def[k])) o[k] = v?.DeepClone();
        return o.Count > 0 ? o : JsonValue.Create("defaults");
    }
}

/// <summary>One log for the engine: a file in Data\logs and an event the window listens to.</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static StreamWriter? _file;
    private static readonly bool DebugOn = Environment.GetEnvironmentVariable("RACE_ENGINEER_DEBUG") is { Length: > 0 };
    public static bool Console { get; set; }
    public static event Action<string>? Line;

    public static void Info(string msg) => Write('I', msg);
    public static void Warn(string msg) => Write('W', msg);
    public static void Error(string msg, Exception? e = null) => Write('E', e is null ? msg : msg + "\n" + e);
    public static void Debug(string msg) { if (DebugOn) Write('D', msg); }

    private static void Write(char level, string msg)
    {
        var line = $"{DateTime.Now:HH:mm:ss} {level} {msg}";
        lock (Gate)
        {
            try
            {
                _file ??= new StreamWriter(new FileStream(Path.Combine(Paths.Logs, "bridge.log"), FileMode.Append,
                    FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };
                _file.WriteLine(line);
            }
            catch { }
            if (Console) System.Console.Error.WriteLine(line);
        }
        try { Line?.Invoke(line); } catch { }
    }
}

/// <summary>
/// One thread that runs the coach, like an event loop: everything awaited on it resumes on it, so coach
/// state is never touched from two threads. Other threads hand work over with Post or Run.
/// </summary>
public sealed class EngineLoop : SynchronizationContext, IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly Thread _thread;

    public EngineLoop(string name)
    {
        _thread = new Thread(Pump) { IsBackground = true, Name = name };
        _thread.Start();
    }

    private void Pump()
    {
        SetSynchronizationContext(this);
        foreach (var (cb, state) in _queue.GetConsumingEnumerable())
        {
            try { cb(state); }
            catch (Exception e) { Log.Error("unhandled error on the coach loop", e); }
        }
    }

    public bool OnLoop => Thread.CurrentThread == _thread;

    public override void Post(SendOrPostCallback d, object? state)
    {
        try { _queue.Add((d, state)); }
        catch (InvalidOperationException) { }             // the loop has shut down
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (OnLoop) { d(state); return; }
        using var done = new ManualResetEventSlim();
        Post(_ => { try { d(state); } finally { done.Set(); } }, null);
        done.Wait();
    }

    public void Post(Action action) => Post(_ => action(), null);

    public Task<T> Run<T>(Func<Task<T>> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(async _ =>
        {
            try { tcs.TrySetResult(await work()); }
            catch (OperationCanceledException) { tcs.TrySetCanceled(); }
            catch (Exception e) { tcs.TrySetException(e); }
        }, null);
        return tcs.Task;
    }

    public Task Run(Func<Task> work) => Run(async () => { await work(); return true; });

    public void Dispose() => _queue.CompleteAdding();
}

public static class Clock
{
    /// <summary>Wall-clock seconds since the Unix epoch.</summary>
    public static double Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}
