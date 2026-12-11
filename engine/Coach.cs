using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using RaceEngineer.Engine.Agents;
using RaceEngineer.Engine.Laps;
using RaceEngineer.Engine.Tools;
using RaceEngineer.Engine.Voice;

namespace RaceEngineer.Engine;

/// <summary>Turns streamed text into spoken sentences; a leading &lt;silent/&gt; suppresses the whole block.</summary>
public sealed class SpeechSink
{
    private static readonly Regex Sentence = new("^(.*?[.!?…]+[\"»)]?)\\s+(.*)$", RegexOptions.Singleline);
    private static readonly Regex Markup = new("<[^>]*>|[*_`#]");
    private readonly Mouth? _mouth;
    private readonly string _lang;
    private readonly double _t0 = Clock.Now;
    private string _buf = "";
    private bool _decided, _silent;
    public List<string> Said { get; } = new();

    public SpeechSink(Mouth? mouth, string lang) => (_mouth, _lang) = (mouth, lang);

    public void Feed(string delta)
    {
        _buf += delta;
        if (!_decided)
        {
            var s = _buf.TrimStart();
            if (s.StartsWith("<silent")) _decided = _silent = true;
            else if (s.Length >= 8 || (s.Length > 0 && !"<silent".StartsWith(s))) _decided = true;
        }
        if (!_decided || _silent) return;
        while (Sentence.Match(_buf) is { Success: true } m)
        {
            Say(m.Groups[1].Value);
            _buf = m.Groups[2].Value;
        }
    }

    public void EndBlock()
    {
        if (!_silent) Say(_buf);
        (_buf, _decided, _silent) = ("", false, false);
    }

    private void Say(string s)
    {
        s = Markup.Replace(s, "").Trim();
        if (s.Length <= 1) return;
        Said.Add(s);
        Log.Info($"say +{Clock.Now - _t0:0.00}s: {s}");
        _mouth?.Say(s, _lang);
    }
}

/// <summary>A cue that is already voiced and waits for its place on the track.</summary>
public sealed record Clip(string Id, string Text, byte[] Pcm, string Lang, bool Persistent = false, bool Anywhere = false,
    double Until = 0, bool Verdict = false)
{
    // Verdict: the answer to "did I do what you told me" for the corner just driven; never dropped for a lesser remark.
    // Persistent: guide cues replay every lap. Anywhere: strategy / after-corner cues, on any straight.
    // Until: after-corner cues go stale and are not played after this time.
    public double Dur => Pcm.Length / 2.0 / Audio.OutRate;
}

/// <summary>
/// The engineer: two long-lived agent sessions (Radio answers the driver, Writer pre-writes cues), the
/// tools Radio may call, and the scheduler that releases cached cues by track position.
/// Code decides WHEN to speak and WHICH data the model sees. The model writes every word.
/// Everything here runs on the coach loop.
/// </summary>
public sealed class Coach
{
    private static readonly Regex AlwaysPass = new("бокс|піт|pit|box|стоп|stop|тихо|quiet|мовч", RegexOptions.IgnoreCase);
    private static readonly Regex Word = new(@"\w+");

    private readonly Settings _cfg;
    private readonly EngineLoop _loop;
    private readonly Mouth? _mouth;
    private readonly Action _shutdown;
    private readonly Channel<(string Mode, JsonObject? Block)> _cues = Channel.CreateUnbounded<(string, JsonObject?)>();
    private readonly Queue<string> _journal = new();
    private Dictionary<string, Clip> _clips = new();
    private readonly Dictionary<string, double> _prevLoss = new();
    // What he was told to do in a corner and has not driven yet: his next pass there gets a verdict.
    private sealed record Advice(string Text, double At, string From, bool SkipPass);
    private readonly Dictionary<string, Advice> _advice = new();
    private readonly List<string> _sinceRadio = new();               // cues played since Radio's last turn
    private Rules _rules = Rules.Load();
    private DateTime _rulesStamp;
    private string _lang;
    private string? _cornersSent, _notesSent;
    private int _playedLap, _fuelWarnLap = -99;
    private double _lastProactive, _praiseAt;

    public Telemetry Tel { get; }
    public IReadOnlyList<Tool> Tools { get; }
    public AgentSession Radio { get; private set; } = null!;
    public AgentSession Writer { get; private set; } = null!;
    public Dictionary<string, int> Stats { get; } = new() { ["heard"] = 0, ["filtered"] = 0, ["silent"] = 0, ["answered"] = 0, ["cues"] = 0 };

    public Coach(Settings cfg, EngineLoop loop, Telemetry tel, Mouth? mouth, Action shutdown)
    {
        (_cfg, _loop, Tel, _mouth, _shutdown) = (cfg, loop, tel, mouth, shutdown);
        _lang = cfg.Language;
        tel.OnCorner = b => loop.Post(() => CornerEvent(b));
        tel.OnLap = lap => loop.Post(() => LapEvent(lap));
        tel.OnSession = () => loop.Post(SessionEvent);
        tel.OnFinish = () => loop.Post(FinishEvent);
        Tools = BuildTools();
    }

