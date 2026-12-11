using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using RaceEngineer.Engine.Agents;
using RaceEngineer.Engine.Laps;
using RaceEngineer.Engine.Tools;
using RaceEngineer.Engine.Voice;

namespace RaceEngineer.Engine;

/// <summary>
/// Turns streamed text into spoken sentences. A leading &lt;silent/&gt; suppresses the speech of the block;
/// &lt;before corner="T3"&gt;...&lt;/before&gt; is never spoken here - it is collected as a cue for that corner.
/// </summary>
public sealed class SpeechSink
{
    private static readonly Regex Sentence = new("^(.*?[.!?…]+[\"»)]?)\\s+(.*)$", RegexOptions.Singleline);
    private static readonly Regex Markup = new("<[^>]*>|[*_`#]");
    private static readonly Regex Before = new("<before\\s+corner\\s*=\\s*[\"']?([^\"'>\\s]+)[\"']?\\s*>(.*?)</before\\s*>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private readonly Mouth? _mouth;
    private readonly string _lang;
    private readonly bool _logLive;
    private readonly double _t0 = Clock.Now;
    private string _buf = "";
    private bool _decided, _silent;
    public List<string> Said { get; } = new();
    public List<(string Corner, string Text)> Cues { get; } = new();

    public SpeechSink(Mouth? mouth, string lang, bool logLive = true) => (_mouth, _lang, _logLive) = (mouth, lang, logLive);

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
        TakeCues();
        // text behind a cue that is still being written, or behind half a tag, waits
        var hold = _buf.IndexOf("<before", StringComparison.OrdinalIgnoreCase);
        if (hold < 0 && _buf.LastIndexOf('<') is var lt and >= 0 && _buf.IndexOf('>', lt) < 0) hold = lt;
        var (head, tail) = hold >= 0 ? (_buf[..hold], _buf[hold..]) : (_buf, "");
        while (Sentence.Match(head) is { Success: true } m)
        {
            Say(m.Groups[1].Value);
            head = m.Groups[2].Value;
        }
        _buf = head + tail;
    }

    public void EndBlock()
    {
        TakeCues();
        if (!_silent) Say(Regex.Replace(_buf, "<before.*", "", RegexOptions.Singleline | RegexOptions.IgnoreCase));
        (_buf, _decided, _silent) = ("", false, false);
    }

    private void TakeCues()
    {
        if (!_buf.Contains("</before", StringComparison.OrdinalIgnoreCase)) return;
        _buf = Before.Replace(_buf, m =>
        {
            Cues.Add((m.Groups[1].Value.ToUpperInvariant(), Markup.Replace(m.Groups[2].Value, "").Trim()));
            return " ";
        });
    }

    private void Say(string s)
    {
        s = Markup.Replace(s, "").Trim();
        if (s.Length <= 1) return;
        Said.Add(s);
        if (_logLive) Log.Info($"say +{Clock.Now - _t0:0.00}s: {s}");
        _mouth?.Say(s, _lang);
    }
}

/// <summary>A cue that is already voiced and waits for its place on the track.</summary>
public sealed record Clip(string Id, string Text, byte[] Pcm, string Lang, bool Persistent = false, bool Anywhere = false, double Until = 0)
{
    // Persistent: guide cues replay every lap. Anywhere: a remark for right now, on any stretch where it fits.
    // Until: such a remark goes stale and is not played after this time.
    public double Dur => Pcm.Length / 2.0 / Audio.OutRate;
}

/// <summary>
/// The engineer: ONE long-lived agent session. The driver's phrases go into it, and so does a raw line about
/// every corner he drives; the model decides in that same chat whether to say anything, so what the driver
/// told it and what it told the driver are always in front of it.
/// Code measures, and decides WHEN a sentence may be played. The model decides WHETHER and WHAT.
/// Everything here runs on the coach loop.
/// </summary>
public sealed class Coach
{
    private static readonly Regex AlwaysPass = new("бокс|піт|pit|box|стоп|stop|тихо|quiet|мовч", RegexOptions.IgnoreCase);
    private static readonly Regex Word = new(@"\w+");
    private const string Now = "NOW";                                // the clip id of a remark for right now

