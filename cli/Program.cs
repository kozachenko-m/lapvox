// Developer console for the engine: the same code the window runs, driven from a terminal.
//
//   coach probe                  JSON: agent CLI status, audio devices, languages
//   coach text [file.ibt [skip_s]]   no audio: type phrases, read answers ('xx:' prefix sets the language);
//                                with a recording, the coach drives that session in real time
//   coach run                    the full coach: microphone, voice, telemetry (what the window's Start does)
//   coach say "..." [lang]       speak one sentence (TTS check)
//   coach listen                 print what the microphone hears (STT check), no agent
//   coach vad <file.wav>         the voice gate on a 16 kHz mono wav: chance of speech per 100 ms, as digits 0-9
//   coach capture-button         JSON of the next wheel button pressed
//   coach replay <file.ibt> [speed]   feed a recording through the telemetry pipeline (0 = as fast as possible)
//   coach live [seconds]           the same from the running sim, with the state once a second
//   coach offline <file.ibt>     lap maths on a recording, as JSON lines
using System.Text;
using System.Text.Json.Nodes;
using RaceEngineer.Engine;
using RaceEngineer.Engine.Laps;
using RaceEngineer.Engine.Sim;
using RaceEngineer.Engine.Voice;

Console.OutputEncoding = new UTF8Encoding(false);
Console.InputEncoding = Encoding.UTF8;
var cmd = args.Length > 0 ? args[0].TrimStart('-') : "help";
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

switch (cmd)
{
    case "probe":
        Console.WriteLine(Json.Str(CoachHost.Probe()));
        return 0;

    case "say":
        Log.Console = true;
        await CoachHost.Say(args.ElementAtOrDefault(1) ?? "Radio check.", args.ElementAtOrDefault(2));
        return 0;

    case "listen":
        Log.Console = true;
        try { await CoachHost.Listen(stop.Token); } catch (OperationCanceledException) { }
        return 0;

    case "vad":
    {
        // probability of speech per 100 ms of a 16 kHz mono 16-bit wav: a check of the voice gate without a microphone
        var wav = File.ReadAllBytes(args[1]).AsSpan(44).ToArray();
        using var vad = new SpeechDetector();
        var line = new StringBuilder();
        for (var at = 0; at + 3200 <= wav.Length; at += 3200)
            line.Append((int)Math.Min(9, vad.Feed(wav[at..(at + 3200)]) * 10));
        Console.WriteLine(line);
        return 0;
    }

    case "capture-button":
        var hit = Controllers.Capture();
        Console.WriteLine(hit is { } h
            ? Json.Str(new JsonObject { ["device"] = h.Device, ["guid"] = h.Guid, ["button"] = h.Button })
            : "{}");
        return 0;

    case "offline":
        return Offline(args[1]);

    case "replay" or "live":
    {
        Log.Console = true;
        using var replay = cmd == "replay" ? new IbtReplay(args[1], Number(2, 0)) : null;
        using ISimFeed feed = replay is null ? new IrSdkLive() : replay;
        var tel = new Telemetry(feed);
        tel.OnCorner = b => Console.WriteLine(Json.Str(b));
        tel.OnLap = lap => Console.WriteLine(Json.Str(lap));
        tel.OnSession = () => Console.WriteLine(Json.Str(new JsonObject { ["session"] = tel.Key, ["corners"] = tel.CornerList() }));
        tel.Start();
        var until = replay is null ? Clock.Now + Number(1, 30) : double.MaxValue;
        while (replay is not { Finished: true } && Clock.Now < until && !stop.IsCancellationRequested)
        {
            await Task.Delay(50);
            if (replay is null && Clock.Now % 1 < 0.05) Console.WriteLine(Json.Str(new JsonObject { ["state"] = tel.State() }));
        }
        await Task.Delay(200);
        Console.WriteLine(Json.Str(new JsonObject { ["state"] = tel.State(), ["corners"] = tel.CornerList() }));
        if (tel.History.Count > 1) Console.WriteLine(tel.DrivingTrace(tel.History[^2].S("id"), 0, 3, 0, 0, null, null));   // the look-back the engineer gets
        Console.WriteLine(tel.DrivingTrace(null, 0, null, 600, 10, null, null));
        tel.Stop();
        return 0;
    }

    case "text" or "run":
    {
        Log.Console = true;
        var ibt = args.ElementAtOrDefault(1);
        using var replay = ibt is null ? null : new IbtReplay(ibt, 1,
            Number(2, 0));
        var host = new CoachHost(voice: cmd == "run", feed: replay);
        var ended = new TaskCompletionSource<Exception?>();
        host.Stopped += e => ended.TrySetResult(e);
        host.Start();
        if (cmd == "run")
        {
            stop.Token.Register(() => _ = host.StopAsync());
            return await ended.Task is null ? 0 : 1;
        }
        var ready = await Task.WhenAny(host.Ready, ended.Task);
        if (ready == ended.Task) return 1;
        Console.Error.WriteLine("Type a phrase (prefix 'xx:' to set its language, e.g. 'en:'), empty line to quit.");
        while (await Task.Run(Console.ReadLine) is { } line && !ended.Task.IsCompleted)
        {
            line = line.Trim().TrimStart('﻿');
            if (line == "") break;
            string? lang = null;
            if (line.Length > 3 && line[2] == ':' && char.IsLetter(line[0]) && char.IsLetter(line[1]))
                (lang, line) = (line[..2].ToLowerInvariant(), line[3..].Trim());
            await host.Text(line, lang);
        }
        await host.StopAsync();
        return 0;
    }

    default:
        Console.Error.WriteLine("usage: coach probe | text [ibt] | run | replay <ibt> | live | say \"...\" [lang] | listen | capture-button | offline <file.ibt>");
        return 2;
}