    public void OpenSessions(IAgentBackend backend, McpEndpoint car)
    {
        var effort = _cfg.Str("effort", "low");
        var radioPrompt = File.ReadAllText(Path.Combine(Paths.Prompts, "RADIO.md"))
            .Replace("@CODE@", Paths.Root.TrimEnd('\\')).Replace("@DATA@", Paths.Data)
            .Replace("@PREFS@", File.Exists(Paths.Prefs) ? File.ReadAllText(Paths.Prefs) : "(none yet)")
            .Replace("@DRIVER@", _cfg.Driver);
        // Radio is a full agent session (web, files, shell, subagents) - only the connectors stay out.
        Radio = new AgentSession(backend, new AgentSessionOptions("radio", radioPrompt, _cfg.Str("radio_model", "sonnet"),
            effort, Paths.Engineer, ToolAccess.Full, new[] { car }));
        Writer = new AgentSession(backend, new AgentSessionOptions("writer",
            File.ReadAllText(Path.Combine(Paths.Prompts, "WRITER.md")).Replace("@DRIVER@", _cfg.Driver),
            _cfg.Str("writer_model", "sonnet"), effort, Paths.Engineer, ToolAccess.None, Array.Empty<McpEndpoint>()));
    }

    // ------------------------------------------------------------------ tools Radio can call
    private static JsonObject Schema(string properties, params string[] required)
    {
        var s = new JsonObject { ["type"] = "object", ["properties"] = JsonNode.Parse(properties) };
        if (required.Length > 0) s["required"] = new JsonArray(required.Select(r => (JsonNode?)r).ToArray());
        return s;
    }

    private Tool OnLoop(string name, string description, JsonObject schema, Func<JsonObject, Task<string>> run) =>
        new(name, description, schema, args => _loop.Run(() => run(args)));