    private readonly Settings _cfg;
    private readonly EngineLoop _loop;
    private readonly Mouth? _mouth;
    private readonly Action _shutdown;
    private readonly List<string> _events = new();                   // telemetry lines the model has not seen yet
    private List<string> _inFlightEvents = new();                    // lines sent to an EventTurn in case it gets interrupted
    private Dictionary<string, Clip> _clips = new();
    private Rules _rules = Rules.Load();
    private DateTime _rulesStamp;
    private string _lang;
    private string? _cornersSent, _notesSent;
    private int _playedLap, _fuelWarnLap = -99, _driverTurns, _turnNo;
    private double _lastProactive, _proactivePlayingUntil;
    private bool _wake, _eventTurn, _eventInModel, _abandon, _rollingOver;

    public Telemetry Tel { get; }
    public IReadOnlyList<Tool> Tools { get; }
    public AgentSession Radio { get; private set; } = null!;
    public Dictionary<string, int> Stats { get; } = new() { ["heard"] = 0, ["filtered"] = 0, ["silent"] = 0, ["answered"] = 0, ["corners"] = 0, ["cues"] = 0 };

    public Coach(Settings cfg, EngineLoop loop, Telemetry tel, Mouth? mouth, Action shutdown)
    {
        (_cfg, _loop, Tel, _mouth, _shutdown) = (cfg, loop, tel, mouth, shutdown);
        _lang = cfg.Language;
        tel.OnCorner = b => loop.Post(() => CornerEvent(b));
        tel.OnLap = lap => loop.Post(() => LapEvent(lap));
        tel.OnIncident = rep => loop.Post(() => IncidentEvent(rep));
        tel.OnAlert = (line, wake) => loop.Post(() => Event(line, wake));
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
        // a full agent session (web, files, shell, subagents) - only the connectors stay out
        Radio = new AgentSession(backend, new AgentSessionOptions("radio", radioPrompt, _cfg.Str("radio_model", "sonnet"),
            effort, Paths.Engineer, ToolAccess.Full, new[] { car }));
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

    /// <summary>Read-only telemetry tool: runs directly on the MCP thread under Tel.Sync with zero coach-loop delay.</summary>
    private static Tool Direct(string name, string description, JsonObject schema, Func<JsonObject, string> run) =>
        new(name, description, schema, args => Task.FromResult(run(args)));

    private List<Tool> BuildTools() => new()
    {
        new Tool("pit", "Set ONE or MANY pit-service items for the next stop in a single call. Speak the read-back before calling. " +
                        "Batch fields (combine freely in one call): fuel_l (litres to ADD; 0 clears fuel), clear_fuel (bool), " +
                        "tires ('all'|'left'|'right'|'front'|'rear'|'clear' or array ['lf','rf','lr','rr']), pressure_kpa (100..250 or 0 to keep), " +
                        "pressures_kpa ({lf,rf,lr,rr}), compound (0-based tyre compound index), windshield (bool), fast_repair (bool), clear_all (bool). " +
                        "Legacy single-item form also works: item (fuel|tires|lf|rf|lr|rr|clear_tires|windshield|clear_windshield|fast_repair|clear_fast_repair|clear_fuel|clear_all|compound) + value. " +
                        "clear_all and fast_repair=true require confirmed=true after the driver confirms.",
            Schema("""
                   {"item":{"type":"string"},"value":{"type":"integer"},"fuel_l":{"type":"number"},"clear_fuel":{"type":"boolean"},
                    "tires":{},"pressure_kpa":{"type":"integer"},"pressures_kpa":{"type":"object"},
                    "compound":{"type":"integer"},"windshield":{"type":"boolean"},"fast_repair":{"type":"boolean"},
                    "clear_all":{"type":"boolean"},"confirmed":{"type":"boolean"}}
                   """),
            async args =>
            {
                var dry = _cfg.Bool("pit_dry_run", true);
                var result = await Task.Run(() => Tel.PitBatch(args, dry));
                Log.Info($"pit {Json.Str(args)} -> {result}");
                return result;
            }),

        Direct("pit_status", "Instant full pitbox state: what service is currently queued (fuel litres, which tyres, tyre pressures, " +
                             "compound, windshield, fast repair), repair time left (mandatory + optional), fast repairs available/used, " +
                             "pit speed limit, on pit road / in stall, and fuel needed to finish.", Schema("{}"),
            _ => Json.Str(Tel.PitStatus(_cfg.Bool("pit_dry_run", true)))),

        Direct("fuel_strategy", "Detailed fuel & pit window calculator: current fuel, tank capacity, avg/max/last lap burn, " +
                                "laps remaining on fuel, laps left in race, exact/safe/conservative litres to add, " +
                                "whether he can finish without pitting, fuel saving per lap needed to skip a stop, and pit window.", Schema("{}"),
            _ => Json.Str(Tel.FuelStrategy())),

        Direct("car_status", "Instant live car & track snapshot in ONE call: tyre compound, carcass/surface temps (L/M/R °C), " +
                             "cold pressures (kPa), last-pit tread wear (%), ALL live in-car adjustments (brake bias, TC, ABS, ARB, diff, fuel mix...), " +
                             "water/oil temps, engine warnings, repair timers, track/air temps, wind, wetness, and active flags.", Schema("{}"),
            _ => Json.Str(Tel.CarStatus())),

        Direct("corner_data", "Numbers for one corner: the driver's passes vs the reference - his last three in full " +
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
                        return $"unknown corner {id}; known: {KnownCorners("none - no reference lap yet")}";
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
                    return Json.Str(o);
                }
            }),