double Number(int at, double fallback) =>
    double.TryParse(args.ElementAtOrDefault(at), System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;

// Same steps as the live coach takes on a lap: cut laps, resample, find corners, measure, compare.
static int Offline(string path)
{
    string[] ch = { "LapDist", "SessionTime", "Speed", "Brake", "Throttle", "SteeringWheelAngle", "Gear", "YawRate",
        "BrakeABSactive", "PlayerTrackSurface" };
    using var ibt = new IbtFile(path);
    var cols = ibt.Columns(ch) ?? throw new InvalidOperationException("the recording lacks a telemetry channel");
    var pct = ibt.Columns("LapDistPct")![0];
    var n = pct.Length;
    var ratio = Enumerable.Range(0, n).Select(i => cols[0][i] / Math.Max(pct[i], 1e-3)).Order().ToArray();
    var length = n % 2 == 1 ? ratio[n / 2] : (ratio[n / 2 - 1] + ratio[n / 2]) / 2;
    Out(new JsonObject { ["samples"] = n, ["length_m"] = Math.Round(length, 1) });

    var cuts = new List<int> { 0 };
    for (var i = 1; i < n; i++)
        if (pct[i - 1] > 0.9 && pct[i] < 0.1) cuts.Add(i);
    cuts.Add(n);
    var laps = new List<(double Time, bool Valid, List<double[]> Rows)>();
    for (var k = 0; k + 1 < cuts.Count; k++)
    {
        var (a, b) = (cuts[k], cuts[k + 1]);
        if (b - a < 600) continue;
        var rows = Enumerable.Range(a, b - a).Select(i => cols.Select(c => c[i]).ToArray()).ToList();
        var full = rows[0][0] < 60 && rows[^1][0] > length - 60;
        var valid = full && rows.All(r => r[Analysis.Surf] == Analysis.OnTrack);
        laps.Add((rows[^1][1] - rows[0][1], valid, rows));
        Out(new JsonObject { ["lap_s"] = Math.Round(laps[^1].Time, 3), ["full"] = full, ["valid"] = valid });
    }
    var good = laps.Where(l => l.Valid).OrderBy(l => l.Time).ToList();
    if (good.Count == 0)
    {
        Console.Error.WriteLine("no valid lap in this file");
        return 1;
    }
    var reference = Analysis.Resample(good[0].Rows, length)!;
    var corners = Analysis.FindCorners(reference);
    var refm = new Dictionary<string, CornerMetrics?>();
    foreach (var c in corners)
    {
        var m = refm[c.Id] = Analysis.Metrics(reference, c);
        Out(new JsonObject
        {
            ["corner"] = Json.Node(c), ["metrics"] = Json.Node(m), ["guide"] = m is null ? null : Analysis.GuideLine(c, m),
        });
    }
    var other = good.Count > 1 ? good[^1] : laps.FirstOrDefault(l => l.Rows != good[0].Rows && l.Rows[0][0] < 60);
    if (other.Rows is not null)
    {
        var g = Analysis.Resample(other.Rows, length)!;
        foreach (var c in corners)
            if (Analysis.Metrics(g, c) is { } me && refm[c.Id] is { } r)
                Out(new JsonObject { ["compare"] = Analysis.Compare(c, me, r) });
    }
    return 0;

    static void Out(JsonObject o) => Console.WriteLine(Json.Str(o));
}