    private List<Tool> BuildTools() => new()
    {
        OnLoop("pit", "Set one pit-service item for the next stop. Speak the read-back before calling. " +
                      "items: fuel (value = litres to ADD), tires (all four; value = pressure kPa or 0 to keep), " +
                      "lf/rf/lr/rr (one tyre), clear_tires, windshield, clear_windshield, fast_repair, " +
                      "clear_fast_repair, clear_fuel, clear_all, compound (value = 0-based tyre compound index).",
            Schema("""{"item":{"type":"string"},"value":{"type":"integer"},"confirmed":{"type":"boolean"}}""", "item"),
            async args =>
            {
                var item = args.S("item") ?? "";
                if (item is "clear_all" or "fast_repair" && !args.B("confirmed"))
                    return "needs confirmation: ask the driver, then call again with confirmed=true";
                var (value, dry) = ((int)(args.D("value") ?? 0), _cfg.Bool("pit_dry_run", true));
                var result = await Task.Run(() => Tel.Pit(item, value, dry));
                Log.Info($"pit {Json.Str(args)} -> {result}");
                return result;
            }),

        OnLoop("corner_data", "Numbers for one corner: the driver's passes vs the reference - his last three in full " +
                              "(or the pass on a given lap), plus one short line for every pass of the session. " +
                              "corner = id such as T5; lap = lap number, optional.",
            Schema("""{"corner":{"type":"string"},"lap":{"type":"integer"}}""", "corner"),
            args =>
            {
                var id = (args.S("corner") ?? "").ToUpperInvariant();
                lock (Tel.Sync)
                {
                    var corner = Tel.Corners.FirstOrDefault(c => c.Id == id);
                    if (corner is null)
                        return Task.FromResult($"unknown corner {id}; known: {KnownCorners("none - no reference lap yet")}");
                    var all = Tel.History.Where(b => b.S("id") == id).ToList();
                    var passes = args.D("lap") is { } onLap ? all.Where(b => b.D("lap") == onLap).TakeLast(1).ToList() : all.TakeLast(3).ToList();
                    var o = new JsonObject
                    {
                        ["ref"] = Tel.RefMetrics.TryGetValue(id, out var m) ? Json.Node(m) : null,
                        ["passes"] = passes.Count > 0 ? new JsonArray(passes.Select(b => b.DeepClone()).ToArray())
                            : all.Count > 0 ? "no pass on that lap; see every_pass for the laps there are" : "no pass recorded yet this session",
                    };
                    if (all.Count > 0)
                        o["every_pass"] = new JsonArray(all.TakeLast(80).Select(b => (JsonNode?)new JsonObject
                        {
                            ["lap"] = b["lap"]?.DeepClone(), ["loss_s"] = b["loss_s"]?.DeepClone(),
                            ["vmin_kmh"] = (b["vmin_kmh"] as JsonObject).D("you"),
                            ["brake_start_m"] = (b["brake_start_m_from_lap_start"] as JsonObject).D("you"),
                            ["off_track"] = b.B("off_track") ? true : null,
                        }).ToArray());
                    if (passes.Count == 0) o["rival"] = Tel.RivalCorner(corner);
                    return Task.FromResult(Json.Str(o));
                }
            }),

        OnLoop("driving_trace", "Look back at how he actually drove ANY stretch of this session - every sample since the app " +
                                "started is recorded, practice, qualifying and race: speed, brake, throttle, steering, " +
                                "gear, yaw, slip angle, ABS, off-track. Works without a reference lap. Choose one: " +
                                "corner (id such as T5) with lap = lap number, or passes_back (0 = his latest pass " +
                                "there, 1 = the one before); lap alone or with from_m / to_m (lap distance) for any " +
                                "stretch of that lap; or a moment: seconds_ago = where the window starts, seconds = " +
                                "how long it is (default 15 and 15). About 60 lines come back, so a short stretch is " +
                                "detailed and a whole lap is coarse.",
            Schema("""
                   {"corner":{"type":"string"},"lap":{"type":"integer"},"passes_back":{"type":"integer"},
                    "from_m":{"type":"number"},"to_m":{"type":"number"},
                    "seconds_ago":{"type":"number"},"seconds":{"type":"number"}}
                   """),
            args => Task.FromResult(Tel.DrivingTrace((args.S("corner") ?? "").ToUpperInvariant(), (int)Math.Max(args.D("passes_back") ?? 0, 0),
                (int?)args.D("lap"), Math.Max(args.D("seconds_ago") ?? 15, 1), Math.Clamp(args.D("seconds") ?? 15, 2, 600),
                args.D("from_m"), args.D("to_m")))),

        OnLoop("watch_corner", "Call this whenever you tell him to do something specific in a corner. Code then checks his " +
                               "next pass through it and tells him right after the corner whether he did it and whether " +
                               "it worked. corner = id such as T5; advice = what you told him, in a few plain words.",
            Schema("""{"corner":{"type":"string"},"advice":{"type":"string"}}""", "corner", "advice"),
            args =>
            {
                var id = (args.S("corner") ?? "").ToUpperInvariant();
                lock (Tel.Sync)
                {
                    if (Tel.Corners.All(c => c.Id != id)) return Task.FromResult($"unknown corner {id}; known: {KnownCorners("none - no reference lap yet")}");
                    _advice[id] = new Advice(args.S("advice") ?? "", Clock.Now, "radio", Tel.CornerAt(Tel.Snap?.Dist ?? -1)?.Id == id);
                }
                return Task.FromResult($"watching {id}: after his next pass he hears whether it worked" +
                                       (ProactiveOn ? "" : " - but proactive speech is off right now, so he has to ask"));
            }),

        OnLoop("lap_summary", "Every lap of this session with its time, the time lost in each corner on each lap " +
                              "(loss_by_lap, seconds vs the reference, negative = faster), and for the latest passes " +
                              "the corners sorted by loss, biggest first.", Schema("{}"),
            _ =>
            {
                lock (Tel.Sync)
                {
                    var last = new List<JsonObject>();
                    foreach (var b in Tel.History)
                    {
                        var at = last.FindIndex(x => x.S("id") == b.S("id"));
                        if (at < 0) last.Add(b); else last[at] = b;
                    }
                    return Task.FromResult(Json.Str(new JsonObject
                    {
                        ["laps"] = Json.Node(Tel.Laps.TakeLast(80)), ["ref_lap_s"] = Tel.RefTime,
                        ["loss_by_lap"] = new JsonObject(Tel.History.GroupBy(b => (int)(b.D("lap") ?? 0)).TakeLast(60)
                            .Select(g => new KeyValuePair<string, JsonNode?>("lap " + g.Key, string.Join(" ",
                                g.Select(b => FormattableString.Invariant($"{b.S("id")}:{b.D("loss_s") ?? 0:0.00}{(b.B("off_track") ? "(off)" : "")}")))))),
                        ["corners_by_loss"] = new JsonArray(last.OrderByDescending(b => b.D("loss_s") ?? 0).Take(6)
                            .Select(b => (JsonNode?)new JsonObject
                            {
                                ["c"] = b["c"]?.DeepClone(), ["loss_s"] = b["loss_s"]?.DeepClone(),
                                ["worst_phase"] = b["worst_phase"]?.DeepClone(),
                            }).ToArray()),
                    }));
                }
            }),

        OnLoop("rivals", "Opponents in the driver's class right now: position, driver, iRating, best and last lap, gap " +
                         "to the driver (negative = ahead), who is in the pits; plus the fastest rival lap recorded on " +
                         "this car/track (kept between sessions). Per-corner rival numbers are in corner_data.", Schema("{}"),
            _ =>
            {
                var standings = Tel.Standings();
                var rival = Tel.Rival;
                return Task.FromResult(Json.Str(new JsonObject
                {
                    ["standings"] = new JsonArray(standings.Take(30).Select(r => r?.DeepClone()).ToArray()),
                    ["fastest_recorded_rival_lap"] = rival is null ? null : new JsonObject
                    {
                        ["driver"] = rival.Driver, ["lap_s"] = Math.Round(rival.Lap, 3), ["set"] = rival.When,
                    },
                }));
            }),

        OnLoop("incident", "What happened around the driver in a crash or contact: for each recent incident (and for " +
                           "the last seconds right now) the cars near him second by second - distance ahead/" +
                           "behind, their speed, who went off track - plus his own speed. Use it when he asks " +
                           "what happened / who hit him. seconds_ago: look at a moment that far back (max 40) " +
                           "instead of the recorded incidents.",
            Schema("""{"seconds_ago":{"type":"number"}}"""),
            args =>
            {
                var reports = new JsonArray();
                lock (Tel.Sync)
                {
                    if (args.D("seconds_ago") is { } ago and not 0 && Tel.TraceEnd is { } end)
                    {
                        if (Tel.IncidentReport(end - Math.Min(ago, 40)) is { } at) reports.Add(at);
                    }
                    else
                    {
                        foreach (var r in Tel.Incidents.TakeLast(2))
                        {
                            var copy = (JsonObject)r.DeepClone();
                            copy["seconds_ago"] = (int)Math.Round(Clock.Now - (copy.D("wall") ?? Clock.Now));
                            copy.Remove("wall");
                            reports.Add(copy);
                        }
                        if (Tel.IncidentPending || reports.Count == 0)        // it has just happened: not frozen yet
                        {
                            var live = Tel.IncidentReport() ?? new JsonObject { ["note"] = "no position data yet" };
                            live["seconds_ago"] = "last 12 s, live";
                            reports.Add(live);
                        }
                    }
                }
                var text = Json.Str(reports);
                return Task.FromResult(text.Length > 14000 ? text[..14000] : text);
            }),

        OnLoop("telemetry", "Read ANY live iRacing variable (everything the sim's SDK exposes: tyres, temperatures, " +
                            "pressures, brake bias, TC/ABS settings, weather, flags, pit service, per-car arrays " +
                            "CarIdx*...). Pass names = exact variable names to get current values, or search = " +
                            "words to find variable names with units and descriptions (empty search lists all).",
            Schema("""{"names":{"type":"array","items":{"type":"string"}},"search":{"type":"string"}}"""),
            args =>
            {
                lock (Tel.Sync)
                {
                    if (args["names"] is JsonArray { Count: > 0 } names)
                    {
                        var text = Json.Str(Tel.VarRead(names.Select(n => n?.ToString() ?? "")));
                        return Task.FromResult(text.Length > 9000 ? text[..9000] : text);
                    }
                    return Task.FromResult(Tel.VarSearch(args.S("search") ?? ""));
                }
            }),

        OnLoop("shutdown", "Switch yourself off completely (the coach stops; the driver has to start it " +
                           "again from the PC). Only when he clearly asks you to turn off / shut down / " +
                           "вимкнись / зупинись зовсім - not for 'be quiet' (that is set_rules). Say goodbye in " +
                           "a few words first, then call this.", Schema("{}"),
            _ =>
            {
                Log.Info("shutdown requested by voice");
                Task.Delay(4000).ContinueWith(t => _shutdown());              // let the goodbye finish playing
                return Task.FromResult("shutting down in 4 seconds");
            }),

        OnLoop("session_info", "Read the sim's session data: section = WeekendInfo (track, weather, rules), " +
                               "SessionInfo (sessions, results, fastest laps), DriverInfo (all drivers, cars, " +
                               "iRating, tyre compounds), CarSetup (the driver's current setup), SplitTimeInfo (sectors), " +
                               "QualifyResultsInfo, RadioInfo, CameraInfo. path narrows it, dot-separated, list " +
                               "indexes as numbers, e.g. section=SessionInfo path=Sessions.2.ResultsPositions.",
            Schema("""{"section":{"type":"string"},"path":{"type":"string"}}""", "section"),
            args =>
            {
                lock (Tel.Sync) return Task.FromResult(Tel.Info(args.S("section") ?? "", args.S("path") ?? ""));
            }),

        OnLoop("set_rules", "Change how the engineer behaves. Pass only what changes. mode: coach (cues before " +
                            "corners where he loses time) | guide (a cue before every corner, for learning a " +
                            "track) | quiet (answers only). verbosity: short | normal | detailed. mute_corners / " +
                            "focus_corners: full new lists of corner ids. quiet_minutes: no proactive speech " +
                            "for N minutes (0 cancels). address_word: if non-empty, only phrases containing it " +
                            "are answered.",
            Schema("""
                   {"mode":{"type":"string","enum":["coach","guide","quiet"]},
                    "verbosity":{"type":"string","enum":["short","normal","detailed"]},
                    "mute_corners":{"type":"array","items":{"type":"string"}},
                    "focus_corners":{"type":"array","items":{"type":"string"}},
                    "quiet_minutes":{"type":"number"},"address_word":{"type":"string"}}
                   """),
            args =>
            {
                var r = Rules.Load();
                if (args.S("mode") is { } mode) r.Mode = mode;
                if (args.S("verbosity") is { } verbosity) r.Verbosity = verbosity;
                if (args.ContainsKey("address_word")) r.AddressWord = args.S("address_word") ?? "";
                if (args["mute_corners"] is JsonArray mute) r.MuteCorners = mute.Select(c => c!.ToString().ToUpperInvariant()).ToList();
                if (args["focus_corners"] is JsonArray focus) r.FocusCorners = focus.Select(c => c!.ToString().ToUpperInvariant()).ToList();
                if (args.D("quiet_minutes") is { } minutes) r.MuteUntil = minutes != 0 ? (long)(Clock.Now + 60 * minutes) : 0;
                r.Save();
                ApplyRules(r);
                var note = r.Mode == "guide" && Tel.Ref is null
                    ? " | guide mode needs one clean lap first: there is no reference lap for this car/track yet" : "";
                return Task.FromResult("rules now: " + Json.Str(r) + note);
            }),

        OnLoop("name_corner", "Save the name the driver uses for a corner (shown in CORNERS and in cues).",
            Schema("""{"corner":{"type":"string"},"name":{"type":"string"}}""", "corner", "name"),
            args => Task.FromResult(EditCorner(args.S("corner") ?? "", c => c.Name = args.S("name") ?? "", "name", args.S("name")))),

        OnLoop("add_marker", "Save the driver's own visual reference for a corner (e.g. 'brake at the 100 board'). " +
                             "It is used in guide cues. Omit corner to use the corner he is in or just left.",
            Schema("""{"corner":{"type":"string"},"marker":{"type":"string"}}""", "marker"),
            args =>
            {
                var id = args.S("corner");
                if (string.IsNullOrEmpty(id))
                    lock (Tel.Sync)
                    {
                        var dist = Tel.Snap?.Dist ?? 0;
                        id = (Tel.CornerAt(dist) ?? Tel.Corners.LastOrDefault(c => c.End < dist))?.Id;
                    }
                if (string.IsNullOrEmpty(id)) return Task.FromResult("no corner known at this position; ask which corner");
                return Task.FromResult(EditCorner(id, c => c.Marker = args.S("marker"), "marker", args.S("marker")));
            }),
    };