        Direct("driving_trace", "Instant look-back at how he actually drove ANY stretch of this session (O(1) indexed, <1 ms) - " +
                                "speed, brake, throttle, steering, gear, yaw, slip angle, lat G, ABS, off-track. Works without a reference lap. " +
                                "Choose one: corner (e.g. T5) with lap or passes_back (0 = latest, 1 = previous); lap alone or with from_m/to_m; " +
                                "or seconds_ago + seconds (default 15 and 15). Pass compare_ref=true to include ref speed/brake/throttle at each metre.",
            Schema("""
                   {"corner":{"type":"string"},"lap":{"type":"integer"},"passes_back":{"type":"integer"},
                    "from_m":{"type":"number"},"to_m":{"type":"number"},
                    "seconds_ago":{"type":"number"},"seconds":{"type":"number"},"compare_ref":{"type":"boolean"}}
                   """),
            args => Tel.DrivingTrace((args.S("corner") ?? "").ToUpperInvariant(), (int)Math.Max(args.D("passes_back") ?? 0, 0),
                (int?)args.D("lap"), Math.Max(args.D("seconds_ago") ?? 15, 1), Math.Clamp(args.D("seconds") ?? 15, 2, 600),
                args.D("from_m"), args.D("to_m"), args.B("compare_ref"))),

