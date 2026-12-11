using System.Diagnostics;
using NAudio.CoreAudioApi;
using RaceEngineer.Engine.Agents;
using RaceEngineer.Engine.Sim;
using RaceEngineer.Engine.Tools;
using RaceEngineer.Engine.Voice;

namespace RaceEngineer.Engine;

/// <summary>What the window needs to know before the coach can start.</summary>
public sealed record ProbeResult(AgentStatus Agent, List<AudioDevice> Inputs, List<AudioDevice> Outputs, List<string> Languages);

/// <summary>
/// Runs one coach inside the current process: telemetry, voice, the agent session and the tool server.
/// The window (or the dev console) creates it, calls Start, and later StopAsync.
/// </summary>
public sealed class CoachHost
{
    private readonly bool _voice;
    private readonly IAgentBackend _backend;
    private readonly ISimFeed? _feed;
    private readonly object _gate = new();
    private EngineLoop? _loop;
    private CancellationTokenSource? _cts;
    private Task _main = Task.CompletedTask;

    public Coach? Coach { get; private set; }
    public bool Running { get; private set; }
    /// <summary>Raised once the coach has stopped, with the error that stopped it (null = asked to stop).</summary>
    public event Action<Exception?>? Stopped;

    public CoachHost(bool voice = true, IAgentBackend? backend = null, ISimFeed? feed = null) =>
        (_voice, _backend, _feed) = (voice, backend ?? new ClaudeCodeBackend(), feed);

    public static ProbeResult Probe(IAgentBackend? backend = null)
    {
        var cfg = Settings.Load();
        var (inputs, outputs) = (new List<AudioDevice>(), new List<AudioDevice>());
        try
        {
            inputs = Audio.List(DataFlow.Capture);
            outputs = Audio.List(DataFlow.Render);
        }
        catch (Exception e)
        {
            Log.Error("cannot list audio devices", e);
        }
        return new ProbeResult((backend ?? new ClaudeCodeBackend()).Probe(), inputs, outputs, cfg.Voices.Keys.Order().ToList());
    }

    /// <summary>Speak one sentence through the configured output (the window's radio check).</summary>
    public static async Task Say(string text, string? lang = null)
    {
        var cfg = Settings.Load();
        if (cfg.ElevenKey == "") throw new InvalidOperationException("ELEVENLABS_API_KEY is missing: paste it in the LapVox app");
        using var mouth = new Mouth(cfg);
        using var cts = new CancellationTokenSource();
        var run = mouth.Run(cts.Token);
        mouth.Say(text, lang ?? cfg.Language);
        await Task.Delay(500);
        while (mouth.Speaking) await Task.Delay(100);
        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
    }

    /// <summary>Print what the microphone hears (speech-to-text check), no agent.</summary>
    public static async Task Listen(CancellationToken ct)
    {
        var cfg = Settings.Load();
        using var mouth = new Mouth(cfg);
        await new Ears(cfg, mouth, (text, lang) => Log.Info($"HEARD[{lang}]: {text}")).Run(ct);
    }

    public void Start()
    {
        lock (_gate)
        {
            if (Running) return;
            Running = true;
            _cts = new CancellationTokenSource();
            _loop = new EngineLoop("coach");
            var (loop, ct) = (_loop, _cts.Token);
            _main = loop.Run(() => Main(loop, ct));
            _main.ContinueWith(t =>
            {
                var error = t.IsFaulted ? t.Exception!.GetBaseException() : null;
                if (error is not null) Log.Error("the coach stopped on an error", error);
                lock (_gate)
                {
                    Running = false;
                    Coach = null;
                }
                loop.Dispose();
                Stopped?.Invoke(error);
            }, TaskScheduler.Default);
        }
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        try { await _main; } catch { }
    }

    /// <summary>One typed phrase instead of the microphone (text mode and tests).</summary>
    public Task Text(string phrase, string? lang = null)
    {
        var (loop, coach) = (_loop, Coach);
        if (loop is null || coach is null) throw new InvalidOperationException("the coach is not running");
        return loop.Run(() => coach.RadioTurn(phrase, lang ?? Settings.Load().Language));
    }

    /// <summary>Completes when the session is warm and the greeting has been spoken.</summary>
    public Task Ready => _ready.Task;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task Main(EngineLoop loop, CancellationToken ct)
    {
        var cfg = Settings.Load();
        if (_voice && cfg.ElevenKey == "")
            throw new InvalidOperationException("ELEVENLABS_API_KEY is missing: paste it in the LapVox app");
        try
        {
            // stay out of the sim's way: this process and the agent processes it starts run below normal priority
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch { }

        var tel = new Telemetry(_feed ?? new IrSdkLive());
        var mouth = _voice ? new Mouth(cfg) : null;
        var coach = new Coach(cfg, loop, tel, mouth, () => _cts?.Cancel());
        using var car = new McpServer("car", coach.Tools);
        coach.OpenSessions(_backend, car.Endpoint);
        Coach = coach;
        tel.Start();
        var tasks = new List<Task>
        {
            coach.Radio.Run(ct), coach.RunScheduler(ct),
        };
        if (mouth is not null) tasks.Add(mouth.Run(ct));
        try
        {
            var warm = coach.WarmUp();
            // a background task that dies before the sessions are warm is the real error (no CLI, no login, ...)
            var first = await Task.WhenAny(tasks.Append(warm));
            if (first != warm) await first;
            await warm.WaitAsync(ct);
            _ready.TrySetResult();
            if (_voice)
            {
                Log.Info("listening");
                tasks.Add(new Ears(cfg, mouth,
                    (text, lang) => loop.Post(() => coach.OnPhrase(text, lang)),
                    partial => loop.Post(() => coach.OnPartial(partial))).Run(ct));
            }
            await await Task.WhenAny(tasks);                 // runs until cancelled; any task ending early is an error
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e)
        {
            _ready.TrySetException(e);
            throw;
        }
        finally
        {
            _ready.TrySetCanceled();
            Log.Info("stats: " + string.Join(", ", coach.Stats.Select(kv => $"{kv.Key} {kv.Value}")));
            _cts?.Cancel();
            tel.Stop();
            try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            mouth?.Dispose();
            try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.Normal; } catch { }
        }
    }
}