    private string KnownCorners(string none) => Tel.Corners.Count > 0 ? string.Join(", ", Tel.Corners.Select(c => c.Id)) : none;

    private string EditCorner(string id, Action<Corner> edit, string field, string? value)
    {
        id = id.ToUpperInvariant();
        lock (Tel.Sync)
        {
            if (Tel.Corners.FirstOrDefault(c => c.Id == id) is not { } corner)
                return $"unknown corner {id}; known: {KnownCorners("none yet")}";
            edit(corner);
            Tel.SaveMap();
        }
        _cornersSent = null;
        return $"saved: {id} {field} = {value}";
    }

    // ------------------------------------------------------------------ rules
    private void ApplyRules(Rules r)
    {
        var oldMode = _rules.Mode;
        _rules = r;
        if (r.Mode != oldMode)
        {
            _clips = _clips.Where(kv => !kv.Value.Persistent).ToDictionary(kv => kv.Key, kv => kv.Value);
            if (r.Mode == "guide") _cues.Writer.TryWrite(("guide", null));
        }
        foreach (var id in r.MuteCorners) _clips.Remove(id);
    }

    private void WatchRules()
    {
        DateTime stamp;
        try { stamp = File.GetLastWriteTimeUtc(Paths.Rules); }
        catch { return; }
        if (stamp == _rulesStamp) return;
        _rulesStamp = stamp;
        ApplyRules(Rules.Load());
    }