        Direct("lap_summary", "Every lap of this session with its time, pace summary (best, clean avg, last 3 avg), the time lost in each corner " +
                              "on each lap (loss_by_lap, seconds vs ref, negative = faster), and the latest passes sorted by biggest loss.", Schema("{}"),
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
                    var clean = Tel.Laps.Where(l => l.Valid).ToList();
                    var pace = new JsonObject();
                    if (clean.Count > 0)
                    {
                        pace["best_clean_s"] = clean.Min(l => l.Time);
                        pace["avg_clean_s"] = Math.Round(clean.Average(l => l.Time), 3);
                        pace["last3_clean_avg_s"] = Math.Round(clean.TakeLast(3).Average(l => l.Time), 3);
                    }
                    return Json.Str(new JsonObject
                    {
                        ["laps"] = Json.Node(Tel.Laps.TakeLast(80)), ["ref_lap_s"] = Tel.RefTime,
                        ["pace"] = pace.Count > 0 ? pace : null,
                        ["loss_by_lap"] = new JsonObject(Tel.History.GroupBy(b => (int)(b.D("lap") ?? 0)).TakeLast(60)
                            .Select(g => new KeyValuePair<string, JsonNode?>("lap " + g.Key, string.Join(" ",
                                g.Select(b => FormattableString.Invariant($"{b.S("id")}:{b.D("loss_s") ?? 0:0.00}{(b.B("off_track") ? "(off)" : "")}")))))),
                        ["corners_by_loss"] = new JsonArray(last.OrderByDescending(b => b.D("loss_s") ?? 0).Take(6)
                            .Select(b => (JsonNode?)new JsonObject
                            {
                                ["c"] = b["c"]?.DeepClone(), ["loss_s"] = b["loss_s"]?.DeepClone(),
                                ["worst_phase"] = b["worst_phase"]?.DeepClone(),
                            }).ToArray()),
                    });
                }
            }),

        Direct("compare_laps", "Compare any two laps corner-by-corner (lap_a vs lap_b) OR analyze stint pace trend / tyre degradation " +
                               "(stint_trend=true compares early laps vs late laps and shows which corners drifted most).",
            Schema("""{"lap_a":{"type":"integer"},"lap_b":{"type":"integer"},"stint_trend":{"type":"boolean"}}"""),
            args => Json.Str(Tel.CompareLaps((int?)args.D("lap_a"), (int?)args.D("lap_b"), args.B("stint_trend")))),

        Direct("consistency", "Theoretical optimal lap (sum of his best clean corners), potential time gain vs his best lap & ref, " +
                              "lap-time consistency, and per-corner braking-point & min-speed variability sorted by biggest inconsistency.", Schema("{}"),
            _ => Json.Str(Tel.ConsistencyReport())),

        Direct("setup_summary", "Instant compact readable summary of the car's current CarSetup (tyre pressures, camber, ARBs, springs, " +
                                "aero, brake bias, diff, fuel) in ONE call instead of digging through session_info paths.", Schema("{}"),
            _ => Tel.SetupSummary()),

        new Tool("reference_lap", "Find, inspect, or switch the active reference lap used for all corner coaching & telemetry comparisons. " +
                                  "100% official sources: his own PB, local .ibt/.csv files (in engineer/references/ and Documents/iRacing/telemetry/), " +
                                  "and (when configured) Garage 61 API laps. " +
                                  "action: 'list' (show active ref, own PB, live rival lap, local files, and optional Garage 61 laps), " +
                                  "'use_own' (switch back to his own best clean lap), " +
                                  "'use_ibt' (switch to a local .ibt or .csv by file/driver name, or fastest local if file omitted), " +
                                  "'use_garage61' (download & activate a Garage 61 lap by lap_id, or fastest downloadable if omitted), " +
                                  "'auto' (automatically pick whichever clean lap is faster across own PB, local files, and Garage 61).",
            Schema("""{"action":{"type":"string","enum":["list","use_own","use_ibt","use_garage61","auto"]},"file":{"type":"string"},"lap_id":{"type":"string"}}""", "action"),
            async args =>
            {
                var action = args.S("action") ?? "list";
                var file = args.S("file");
                var lapId = args.S("lap_id");
                var (res, mapChanged) = await Tel.ReferenceLapAsync(action, file, lapId);
                if (mapChanged) _loop.Post(() => _cornersSent = null);
                return Json.Str(res);
            }),

        Direct("rivals", "Opponents in the driver's class right now: position, driver, iRating, best and last lap, pace delta vs you " +
                         "(negative = rival is faster), gap to you (negative = ahead), who is in the pits; plus the fastest rival lap " +
                         "recorded on this car/track (kept between sessions).", Schema("{}"),
            _ =>
            {
                var standings = Tel.Standings();
                var rival = Tel.Rival;
                return Json.Str(new JsonObject
                {
                    ["standings"] = new JsonArray(standings.Take(30).Select(r => r?.DeepClone()).ToArray()),
                    ["fastest_recorded_rival_lap"] = rival is null ? null : new JsonObject
                    {
                        ["driver"] = rival.Driver, ["lap_s"] = Math.Round(rival.Lap, 3), ["set"] = rival.When,
                    },
                });
            }),

        Direct("incident", "What happened in a crash, spin or off-track: includes BOTH nearby cars second-by-second (skipped in Lone Qualify " +
                           "where other cars are ghosts) AND the driver's own 60 Hz pedals, steering, yaw and slip angle during the incident. " +
                           "Use when he asks what happened / who hit him / why he spun. seconds_ago: look at a moment that far back (max 40).",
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
                return text.Length > 14000 ? text[..14000] : text;
            }),

        Direct("telemetry", "Escape hatch: read ANY raw live iRacing SDK variable (~330 vars). Prefer car_status/pit_status/fuel_strategy first " +
                            "for speed; use this for exotic variables. Pass names = exact variable names, or search = keywords.",
            Schema("""{"names":{"type":"array","items":{"type":"string"}},"search":{"type":"string"}}"""),
            args =>
            {
                lock (Tel.Sync)
                {
                    if (args["names"] is JsonArray { Count: > 0 } names)
                    {
                        var text = Json.Str(Tel.VarRead(names.Select(n => n?.ToString() ?? "")));
                        return text.Length > 9000 ? text[..9000] : text;
                    }
                    return Tel.VarSearch(args.S("search") ?? "");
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

        Direct("session_info", "Read the sim's session document: section = WeekendInfo (track, weather, rules), " +
                               "SessionInfo (sessions, results, fastest laps), DriverInfo (all drivers, cars, " +
                               "iRating, tyre compounds), CarSetup (the driver's current setup), SplitTimeInfo (sectors), " +
                               "QualifyResultsInfo, RadioInfo, CameraInfo. path narrows it, dot-separated, list " +
                               "indexes as numbers, e.g. section=SessionInfo path=Sessions.2.ResultsPositions.",
            Schema("""{"section":{"type":"string"},"path":{"type":"string"}}""", "section"),
            args =>
            {
                lock (Tel.Sync) return Tel.Info(args.S("section") ?? "", args.S("path") ?? "");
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
                    ? " | guide mode needs one clean lap first: there is no reference lap for this car/track yet"
                    : r.Mode == "guide" ? " | the corner data for the guide cues arrives as GUIDE in your next message" : "";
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
            if (r.Mode == "guide") QueueGuide();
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

    // ------------------------------------------------------------------ the driver speaks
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
        _driverTurns++;
        SpeechSink sink;
        try
        {
            // If a proactive clip is playing right now, cut it immediately so the driver's answer plays without waiting
            if (_mouth is not null && Clock.Now < _proactivePlayingUntil)
            {
                _mouth.Stop();
                _proactivePlayingUntil = 0;
            }
            if (_eventTurn)                                           // the driver outranks telemetry: stop that turn now
            {
                _abandon = true;
                _clips.Remove(Now);
                if (_eventInModel && Radio.Busy)
                {
                    Log.Info("driver spoke: telemetry turn interrupted");
                    try { await Radio.Interrupt(); }
                    catch (Exception e) { Log.Warn("interrupt failed: " + e.Message); }
                }
            }
            // Carry over any telemetry lines from an interrupted EventTurn so the model never misses the latest corner
            var carried = _inFlightEvents.Count > 0 ? new List<string>(_inFlightEvents) : null;
            _inFlightEvents.Clear();
            var state = Tel.State();
            state["rules"] = _rules.NonDefault();
            var prompt = new StringBuilder($"DRIVER[{lang}]: \"{text.Replace('"', '\'')}\"");
            prompt.Append(TakeEvents(carried)).Append("\nSTATE: ").Append(Json.Str(state)).Append(CornersBlock()).Append(Notebook());
            sink = new SpeechSink(_mouth, lang, logLive: true);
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
        }
        finally { _driverTurns--; }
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
            Log.Info("ENGINEER: " + spoken);
        }
        else
        {
            Stats["silent"]++;
            Log.Info("ENGINEER: <silent>");
        }
        if (sink.Cues.Count > 0) _ = AddCues(sink.Cues, _lang);
        Tel.ReloadMap();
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

    // ------------------------------------------------------------------ telemetry goes into the same chat
    /// <summary>A line for the model. wake = worth a turn of its own; otherwise it rides along with the next one.</summary>
    private void Event(string line, bool wake)
    {
        _events.Add(line);
        Log.Info("car: " + (line.Length > 400 ? line[..400] + " ..." : line));
        if (_events.Count > 60) _events.RemoveRange(0, _events.Count - 60);
        _wake |= wake;
    }

    private string TakeEvents(List<string>? prefix = null, List<string>? recordInto = null)
    {
        var all = new List<string>();
        if (prefix is { Count: > 0 }) all.AddRange(prefix);
        if (_events.Count > 0)
        {
            all.AddRange(_events);
            _events.Clear();
        }
        _wake = false;
        if (recordInto is not null) { recordInto.Clear(); recordInto.AddRange(all); }
        return all.Count == 0 ? "" : "\nTELEMETRY:\n" + string.Join("\n", all);
    }

    /// <summary>CORNERS block - only when the map changed: ids, names, and how many words fit before each corner.</summary>
    private string CornersBlock()
    {
        JsonArray list;
        lock (Tel.Sync)
        {
            if (Tel.Corners.Count == 0) return "";
            list = Tel.CornerList();
            for (var i = 0; i < list.Count; i++) list[i]!["before_cue_max_words"] = MaxWords(Tel.Corners[i], true);
        }
        var text = Json.Str(list);
        if (text == _cornersSent) return "";
        _cornersSent = text;
        return "\nCORNERS: " + text;
    }

    private void SessionEvent()
    {
        _clips.Clear();
        _cornersSent = null;
        Event($"NEW SESSION: {Tel.CarName} at {Tel.TrackName.Trim()}, {Tel.SessionType()}" +
              (Tel.RefTime is { } rt ? FormattableString.Invariant($", reference lap {rt:0.000}") : ", no reference lap yet"), false);
        if (_rules.Mode == "guide") QueueGuide();
    }

    private void CornerEvent(JsonObject blk)
    {
        var id = blk.S("id") ?? "";
        if (_clips.TryGetValue(id, out var old) && !old.Persistent)   // written for this pass and never played
        {
            _clips.Remove(id);
            Event($"NOT PLAYED before {id} (no room or cue limit): {old.Text}", false);
        }
        Stats["corners"]++;
        bool flat;
        lock (Tel.Sync) flat = Tel.Corners.FirstOrDefault(c => c.Id == id)?.Flat ?? false;
        // a flat-out kink with nothing lost is not worth a turn of its own: its line rides along with the next corner
        Event(Analysis.Line(blk), !flat || Math.Abs(blk.D("loss_s") ?? 0) >= 0.1 || blk.B("off_track"));
    }

    private void IncidentEvent(JsonObject rep)
    {
        var pts = rep.S("incident_points") ?? "1x";
        var lap = rep["lap"]?.ToString() ?? "?";
        var where = rep.S("where") ?? "?";
        var near = rep["cars_nearby"] is JsonArray a && a.Count > 0
            ? "near " + string.Join(", ", a.Select(c => c.S("car")).Take(3))
            : rep["solo_session"] is not null ? "solo session" : "alone";
        var inp = rep["driver_inputs"] as JsonObject;
        var extra = inp is null ? ""
            : $" | peak brake {inp["peak_brake_pct"]}% | max slip {inp["max_slip_deg"]} deg" +
              (inp.B("abs_triggered") ? " | ABS" : "") + (inp.B("off_track") ? " | OFF TRACK" : "");
        var serious = pts.StartsWith("2") || pts.StartsWith("4");
        Event($"INCIDENT {pts} L{lap} at {where} ({near}){extra}", wake: serious);
    }

    private void LapEvent(LapInfo lap)
    {
        _playedLap = 0;
        var (racecraft, notable) = Tel.LapRacecraftSummary();
        Event(FormattableString.Invariant($"LAP {lap.Lap}: {lap.Time:0.000} s, {(lap.Valid ? "clean" : "not clean (off track or pits)")}") +
              (lap.NewRef ? ", NEW REFERENCE LAP" : "") + (racecraft != "" ? " | " + racecraft : ""), notable);
        if (lap.NewRef && _rules.Mode == "guide") QueueGuide();
        var (perLap, left, fuel) = (Tel.FuelPerLap(), Tel.LapsLeft(), Tel.Snap?.Fuel);
        if (perLap is { } fpl and not 0 && left is { } laps and not 0 && fuel is { } f && f / fpl < laps
            && lap.Lap - _fuelWarnLap >= 5 && Tel.SessionType().Contains("race", StringComparison.OrdinalIgnoreCase))
        {
            _fuelWarnLap = lap.Lap;
            Event(FormattableString.Invariant(
                $"FUEL: lasts {f / fpl:0.0} laps, {laps:0} laps left, {fpl:0.00} l per lap, short by {fpl * laps - f:0.0} l"), true);
        }
    }

    /// <summary>Guide mode: hand the model every corner of the reference lap and let it write the cue for each.</summary>
    private void QueueGuide()
    {
        var lines = new List<string>();
        lock (Tel.Sync)
        {
            if (Tel.Ref is null) return;
            foreach (var c in Tel.Corners)
            {
                if (!Tel.RefMetrics.TryGetValue(c.Id, out var reference) || c.Flat || _rules.MuteCorners.Contains(c.Id)) continue;
                var words = MaxWords(c, true);
                if (words < 3) continue;
                var d = Analysis.GuideLine(c, reference);
                d["id"] = c.Id;
                d["max_words"] = words;
                lines.Add(Json.Str(d));
            }
        }
        if (lines.Count == 0) return;
        Event("GUIDE: he is learning this track. Write one <before> cue for each corner below, from its reference-lap " +
              "numbers; they replay before the corner on every lap until guide mode ends.\n" + string.Join("\n", lines), true);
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
            "he did well and one thing to work on next time, in the light of what he said he wanted from this race. " +
            "Call `rivals` and `lap_summary` first for the facts; use only numbers you have. Afterwards add two or " +
            "three lines about this race to the track notes file in your notebook (date, result, best lap, what to " +
            $"work on).{TakeEvents()}\nSTATE: {Json.Str(state)}{Notebook(true)}",
            new SpeechSink(_mouth, _lang));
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

    /// <summary>
    /// One turn that the car started, not the driver: the new telemetry lines go into the chat and the model
    /// answers with silence, a remark for right now, cues for corners ahead, or any mix of them.
    /// </summary>
    private async Task EventTurn()
    {
        (_eventTurn, _abandon) = (true, false);
        var turn = ++_turnNo;
        string spoken = "", lang = _lang;
        List<(string Corner, string Text)> cues = new();
        var after = _cfg.Bool("after_corner", true);
        try
        {
            var lines = TakeEvents(recordInto: _inFlightEvents);
            var (room, where) = (0, "");
            var state = Tel.State();
            lock (Tel.Sync)
            {
                var dist = Tel.Snap?.Dist ?? 0;
                var next = Tel.Corners.FirstOrDefault(c => !c.Flat && Tel.BrakeTarget(c) > dist);
                var t = next is not null ? Tel.TimeTo(Tel.BrakeTarget(next)) ?? 0 : 8.0;
                room = after ? (int)Math.Clamp((t - 2.5) * 2.0, 0, 14) : 0;       // ~2 s to answer and voice it, 2 words/s
                where = FormattableString.Invariant($"lap {state["lap"]}, {dist:0} m, {state.S("session")}") +
                        (next is not null ? FormattableString.Invariant($", braking for {next.Id} in {t:0.0} s") : "");
            }
            var brief = new JsonObject { ["rules"] = _rules.NonDefault() };
            foreach (var key in new[] { "class_pos", "gap_ahead_s", "gap_behind_s", "laps_left", "fuel_laps", "incidents", "yellow_flag", "on_pit_road" })
                if (state[key] is { } v) brief[key] = v.DeepClone();
            var waiting = _clips.Values.Where(c => !c.Anywhere).Select(c => c.Id).ToList();
            var prompt = lines.TrimStart('\n') + $"\nNOW: {where} | room to speak right now: " +
                         (!after ? "none - he switched remarks after corners off, only <before> cues" : room < 3 ? "none, the next corner is too close" : $"{room} words") +
                         $" | before-cues waiting: {(waiting.Count > 0 ? string.Join(", ", waiting) : "none")}" +
                         $" | cue language: {lang} | {Json.Str(brief)}{CornersBlock()}{Notebook()}";
            var sink = new SpeechSink(null, lang, logLive: false);
            _eventInModel = true;
            try { await Radio.Ask(prompt, sink); }
            catch (Exception e)
            {
                Log.Error("telemetry turn failed: " + e.Message);
                return;
            }
            finally { _eventInModel = false; }
            if (_abandon || turn != _turnNo) return;                  // the driver spoke meanwhile: whatever this was, it is stale
            _inFlightEvents.Clear();
            spoken = string.Join(" ", sink.Said);
            cues = sink.Cues;
            Log.Info("ENGINEER (unprompted): " + (spoken != "" ? spoken : "<silent>") +
                     string.Concat(cues.Select(c => $" [before {c.Corner}: {c.Text}]")));
        }
        finally
        {
            _eventInModel = false;
            _eventTurn = false;
        }
        // Voice clips outside _eventTurn so TTS network latency never blocks the next turn or falsely triggers Interrupt()
        if (spoken != "" && after && ProactiveOn) _ = RenderNowClip(spoken, lang, turn);
        if (cues.Count > 0) _ = AddCues(cues, lang);
    }

    private async Task RenderNowClip(string spoken, string lang, int turn)
    {
        try
        {
            var pcm = _mouth is null ? new byte[48000] : await _mouth.Render(spoken, lang);
            if (!_abandon && turn == _turnNo && _driverTurns == 0 && ProactiveOn)
                _clips[Now] = new Clip(Now, spoken, pcm, lang, Anywhere: true, Until: Clock.Now + 12);
        }
        catch (Exception e) { Log.Error("remark render failed: " + e.Message); }
    }

    /// <summary>Voice the cues the model wrote for corners ahead (in parallel) and park them until the car gets there.</summary>
    private async Task AddCues(List<(string Corner, string Text)> cues, string lang)
    {
        var toRender = new List<(string Id, string Text)>();
        foreach (var (id, text) in cues)
        {
            if (text == "")                                           // an empty cue takes back the one that was waiting
            {
                if (id == "ALL") _clips.Clear();
                else _clips.Remove(id);
                continue;
            }
            bool known;
            lock (Tel.Sync) known = Tel.Corners.Any(c => c.Id == id);
            if (!known || _rules.MuteCorners.Contains(id))
            {
                Event($"CUE DROPPED: {id} is {(known ? "muted by him" : "not a corner id")}", false);
                continue;
            }
            toRender.Add((id, text));
        }
        if (toRender.Count == 0) return;
        var persistent = _rules.Mode == "guide";
        await Task.WhenAll(toRender.Select(async item =>
        {
            try
            {
                var pcm = _mouth is null ? new byte[48000] : await _mouth.Render(item.Text, lang);
                if (_rules.MuteCorners.Contains(item.Id) || lang != _lang) return;
                var clip = new Clip(item.Id, item.Text, pcm, lang, Persistent: persistent);
                _clips[item.Id] = clip;
                Log.Info($"cue ready {item.Id} ({clip.Dur:0.0}s): {item.Text}");
            }
            catch (Exception e) { Log.Error("cue render failed: " + e.Message); }
        }));
    }

    /// <summary>
    /// 20 Hz: start a telemetry turn when there is news and the chat is free, and release a waiting cue so that
    /// it ends before the braking point, or not at all.
    /// </summary>
    public async Task RunScheduler(CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(50, ct);
            WatchRules();
            if (Radio.ContextTokens > 140_000 && !_rollingOver && !_eventTurn && _driverTurns == 0 && !Radio.Busy)
                _ = RolloverSession();
            if (_wake && !_rollingOver && !_eventTurn && _driverTurns == 0 && !Radio.Busy)
            {
                if (ProactiveOn) _ = EventTurn();
                else _wake = false;                                   // quiet: the lines wait for his next phrase
            }
            if (_clips.Count == 0 || !ProactiveOn) continue;
            var now = Clock.Now;
            if (Tel.Gate() is not null || _driverTurns > 0 || _mouth is { Speaking: true } || now - _lastProactive < 2.0
                || (_mouth is not null && now - _mouth.LastEnd < 2.0)) continue;
            lock (Tel.Sync)
            {
                var dist = Tel.Snap?.Dist ?? 0;
                var margin = _rules.Mode == "guide" ? 2.0 : 1.0;
                var next = Tel.Corners.FirstOrDefault(c => Tel.BrakeTarget(c) > dist);
                foreach (var stale in _clips.Where(kv => kv.Value.Until != 0 && now > kv.Value.Until).ToList())
                {
                    _clips.Remove(stale.Key);
                    Event("NOT PLAYED (no room before the next corner): " + stale.Value.Text, false);
                }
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
                if (anywhere is not null && t >= anywhere.Dur + 0.6 && !(clip is not null && t <= clip.Dur + margin + 3.0))
                    Release(anywhere);
            }
        }
    }

    private void Release(Clip clip)
    {
        Log.Info($"cue play {clip.Id}: {clip.Text}");
        _mouth?.Play(clip.Pcm, clip.Text);
        _lastProactive = Clock.Now;
        _proactivePlayingUntil = Clock.Now + clip.Dur + 0.35;
        if (!clip.Anywhere) _playedLap++;
        Stats["cues"]++;
        if (!clip.Persistent) Event(clip.Anywhere ? $"PLAYED to him: {clip.Text}" : $"PLAYED before {clip.Id}: {clip.Text}", false);
        if (!clip.Persistent) _clips.Remove(clip.Id);
    }

    private async Task RolloverSession()
    {
        _rollingOver = true;
        try
        {
            Log.Info($"context rollover at {Radio.ContextTokens} tok: refreshing radio session for low latency");
            await Radio.Reset();
            _cornersSent = null;
            _notesSent = null;
            var state = Tel.State();
            state["rules"] = _rules.NonDefault();
            string recentLaps;
            lock (Tel.Sync)
                recentLaps = Tel.Laps.Count > 0
                    ? string.Join(", ", Tel.Laps.TakeLast(5).Select(l => FormattableString.Invariant($"L{l.Lap}:{l.Time:0.000}{(l.Valid ? "" : "*")}")))
                    : "none";
            await Radio.Ask(
                $"SYSTEM: seamless endurance context rollover (the driver is still driving - reply <silent/> only). " +
                $"Recent laps: {recentLaps}.\nSTATE: {Json.Str(state)}{CornersBlock()}{Notebook(true)}");
            Log.Info("context rollover complete");
        }
        catch (Exception e) { Log.Error("context rollover failed: " + e.Message); }
        finally { _rollingOver = false; }
    }

    public async Task WarmUp()
    {
        await Radio.Ready;
        await Radio.Ask("DRIVER[en]: \"(system check, not the driver - reply <silent/>)\"\nSTATE: {}");
        Log.Info("session warm");
        var lang = _cfg.Language;
        await Radio.Ask($"SYSTEM: you have just come online. Greet the driver in {Settings.LangName(lang)} in one short sentence " +
                        "so he knows you are on the radio; if STATE has a reference lap or a rival lap, " +
                        $"you may mention it in a few words.\nSTATE: {Json.Str(Tel.State())}{Notebook(true)}",
            new SpeechSink(_mouth, lang));
    }
}