    private bool ProactiveOn => _cfg.Bool("proactive", true) && _rules.Mode != "quiet" && Clock.Now >= _rules.MuteUntil;

    // ------------------------------------------------------------------ reactive: the driver speaks
    public void OnPhrase(string text, string lang)
    {
        Stats["heard"]++;
        var words = Word.Matches(text).Count;
        var address = _rules.AddressWord.ToLowerInvariant();
        if ((words < 2 && !AlwaysPass.IsMatch(text)) || (address != "" && !text.ToLowerInvariant().Contains(address))
            || (_mouth?.HeardSelf(text) ?? false))
        {
            Stats["filtered"]++;
            Log.Info("heard, filtered out: " + text);
            return;
        }
        _ = RadioTurn(text, lang);
    }

    public void OnPartial(string text)
    {
        if (_cfg.Bool("barge_in", false) && _mouth is { Speaking: true } && text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 2)
            _mouth.Stop();
    }

    public async Task RadioTurn(string text, string lang)
    {
        var state = Tel.State();
        state["rules"] = _rules.NonDefault();
        if (_advice.Count > 0)
            state["advice_not_yet_driven"] = new JsonArray(_advice.Select(kv => (JsonNode?)new JsonObject
            {
                ["corner"] = kv.Key, ["told"] = kv.Value.Text,
            }).ToArray());
        var prompt = new StringBuilder($"DRIVER[{lang}]: \"{text.Replace('"', '\'')}\"\nSTATE: {Json.Str(state)}");
        if (_sinceRadio.Count > 0)
        {
            prompt.Append("\nCUES: ").Append(string.Join(" || ", _sinceRadio.TakeLast(8)));
            _sinceRadio.Clear();
        }
        var corners = Json.Str(Tel.CornerList());
        if (corners != _cornersSent && Tel.Corners.Count > 0)
        {
            _cornersSent = corners;
            prompt.Append("\nCORNERS: ").Append(corners);
        }
        prompt.Append(Notebook());
        var sink = new SpeechSink(_mouth, lang);
        Log.Info($"DRIVER[{lang}]: {text}");
        try
        {
            await Radio.Ask(prompt.ToString(), sink);
        }
        catch (Exception e)
        {
            Log.Error("radio turn failed: " + e.Message);
            return;
        }
        var spoken = string.Join(" ", sink.Said);
        if (spoken != "")
        {
            // Cues follow the language the driver talks to the engineer in. A stray "Thank you" or a phrase meant for
            // other drivers must not flip them: the configured language comes back on any answered phrase, any other
            // language needs a real sentence that the engineer answered.
            if (lang != _lang && (lang == _cfg.Language || Word.Matches(text).Count >= 4))
            {
                Log.Info("cue language -> " + lang);
                _lang = lang;
                _clips = _clips.Where(kv => kv.Value.Lang == lang).ToDictionary(kv => kv.Key, kv => kv.Value);
            }
            Stats["answered"]++;
            Remember($"DRIVER: {text} | ENGINEER: {spoken}");
            Log.Info("ENGINEER: " + spoken);
        }
        else
        {
            Stats["silent"]++;
            Log.Info("ENGINEER: <silent>");
        }
        Tel.ReloadMap();
    }

    private void Remember(string line)
    {
        _journal.Enqueue(line);
        while (_journal.Count > 6) _journal.Dequeue();
    }

    // ------------------------------------------------------------------ the engineer's own notebook
    /// <summary>Files the engineer keeps itself, in its working folder: one about the driver, one per car+track.</summary>
    private List<(string Name, string Path)> NoteFiles()
    {
        var files = new List<(string, string)> { ("driver.md", Path.Combine(Paths.Engineer, "driver.md")) };
        if (Tel.Key is { } key) files.Add(($"tracks/{key}.md", Path.Combine(Paths.Tracks, key + ".md")));
        return files;
    }

    /// <summary>NOTEBOOK block for a prompt - only when the notes or the car/track changed since it was last sent.</summary>
    private string Notebook(bool force = false)
    {
        var (parts, signature) = (new List<string>(), new StringBuilder());
        foreach (var (name, path) in NoteFiles())
        {
            var (text, stamp) = ("", 0L);
            try
            {
                text = File.ReadAllText(path).TrimStart('﻿').Trim();
                stamp = File.GetLastWriteTimeUtc(path).Ticks;
            }
            catch { }
            signature.Append(name).Append(':').Append(stamp).Append(';');
            parts.Add($"--- {name}{(text == "" ? " (does not exist yet)" : "")}\n{Tail(text, 4000)}");
        }
        if (signature.ToString() == _notesSent && !force) return "";
        _notesSent = signature.ToString();
        return "\nNOTEBOOK (your own notes, read and written by you):\n" + string.Join("\n", parts);
    }

    private static string Tail(string s, int n) => s.Length > n ? s[^n..] : s;

    private string TrackNotes()
    {
        try { return Tail(File.ReadAllText(Path.Combine(Paths.Tracks, Tel.Key + ".md")).TrimStart('﻿').Trim(), 1500); }
        catch { return ""; }
    }

    // ------------------------------------------------------------------ proactive: cues
    private void SessionEvent()
    {
        _clips.Clear();
        _advice.Clear();
        _cornersSent = null;
        if (_rules.Mode == "guide") _cues.Writer.TryWrite(("guide", null));
    }

    private void CornerEvent(JsonObject blk)
    {
        var id = blk.S("id") ?? "";
        if (_clips.TryGetValue(id, out var old) && !old.Persistent) _clips.Remove(id);
        Advice? told = null;
        if (_advice.TryGetValue(id, out var given))
        {
            if (given.SkipPass) _advice[id] = given with { SkipPass = false };    // told while already in this corner
            else
            {
                _advice.Remove(id);
                if (Clock.Now - given.At < 900) told = given;
            }
        }
        if (!ProactiveOn || _rules.MuteCorners.Contains(id)) return;
        var loss = blk.D("loss_s") ?? 0;
        var threshold = _cfg.Num("min_loss_s", 0.12);
        if (told is not null)                                        // he was told what to do here: always say how it went
        {
            _prevLoss[id] = loss;
            _cues.Writer.TryWrite(("after", With(blk, ("advice", told.Text), ("advice_from", told.From))));
            if (_rules.Mode == "coach" && loss >= threshold) _cues.Writer.TryWrite(("coach", blk));
            return;
        }
        if (_rules.Mode != "coach") return;
        double? prev = _prevLoss.TryGetValue(id, out var p) ? p : null;
        _prevLoss[id] = loss;
        var after = _cfg.Bool("after_corner", true);
        // a good pass is worth a word too: clearly faster than his best, or a corner he just fixed
        if (after && !blk.B("off_track") && Clock.Now - _praiseAt > 25 &&
            (loss <= -0.10 || (prev is { } before && before >= threshold + 0.08 && loss <= 0.03)))
        {
            _praiseAt = Clock.Now;
            var good = (JsonObject)blk.DeepClone();
            good["good"] = true;
            good["was_loss_s"] = prev;
            _cues.Writer.TryWrite(("after", good));
            return;
        }
        if (loss >= threshold || _rules.FocusCorners.Contains(id))
        {
            _cues.Writer.TryWrite(("coach", blk));
            if (after) _cues.Writer.TryWrite(("after", blk));        // right away: what went wrong in the corner just driven
        }
    }

    private void FinishEvent()
    {
        Log.Info("race finished: debrief");
        _clips.Clear();
        var state = Tel.State();
        lock (Tel.Sync) state["laps"] = Json.Node(Tel.Laps.TakeLast(30));
        _ = Radio.Ask(
            $"SYSTEM: the driver has just taken the chequered flag - the race is over. Speak to him now, in {Settings.LangName(_lang)}: a " +
            "debrief of three or four short sentences - finishing position, his best lap, incidents, one thing " +
            "he did well and one thing to work on next time. Call `rivals` and `lap_summary` first for the " +
            "facts; use only numbers you have. Afterwards add two or three lines about this race to the track " +
            $"notes file in your notebook (date, result, best lap, what to work on).\nSTATE: {Json.Str(state)}{Notebook(true)}",
            new SpeechSink(_mouth, _lang));
    }

    private void LapEvent(LapInfo lap)
    {
        _playedLap = 0;
        if (lap.NewRef && _rules.Mode == "guide") _cues.Writer.TryWrite(("guide", null));
        var (perLap, left, fuel) = (Tel.FuelPerLap(), Tel.LapsLeft(), Tel.Snap?.Fuel);
        if (ProactiveOn && perLap is { } fpl and not 0 && left is { } laps and not 0 && fuel is { } f && f / fpl < laps
            && lap.Lap - _fuelWarnLap >= 5 && Tel.SessionType().Contains("race", StringComparison.OrdinalIgnoreCase))
        {
            _fuelWarnLap = lap.Lap;
            _cues.Writer.TryWrite(("strategy", new JsonObject
            {
                ["c"] = "FUEL", ["id"] = "FUEL", ["fuel_laps"] = Math.Round(f / fpl, 1), ["laps_left"] = laps,
                ["fuel_per_lap_l"] = Math.Round(fpl, 2), ["fuel_short_by_l"] = Math.Round(fpl * laps - f, 1),
            }));
        }
    }

    /// <summary>Words that fit on the straight before corner c at reference pace. Call with Tel.Sync held.</summary>
    private int MaxWords(Corner c, bool focus = false)
    {
        if (Tel.Ref is not { } r) return 0;
        var i = Tel.Corners.IndexOf(c);
        var prevEnd = i > 0 ? Tel.Corners[i - 1].End : r.X0;
        var (a, b) = (Math.Min(Math.Max(prevEnd - r.X0, 0), r.N - 1), Math.Min(Math.Max(Tel.BrakeTarget(c) - r.X0, 0), r.N - 1));
        var window = b > a ? r.T[b] - r.T[a] : 0.0;
        if (i == 0) window = Math.Max(window, 6.0);                  // start/finish straight continues from last lap
        var rate = _lang == "en" ? 2.5 : 2.0;
        return (int)Math.Max(0, Math.Min((window - 2.5) * rate, focus ? 18 : 12));
    }

    public async Task RunWriter(CancellationToken ct)
    {
        await Writer.Ready.WaitAsync(ct);
        while (true)
        {
            var items = new List<(string Mode, JsonObject? Block)> { await _cues.Reader.ReadAsync(ct) };
            while (_cues.Reader.TryRead(out var more)) items.Add(more);
            try
            {
                foreach (var mode in new[] { "after", "guide", "strategy", "coach" })
                {
                    var batch = items.Where(i => i.Mode == mode).Select(i => i.Block).ToList();
                    if (batch.Count > 0) await Write(mode, batch);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Log.Error("writer batch failed", e); }
        }
    }

    private static JsonObject With(JsonObject source, params (string Key, JsonNode? Value)[] extra)
    {
        var copy = (JsonObject)source.DeepClone();
        foreach (var (k, v) in extra) copy[k] = v;
        return copy;
    }

    private async Task Write(string mode, List<JsonObject?> batch)
    {
        var lang = _lang;
        var verdict = false;
        var data = new List<JsonObject>();
        lock (Tel.Sync)
        {
            var tel = Tel;
            if (mode == "guide")
            {
                if (tel.Ref is null) return;
                foreach (var c in tel.Corners)
                {
                    if (!tel.RefMetrics.TryGetValue(c.Id, out var reference) || c.Flat || _rules.MuteCorners.Contains(c.Id)) continue;
                    var d = Analysis.GuideLine(c, reference);
                    var words = MaxWords(c, true);
                    if (words < 3) continue;
                    d["max_words"] = words;
                    d["id"] = c.Id;
                    data.Add(d);
                }
            }
            else if (mode == "strategy")
            {
                data.Add(With(batch[^1]!, ("max_words", 12)));
            }
            else if (mode == "after")
            {
                // one remark: the corner he was given advice for, else the biggest swing of this bunch
                var b = batch.LastOrDefault(x => x!.ContainsKey("advice")) ?? batch.MaxBy(x => Math.Abs(x.D("loss_s") ?? 0))!;
                verdict = b.ContainsKey("advice");
                var dist = tel.Snap?.Dist ?? 0;                               // words that fit before the next braking point
                var target = tel.Corners.Where(c => !c.Flat).Select(tel.BrakeTarget).Cast<int?>().FirstOrDefault(x => x > dist);
                var t = target is { } tgt ? tel.TimeTo(tgt) ?? 0 : 8.0;
                var words = (int)Math.Min((t - 2.2) * 2.0, verdict ? 10 : 8); // ~1.5 s to write and voice it, 2 words/s
                if (verdict) words = Math.Max(words, 6);                      // no room now: it waits for the next straight
                if (words < 3) return;
                data.Add(With(b, ("id", "AFTER"), ("max_words", words)));
            }
            else
            {
                var newest = new List<JsonObject>();                          // newest pass per corner
                foreach (var b in batch)
                {
                    var at = newest.FindIndex(x => x.S("id") == b.S("id"));
                    if (at < 0) newest.Add(b!); else newest[at] = b!;
                }
                foreach (var b in newest)
                {
                    var id = b.S("id") ?? "";
                    if (tel.Corners.FirstOrDefault(c => c.Id == id) is not { } corner || _rules.MuteCorners.Contains(id)) continue;
                    var focus = _rules.FocusCorners.Contains(id);
                    var words = MaxWords(corner, focus);
                    if (words >= 3) data.Add(With(b, ("max_words", words), ("focus", focus)));
                }
            }
        }
        if (data.Count == 0) return;
        var source = new Dictionary<string, string>();
        foreach (var d in data) source[d.S("id") ?? ""] = Json.Str(d);
        var prefs = "";
        try { prefs = string.Join(" ", File.ReadAllLines(Paths.Prefs).Where(l => l.StartsWith('-'))); } catch { }
        var prompt = $"LANG: {lang}\nMODE: {mode}\nRULES: {Json.Str(_rules)}\nPREFS: {(prefs == "" ? "-" : prefs)}\n" +
                     $"TRACK NOTES: {(TrackNotes().Replace("\n", " | ") is { Length: > 0 } notes ? notes : "-")}\n" +
                     $"RADIO: {(_journal.Count > 0 ? string.Join(" || ", _journal) : "-")}\nDATA:\n{string.Join("\n", source.Values)}";
        var answer = await Writer.Ask(prompt);
        foreach (var raw in answer.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith('{')) continue;
            JsonNode? cue;
            try { cue = JsonNode.Parse(line); }
            catch { continue; }
            var (id, text) = (cue.S("id") ?? "", (cue.S("text") ?? "").Trim());
            if (text == "" || cue.B("skip") || !source.TryGetValue(id, out var facts)) continue;
            var invented = Regex.Matches(text, @"\d+").Select(m => m.Value).Where(n => n.Length >= 2 && !facts.Contains(n)).ToList();
            if (invented.Count > 0)                                           // a number that is not in the data: drop the cue
            {
                Log.Warn($"cue for {id} dropped, numbers [{string.Join(", ", invented)}] not in data: {text}");
                continue;
            }
            byte[] pcm;
            try { pcm = _mouth is null ? new byte[48000] : await _mouth.Render(text, lang); }
            catch (Exception e)
            {
                Log.Error("cue render failed: " + e.Message);
                continue;
            }
            var clip = new Clip(id, text, pcm, lang, mode == "guide", mode is "strategy" or "after",
                mode == "after" ? Clock.Now + (verdict ? 25 : 8) : 0, verdict);
            if (!verdict && _clips.TryGetValue(id, out var waiting) && waiting.Verdict && Clock.Now < waiting.Until) continue;
            _clips[id] = clip;
            Log.Info($"cue ready {id} ({clip.Dur:0.0}s): {text}");
        }
    }

    /// <summary>20 Hz: release a cached cue so that it ends before the braking point, or not at all.</summary>
    public async Task RunScheduler(CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(50, ct);
            WatchRules();
            if (_clips.Count == 0 || !ProactiveOn) continue;
            var now = Clock.Now;
            if (Tel.Gate() is not null || Radio.Busy || _mouth is { Speaking: true } || now - _lastProactive < 2.0
                || (_mouth is not null && now - _mouth.LastEnd < 2.0)) continue;
            lock (Tel.Sync)
            {
                var dist = Tel.Snap?.Dist ?? 0;
                var margin = _rules.Mode == "guide" ? 2.0 : 1.0;
                var next = Tel.Corners.FirstOrDefault(c => Tel.BrakeTarget(c) > dist);
                foreach (var stale in _clips.Where(kv => kv.Value.Until != 0 && now > kv.Value.Until).Select(kv => kv.Key).ToList())
                    _clips.Remove(stale);
                var (t, clip) = (99.0, (Clip?)null);                 // past the last braking point: run to the line
                if (next is not null)
                {
                    if (Tel.TimeTo(Tel.BrakeTarget(next)) is not { } time) continue;
                    (t, clip) = (time, _clips.GetValueOrDefault(next.Id));
                }
                if (clip is not null && clip.Dur + 0.5 <= t && t <= clip.Dur + margin + 0.6)
                {
                    if (clip.Persistent || _rules.FocusCorners.Contains(next!.Id) || _playedLap < _cfg.Int("max_cues_per_lap", 3))
                        Release(clip);
                    continue;
                }
                var anywhere = _clips.Values.FirstOrDefault(c => c.Anywhere);
                if (anywhere is not null && t >= anywhere.Dur + (anywhere.Until != 0 ? 0.6 : 2.0)
                    && !(clip is not null && t <= clip.Dur + margin + 3.0))
                    Release(anywhere);
            }
        }
    }

    private void Release(Clip clip)
    {
        Log.Info($"cue play {clip.Id}: {clip.Text}");
        _mouth?.Play(clip.Pcm, clip.Text);
        _lastProactive = Clock.Now;
        if (!clip.Anywhere) _playedLap++;
        Stats["cues"]++;
        var said = clip.Anywhere ? $"CUE: {clip.Text}" : $"CUE before {clip.Id}: {clip.Text}";
        Remember(said);
        _sinceRadio.Add(said);
        if (_sinceRadio.Count > 12) _sinceRadio.RemoveAt(0);
        if (!clip.Persistent && !clip.Anywhere) _advice[clip.Id] = new Advice(clip.Text, Clock.Now, "cue", false);
        if (!clip.Persistent) _clips.Remove(clip.Id);
    }

    public async Task WarmUp()
    {
        await Task.WhenAll(Radio.Ready, Writer.Ready);
        await Task.WhenAll(
            Radio.Ask("DRIVER[en]: \"(system check, not the driver - reply <silent/>)\"\nSTATE: {}"),
            Writer.Ask("LANG: en\nMODE: coach\nRULES: {}\nPREFS: -\nRADIO: -\nDATA:\n" +
                       "{\"c\":\"T0\",\"id\":\"T0\",\"max_words\":0,\"note\":\"system check, skip\"}"));
        Log.Info("sessions warm");
        var lang = _cfg.Language;
        await Radio.Ask($"SYSTEM: you have just come online. Greet the driver in {Settings.LangName(lang)} in one short sentence " +
                        "so he knows you are on the radio; if STATE has a reference lap or a rival lap, " +
                        $"you may mention it in a few words.\nSTATE: {Json.Str(Tel.State())}{Notebook(true)}",
            new SpeechSink(_mouth, lang));
    }
}
