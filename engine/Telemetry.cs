using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RaceEngineer.Engine.Laps;
using RaceEngineer.Engine.Sim;

namespace RaceEngineer.Engine;

/// <summary>The latest light-weight state, replaced as a whole every tick.</summary>
public sealed class Snap
{
    public bool OnTrack, PitRoad;
    public int Lap, Surface, Pos, ClassPos, Incidents, Wetness, SessionNum;
    public int? SessionState, SessionLapsLeft;
    public uint Flags;
    public double Dist, Pct, Speed, Brake, Throttle, Steer, SteerMax, LastLap, BestLap, TrafficS;
    public double? Fuel, T, SessionTimeLeft;
}

public sealed class LapInfo
{
    public int Lap { get; set; }
    public double Time { get; set; }
    public bool Valid { get; set; }
    public bool NewRef { get; set; }
}

public sealed class RivalLap
{
    public string Driver = "", When = "";
    public double Lap;
    public double[] T = Array.Empty<double>();          // seconds into the lap at each metre
}

/// <summary>
/// Live telemetry: a 60 Hz reader thread, lap recorder, corner events, fuel maths, gates, pit commands.
/// The reader thread and the coach both use it; everything public takes Sync.
/// </summary>
public sealed class Telemetry
{
    public readonly object Sync = new();
    private readonly ISimFeed _ir;

    public Action<JsonObject>? OnCorner;
    public Action<LapInfo>? OnLap;
    public Action<JsonObject>? OnIncident;
    public Action<string, bool>? OnAlert;
    public Action? OnSession, OnFinish;

    public bool Connected { get; private set; }
    public Snap? Snap { get; private set; }
    public string? Key { get; private set; }             // "<car>_<track>" of the current session
    public string TrackName { get; private set; } = "";
    public string TrackDisplayName { get; private set; } = "";
    public string TrackConfigName { get; private set; } = "";
    public string CarName { get; private set; } = "";
    public string CarPath { get; private set; } = "";
    public string TrackSlugName { get; private set; } = "";
    public int? CarId { get; private set; }
    public int? TrackId { get; private set; }
    public string Driver { get; private set; } = "";
    public double LengthM { get; private set; }
    public double TankL { get; private set; }
    public List<Corner> Corners { get; private set; } = new();       // persisted in tracks/<key>.json
    public GridLap? Ref { get; private set; }                         // active reference lap on the 1 m grid
    public double? RefTime { get; private set; }
    public string RefSource { get; private set; } = "driver's own best clean lap";
    public bool RefIsCustom { get; private set; }
    public bool RefIsProvisional { get; private set; }
    public double? OwnRefTime { get; private set; }
    public Dictionary<string, CornerMetrics> RefMetrics { get; private set; } = new();
    public List<JsonObject> History { get; } = new();                 // recent corner blocks, newest last
    public List<LapInfo> Laps { get; } = new();
    public RivalLap? Rival { get; private set; }                      // fastest clean same-class lap seen
    public List<JsonObject> Incidents { get; } = new();               // frozen reports of the last incidents
    public bool IncidentPending => _incPend.Count > 0;
    public double? TraceEnd => _trace.Count > 0 ? _trace[^1].T : null;

    private static readonly string[] Channels =
    {
        "LapDist", "SessionTime", "Speed", "Brake", "Throttle", "SteeringWheelAngle", "Gear", "YawRate",
        "BrakeABSactive", "PlayerTrackSurface",
    };

    private readonly List<double> _fuelUsed = new();
    private readonly List<(int Lap, double Used)> _lapFuel = new();
    private List<double[]> _buf = new();
    private int _bufLap;
    // Everything the driver has driven on this car and track since the app started, at 60 Hz, across laps,
    // off-tracks and sessions (practice, qualifying, race): what the engineer looks back at. At = seconds on one
    // continuous clock, because the sim's session time starts again with every session.
    private sealed record Past(int Lap, double[] Row, double Slip, double LatG, double At);
    private readonly List<Past> _past = new();
    private readonly Dictionary<int, List<(int Start, int End)>> _lapSpans = new();
    private const int PastMax = 60 * 60 * 60 * 5;                    // five hours of driving, about 150 MB
    private double? _lapFuel0;
    private bool _lapValid = true;
    private int _nextCorner, _n;
    private double? _prevPct;
    private volatile bool _stop;
    private Thread? _thread;

    private sealed record Trace(double T, double Pct, double Speed, double[] Pcts, int[] Surf, int Me);
    private readonly List<Trace> _trace = new();                      // 45 s at 20 Hz of every car's position
    private readonly List<(double T, int Points, int Lap, int Dist)> _incPend = new();
    private int? _incLast;
    private bool _finished;
    private (int Num, int? State) _finSeen = (-1, null);
    private int _lastSessionNum = -1;
    private string _lastSessionType = "";
    private uint _alertedFlags;
    private int _lastWetness = -1;
    private bool? _lastPitRoad;
    private double? _prevGapAhead, _prevGapBehind;
    private string _prevAheadName = "", _prevBehindName = "";

    private sealed class RivalState
    {
        public double P, T;
        public List<(double P, double T)>? Pts;
        public bool Valid;
    }
    private Dictionary<int, RivalState> _rv = new();

    public Telemetry(ISimFeed feed) => _ir = feed;

    public static string Slug(string? s) => Regex.Replace((s ?? "").ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    // ------------------------------------------------------------------ lifecycle
    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "telemetry" };
        _thread.Start();
    }

    public void Stop()
    {
        _stop = true;
        _thread?.Join(1500);
        _ir.Dispose();
    }

    private void Run()
    {
        while (!_stop)
        {
            try
            {
                if (!_ir.IsConnected)
                {
                    if (Connected)
                    {
                        Log.Info("iRacing disconnected");
                        lock (Sync) { Connected = false; Snap = null; }
                        _ir.Disconnect();
                    }
                    if (!_ir.Connect())
                    {
                        for (var i = 0; i < 20 && !_stop; i++) Thread.Sleep(100);
                        continue;
                    }
                    lock (Sync) { Connected = true; Key = null; }
                    Log.Info("iRacing connected");
                }
                _ir.WaitForData(100);
                lock (Sync) Tick();
            }
            catch (Exception e)
            {
                Log.Error("telemetry tick failed", e);
                Thread.Sleep(1000);
            }
        }
    }

    // ------------------------------------------------------------------ session
    private void LoadSession()
    {
        var (wk, di) = (_ir.Session("WeekendInfo"), _ir.Session("DriverInfo"));
        if (wk is null || di is null) return;
        var me = Driver_(di, (int?)di.D("DriverCarIdx") ?? -1);
        if (me is null) return;
        var key = Slug(me.S("CarPath") ?? "car") + "_" + Slug(wk.S("TrackName") ?? "track");
        if (key == Key) return;
        Key = key;
        CarPath = me.S("CarPath") ?? "";
        TrackSlugName = wk.S("TrackName") ?? "";
        CarId = (int?)me.D("CarID");
        TrackId = (int?)wk.D("TrackID");
        TrackDisplayName = wk.S("TrackDisplayName") ?? "";
        TrackConfigName = wk.S("TrackConfigName") ?? "";
        TrackName = TrackDisplayName + " " + TrackConfigName;
        CarName = me.S("CarScreenName") ?? "";
        Driver = me.S("UserName") ?? "";
        LengthM = double.Parse((wk.S("TrackLength") ?? "0 km").Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture) * 1000;
        TankL = (di.D("DriverCarFuelMaxLtr") ?? 0) * (di.D("DriverCarMaxFuelPct") ?? 1);
        (Corners, Ref, RefTime, OwnRefTime, RefMetrics) = (new(), null, null, null, new());
        (RefIsCustom, RefIsProvisional, RefSource) = (false, false, "driver's own best clean lap");
        (_lastSessionNum, _lastSessionType, _alertedFlags, _lastWetness, _lastPitRoad) = (-1, "", 0, -1, null);
        (_prevGapAhead, _prevGapBehind, _prevAheadName, _prevBehindName) = (null, null, "", "");
        History.Clear(); Laps.Clear(); _fuelUsed.Clear(); _lapFuel.Clear(); _past.Clear(); _lapSpans.Clear();
        (_buf, _bufLap, _nextCorner) = (new(), 0, 0);
        var (map, reference, custom) = (TrackFile(".json"), TrackFile(".ref.npz"), TrackFile(".custom.npz"));
        if (File.Exists(map))
        {
            try
            {
                Corners = JsonNode.Parse(File.ReadAllText(map))!["corners"].Deserialize<List<Corner>>(Json.Opts) ?? new();
            }
            catch (Exception e) { Log.Error("bad corner map " + map, e); }
        }
        if (File.Exists(reference) && Corners.Count > 0)
        {
            try
            {
                var z = Npz.Load(reference);
                var g = LoadGrid(z);
                (Ref, RefTime, OwnRefTime) = (g, (double)z["lap_time"], (double)z["lap_time"]);
                BuildRefMetrics();
            }
            catch (Exception e) { Log.Error("bad reference lap " + reference, e); }
        }
        if (File.Exists(custom) && Corners.Count > 0)
        {
            try
            {
                var z = Npz.Load(custom);
                Ref = LoadGrid(z);
                RefTime = (double)z["lap_time"];
                RefIsCustom = true;
                RefSource = z.TryGetValue("source", out var src) ? src.ToString() ?? "custom reference lap" : "custom reference lap";
                BuildRefMetrics();
            }
            catch (Exception e) { Log.Error("bad custom reference lap " + custom, e); }
        }
        (_rv, Rival) = (new(), null);
        var rp = TrackFile(".rival.npz");
        if (File.Exists(rp))
        {
            try
            {
                var z = Npz.Load(rp);
                Rival = new RivalLap { Driver = (string)z["driver"], Lap = (double)z["lap"], When = (string)z["when"], T = (double[])z["T"] };
            }
            catch (Exception e) { Log.Error("bad rival lap " + rp, e); }
        }
        Log.Info($"session: {CarName} | {TrackName.Trim()} | {LengthM:0} m | corners={Corners.Count} | ref={Fmt(RefTime)} | " +
                 $"rival={(Rival is null ? "None" : $"{Rival.Lap:0.000} {Rival.Driver}")}");
        if (Ref is null)
        {
            var prefix = $"{me.S("CarPath")}_{wk.S("TrackName")}";
            new Thread(() => SeedFromIbt(key, prefix)) { IsBackground = true, Name = "seed" }.Start();
        }
        OnSession?.Invoke();
    }

    private static string Fmt(double? v) => v is null ? "None" : v.Value.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);
    private string TrackFile(string suffix) => Path.Combine(Paths.Tracks, Key + suffix);

    private static JsonNode? Driver_(JsonNode? driverInfo, int carIdx) =>
        driverInfo?["Drivers"] is JsonArray a ? a.FirstOrDefault(d => (int?)d.D("CarIdx") == carIdx) : null;

    private JsonNode? DriverOf(int carIdx) => Driver_(_ir.Session("DriverInfo"), carIdx);

    /// <summary>No reference yet: take the best clean lap from the newest recorded .ibt of this car and track.</summary>
    public void SeedFromIbt(string key, string prefix)
    {
        try
        {
            var files = Directory.Exists(Paths.IbtDir)
                ? new DirectoryInfo(Paths.IbtDir).GetFiles(prefix + "*.ibt").OrderByDescending(f => f.LastWriteTimeUtc).Take(4).ToList()
                : new List<FileInfo>();
            (double Time, List<double[]> Rows, string File)? best = null;
            foreach (var f in files)
            {
                double[][]? cols;
                double[] pit;
                try
                {
                    using var ibt = new IbtFile(f.FullName);
                    cols = ibt.Columns(Channels);
                    var p = ibt.Columns("OnPitRoad");
                    if (cols is null || p is null || cols[0].Length < 600) continue;
                    pit = p[0];
                }
                catch (Exception e)
                {
                    Log.Info($"seed: cannot read {f.Name}: {e.Message}");
                    continue;
                }
                var d = cols[0];
                var wraps = new List<int>();
                for (var i = 1; i < d.Length; i++)
                    if (d[i] - d[i - 1] < -0.5 * LengthM) wraps.Add(i);
                for (var w = 0; w + 1 < wraps.Count; w++)
                {
                    var (a, b) = (wraps[w], wraps[w + 1]);
                    if (b - a < 600 || d[a] > 60 || d[b - 1] < LengthM - 60) continue;
                    var clean = true;
                    for (var i = a; i < b && clean; i++)
                        clean = cols[Analysis.Surf][i] == Analysis.OnTrack && pit[i] == 0;
                    if (!clean) continue;
                    var t = cols[Analysis.Time][b - 1] - cols[Analysis.Time][a] + 1.0 / 60;
                    if (best is null || t < best.Value.Time)
                    {
                        var rows = new List<double[]>(b - a);
                        for (var i = a; i < b; i++) rows.Add(cols.Select(c => c[i]).ToArray());
                        best = (t, rows, f.Name);
                    }
                }
                if (best is not null) break;
            }
            if (best is null)
            {
                Log.Info("seed: no clean recorded lap for " + prefix);
                return;
            }
            var g = Analysis.Resample(best.Value.Rows, LengthM);
            lock (Sync)
            {
                if (Key != key || Ref is not null || g is null) return;
                AdoptRef(g, best.Value.Time);
                Log.Info($"reference seeded from {best.Value.File}: {best.Value.Time:0.000}, {Corners.Count} corners");
            }
            OnSession?.Invoke();
        }
        catch (Exception e)
        {
            Log.Error("seed from ibt failed", e);
        }
    }

    private static GridLap LoadGrid(Dictionary<string, object> z)
    {
        var g = new GridLap { X = (double[])z["x"], X0 = (int)(double)z["x0"] };
        foreach (var ch in GridLap.Channels) g[ch] = (double[])z[ch];
        return g;
    }

    private void SaveGrid(string path, GridLap g, double lapTime, string? source = null)
    {
        var values = new List<KeyValuePair<string, object>> { new("lap_time", lapTime), new("x", g.X), new("x0", g.X0) };
        if (source is not null) values.Add(new("source", source));
        values.AddRange(GridLap.Channels.Select(ch => new KeyValuePair<string, object>(ch, g[ch])));
        Npz.Save(path, values);
    }

    private void AdoptRef(GridLap g, double lapTime, bool provisional = false)
    {
        if (Corners.Count == 0)
        {
            Corners = Analysis.FindCorners(g);
            SaveMap();
            Log.Info($"corner map built: {Corners.Count} corners");
        }
        if (!provisional)
        {
            OwnRefTime = lapTime;
            SaveGrid(TrackFile(".ref.npz"), g, lapTime);
            // If driver is comparing against a faster custom pro ref, keep that active until they beat it or switch back
            if (RefIsCustom && RefTime is { } ct && lapTime >= ct) return;
            if (RefIsCustom) try { File.Delete(TrackFile(".custom.npz")); } catch { }
            (Ref, RefTime, RefIsCustom, RefIsProvisional) = (g, lapTime, false, false);
            RefSource = "driver's own best clean lap";
        }
        else
        {
            (Ref, RefTime, RefIsCustom, RefIsProvisional) = (g, lapTime, false, true);
            RefSource = "provisional lap (had off-track; upgrades automatically on first clean lap)";
        }
        BuildRefMetrics();
    }

    // ------------------------------------------------------------------ rivals (speed/position only)
    private void TrackRivals(double now)
    {
        var (pcts, surf, pit, cls, me) = (_ir.Arr("CarIdxLapDistPct"), _ir.IArr("CarIdxTrackSurface"),
            _ir.IArr("CarIdxOnPitRoad"), _ir.IArr("CarIdxClass"), _ir.I("PlayerCarIdx"));
        if (pcts is null || cls is null || surf is null || pit is null || me is null) return;
        for (var k = 0; k < pcts.Length; k++)
        {
            var p = pcts[k];
            if (k == me || p < 0 || cls[k] != cls[me.Value])
            {
                _rv.Remove(k);
                continue;
            }
            var bad = surf[k] != Ir.OnTrack || pit[k] != 0;
            if (!_rv.TryGetValue(k, out var st))
            {
                _rv[k] = new RivalState { P = p, T = now };
                continue;
            }
            var (lp, lt) = (st.P, st.T);
            if (now <= lt)
            {
                if (now < lt - 1) _rv.Remove(k);
                continue;
            }
            if (lp - 0.02 < p && p <= lp)                              // network position stalled / stepped back a bit
            {
                if (bad) st.Valid = false;
                continue;
            }
            if (p < lp - 0.5)                                          // crossed start/finish
            {
                var tc = lt + (1 - lp) / ((1 - lp) + p) * (now - lt);
                var pts = st.Pts;
                if (pts is { Count: > 40 } && st.Valid && !bad)
                {
                    pts.Add((1.0, tc));
                    var lap = tc - pts[0].T;
                    var gap = 0.0;
                    for (var i = 1; i < pts.Count; i++) gap = Math.Max(gap, pts[i].P - pts[i - 1].P);
                    if (lap > 20 && gap < 0.06) RivalLapDone(k, lap, pts);
                }
                (st.Pts, st.Valid) = (new() { (0.0, tc) }, !bad);
            }
            else if (p < lp) (st.Pts, st.Valid) = (null, false);       // teleport (reset to pits, replay jump)
            if (bad) st.Valid = false;
            st.Pts?.Add((p, now));
            (st.P, st.T) = (p, now);
        }
    }

    private void RivalLapDone(int k, double lap, List<(double P, double T)> pts)
    {
        if (Rival is not null && lap >= Rival.Lap - 0.001) return;
        if (RefTime is { } rt && lap < 0.85 * rt) return;              // not a real lap (cut, tow, glitch)
        var x = new double[(int)LengthM + 1];
        for (var i = 0; i < x.Length; i++) x[i] = i / LengthM;
        var t = Num.Interp(x, pts.Select(q => q.P).ToArray(), pts.Select(q => q.T - pts[0].T).ToArray());
        Rival = new RivalLap
        {
            Driver = DriverOf(k).S("UserName") ?? "car " + k, Lap = lap, When = DateTime.Now.ToString("yyyy-MM-dd HH:mm"), T = t,
        };
        Npz.Save(TrackFile(".rival.npz"), new KeyValuePair<string, object>[]
        {
            new("driver", Rival.Driver), new("lap", Rival.Lap), new("when", Rival.When), new("T", Rival.T),
        });
        Log.Info($"RIVAL new reference lap {lap:0.000} by {Rival.Driver}");
    }

    /// <summary>Fastest same-class rival lap through corner c; with my grid lap g also where each starts slowing.</summary>
    public JsonObject? RivalCorner(Corner c, GridLap? g = null)
    {
        lock (Sync)
        {
            if (Rival is not { } rv) return null;
            var (t, n) = (rv.T, rv.T.Length);
            int Clip(int v) => Math.Min(Math.Max(v, 15), n - 16);
            var (a, b, lo) = (Clip(c.SegStart), Clip(c.SegEnd), Clip(c.BrakeLo ?? c.SegStart));
            if (b <= a) return null;
            var i0 = Math.Min(lo, a);
            var v = new double[b - i0 + 1];
            for (var j = 0; j < v.Length; j++) v[j] = 30.0 / Math.Max(t[i0 + j + 15] - t[i0 + j - 15], 1e-3) * 3.6;
            var apex = Math.Min(Math.Max(c.Apex, i0), b);
            var o = new JsonObject
            {
                ["driver"] = rv.Driver, ["rival_lap_s"] = Math.Round(rv.Lap, 3), ["rival_set"] = rv.When,
                ["rival_time_in_corner_s"] = Math.Round(t[b] - t[a], 2),
                ["rival_vmin_kmh"] = (int)Math.Round(Num.Min(v, a - i0, v.Length)),
                ["rival_entry_kmh"] = (int)Math.Round(v[a - i0]), ["rival_exit_kmh"] = (int)Math.Round(v[^1]),
                ["note"] = "rival = position/speed only, no pedal data",
            };
            var slowRival = i0 + Num.ArgMax(v, 0, apex - i0 + 1);
            if (g is not null && g.X0 <= i0 && g.X[^1] >= apex)
            {
                var d = Analysis.R5(slowRival - (i0 + Num.ArgMax(g.Speed, i0 - g.X0, apex - g.X0 + 1)))!.Value;
                o["starts_slowing"] = Math.Abs(d) < 5 ? "same point"
                    : d > 0 ? $"rival slows {d} m LATER than you" : $"rival slows {-d} m EARLIER than you";
            }
            return o;
        }
    }

    /// <summary>Same-class cars: position, driver, best/last lap, gap. For Radio's `rivals` tool.</summary>
    public JsonArray Standings()
    {
        lock (Sync)
        {
            try
            {
                var (me, cls, pos) = (_ir.I("PlayerCarIdx")!.Value, _ir.IArr("CarIdxClass")!, _ir.IArr("CarIdxClassPosition")!);
                var (best, last, f2) = (_ir.Arr("CarIdxBestLapTime")!, _ir.Arr("CarIdxLastLapTime")!, _ir.Arr("CarIdxF2Time")!);
                var (pit, laps) = (_ir.IArr("CarIdxOnPitRoad")!, _ir.IArr("CarIdxLapCompleted")!);
                var myLast = last[me] > 0 ? last[me] : (double?)null;
                var myBest = best[me] > 0 ? best[me] : (double?)null;
                var rows = new List<JsonObject>();
                foreach (var d in _ir.Session("DriverInfo")!["Drivers"]!.AsArray())
                {
                    var k = (int)d.D("CarIdx")!.Value;
                    if (d.B("CarIsPaceCar") || d.B("IsSpectator") || cls[k] != cls[me]) continue;
                    var r = new JsonObject
                    {
                        ["pos"] = pos[k], ["driver"] = d.S("UserName") ?? "", ["car_no"] = d.S("CarNumber") ?? "",
                        ["irating"] = d!["IRating"]?.DeepClone(), ["license"] = d["LicString"]?.DeepClone(), ["laps"] = laps[k],
                    };
                    if (best[k] > 0)
                    {
                        r["best_lap_s"] = Math.Round(best[k], 3);
                        if (k != me && myBest is { } mb) r["best_vs_you_s"] = Math.Round(best[k] - mb, 3);
                    }
                    if (last[k] > 0)
                    {
                        r["last_lap_s"] = Math.Round(last[k], 3);
                        if (k != me && myLast is { } ml) r["last_vs_you_s"] = Math.Round(last[k] - ml, 3);
                    }
                    if (pos[k] > 0 && pos[me] > 0 && k != me) r["gap_to_driver_s"] = Math.Round(f2[k] - f2[me], 1);
                    if (pit[k] != 0) r["in_pits"] = true;
                    if (k == me) r["is_driver"] = true;
                    rows.Add(r);
                }
                return new JsonArray(rows
                    .OrderBy(r => (int)r["pos"]! <= 0).ThenBy(r => (int)r["pos"]!)
                    .ThenBy(r => r["best_lap_s"] is { } b ? (double)b : 9999).ToArray<JsonNode?>());
            }
            catch (Exception e)
            {
                return new JsonArray(new JsonObject { ["error"] = "no standings: " + e.Message });
            }
        }
    }

    // ------------------------------------------------------------------ incidents: who was where, how fast
    /// <summary>20 Hz: 45 s of every car's track position, so a crash can be reconstructed afterwards.</summary>
    private void TraceTick(Snap s)
    {
        var (pcts, surf, me) = (_ir.Arr("CarIdxLapDistPct"), _ir.IArr("CarIdxTrackSurface"), _ir.I("PlayerCarIdx"));
        if (pcts is null || surf is null || me is null || s.T is not { } t) return;
        var inc = s.Incidents;
        if (_trace.Count > 0 && t < _trace[^1].T)                      // new session / replay rewind
        {
            _trace.Clear();
            _incPend.Clear();
            _incLast = null;
        }
        _trace.Add(new Trace(t, s.Pct, s.Speed, pcts, surf, me.Value));
        if (_trace.Count > 900) _trace.RemoveRange(0, _trace.Count - 900);
        if (_incLast is { } prev && inc > prev && s.OnTrack) _incPend.Add((t, inc - prev, s.Lap, (int)Math.Round(s.Dist)));
        _incLast = inc;
        while (_incPend.Count > 0 && t >= _incPend[0].T + 4)           // wait for the aftermath, then freeze it
        {
            var (t0, pts, lap, _) = _incPend[0];
            _incPend.RemoveAt(0);
            if (IncidentReport(t0) is not { } rep) continue;
            rep["incident_points"] = pts + "x";
            rep["lap"] = lap;
            rep["wall"] = Clock.Now;
            Incidents.Add(rep);
            if (Incidents.Count > 6) Incidents.RemoveRange(0, Incidents.Count - 6);
            var near = string.Join(", ", rep["cars_nearby"]!.AsArray().Select(c => c.S("car")));
            Log.Info($"incident {pts}x lap {lap} at {rep.S("where")}: near {(near == "" ? "nobody" : near)}");
            OnIncident?.Invoke((JsonObject)rep.DeepClone());
        }
    }

    private bool IsSoloSession(Snap? s)
    {
        var st = SessionType(s);
        return st.Contains("Lone", StringComparison.OrdinalIgnoreCase) || st.Contains("Testing", StringComparison.OrdinalIgnoreCase);
    }

    public JsonObject? IncidentReport(double? at = null)
    {
        lock (Sync)
        {
            var t0 = at ?? (_trace.Count > 0 ? _trace[^1].T - 4 : 0);
            var tr = _trace.Where(r => t0 - 8 <= r.T && r.T <= t0 + 4).ToList();
            if (tr.Count < 20) return null;
            var (len, me, cars) = (LengthM, tr[^1].Me, tr.Min(r => r.Pcts.Length));
            var solo = IsSoloSession(Snap);
            int At(double dt)
            {
                var best = 0;
                for (var i = 1; i < tr.Count; i++)
                    if (Math.Abs(tr[i].T - (t0 + dt)) < Math.Abs(tr[best].T - (t0 + dt))) best = i;
                return best;
            }
            double Rel(int row, int k) => tr[row].Pcts[k] < 0 ? double.NaN
                : (Num.Mod1(tr[row].Pcts[k] - tr[row].Pct + 0.5) - 0.5) * len;
            int? Kmh(int k, int i)
            {
                var j = 0;
                for (var q = 1; q < tr.Count; q++)
                    if (Math.Abs(tr[q].T - (tr[i].T - 1.0)) < Math.Abs(tr[j].T - (tr[i].T - 1.0))) j = q;
                var dt = tr[i].T - tr[j].T;
                if (dt < 0.4 || tr[i].Pcts[k] < 0 || tr[j].Pcts[k] < 0) return null;
                return (int)Math.Round((Num.Mod1(tr[i].Pcts[k] - tr[j].Pcts[k] + 0.5) - 0.5) * len / dt * 3.6);
            }
            var steps = new[] { -6, -4, -3, -2, -1.5, -1, -0.5, 0, 0.5, 1, 2, 3 }
                .Where(d => tr[0].T <= t0 + d && t0 + d <= tr[^1].T).ToArray();
            var (a, b) = (At(-3), At(1.5));
            var near = new double[cars];
            for (var k = 0; k < cars; k++)
            {
                near[k] = double.NaN;
                if (solo || b <= a || k == me) continue;
                for (var r = a; r <= b; r++)
                {
                    var v = Math.Abs(Rel(r, k));
                    if (!double.IsNaN(v) && (double.IsNaN(near[k]) || v < near[k])) near[k] = v;
                }
            }
            var order = solo ? new List<int>()
                : Enumerable.Range(0, cars).Where(k => !double.IsNaN(near[k]) && near[k] < 35).OrderBy(k => near[k]).Take(5).ToList();
            var dist0 = tr[At(0)].Pct * len;
            var c = CornerAt(dist0);
            JsonObject Point(double step, int k, bool own)
            {
                var row = At(step);
                var o = new JsonObject { ["t"] = step };
                if (own) o["kmh"] = (int)Math.Round(tr[row].Speed * 3.6);
                else
                {
                    o["rel_m"] = (int)Math.Round(Rel(row, k));
                    o["kmh"] = Kmh(k, row);
                }
                if (tr[row].Surf[k] != Ir.OnTrack) o["off_track"] = true;
                return o;
            }
            var nearby = new JsonArray();
            foreach (var k in order)
            {
                var d = DriverOf(k);
                nearby.Add(new JsonObject
                {
                    ["car"] = $"#{d.S("CarNumber") ?? k.ToString()} {d.S("UserName") ?? ""}",
                    ["closest_m"] = (int)Math.Round(near[k]),
                    ["trace"] = new JsonArray(steps.Where(s => !double.IsNaN(Rel(At(s), k)))
                        .Select(s => (JsonNode?)Point(s, k, false)).ToArray()),
                });
            }
            var report = new JsonObject
            {
                ["where"] = c is not null ? c.Label : $"{dist0:0} m into the lap",
                ["driver"] = new JsonArray(steps.Select(s => (JsonNode?)Point(s, me, true)).ToArray()),
                ["cars_nearby"] = nearby,
                ["legend"] = "t = seconds relative to the incident (0 = incident counted). rel_m = along-track " +
                             "distance to the driver: + ahead of him, - behind. Position only for other cars (no lateral data, no " +
                             "contact flag, speeds +-5 km/h); driver_inputs has his own exact 60 Hz pedals, steer, yaw and slip.",
            };
            if (solo) report["solo_session"] = "Lone Qualify / Testing: no other physical cars are on track with the driver";
            if (DriverInputsAround(t0) is { } inputs) report["driver_inputs"] = inputs;
            return report;
        }
    }

    /// <summary>Compact summary of the driver's own 60 Hz pedals, steering, yaw and slip around session time t0.</summary>
    private JsonObject? DriverInputsAround(double t0)
    {
        if (_past.Count == 0) return null;
        // search backwards from the end (recent samples share the current session clock)
        var win = new List<Past>();
        for (var i = _past.Count - 1; i >= 0; i--)
        {
            var st = _past[i].Row[Analysis.Time];
            if (st < t0 - 6.0 && win.Count > 0) break;
            if (st >= t0 - 5.0 && st <= t0 + 2.5) win.Add(_past[i]);
            if (win.Count == 0 && _past.Count - i > 60 * 90) break;
        }
        if (win.Count < 5) return null;
        win.Reverse();
        var (peakBrake, maxSlip, absOn, offTrack) = (0.0, 0.0, false, false);
        var samples = new JsonArray();
        var step = Math.Max(1, win.Count / 18);
        for (var i = 0; i < win.Count; i++)
        {
            var p = win[i];
            var r = p.Row;
            peakBrake = Math.Max(peakBrake, r[3]);
            if (r[2] > 5 && Math.Abs(p.Slip) > Math.Abs(maxSlip)) maxSlip = p.Slip;
            if (r[8] > 0.5) absOn = true;
            if (r[Analysis.Surf] != Analysis.OnTrack) offTrack = true;
            if (i % step != 0 && i != win.Count - 1) continue;
            samples.Add(FormattableString.Invariant(
                $"t={r[Analysis.Time] - t0:+0.0;-0.0}s {r[0]:0}m {r[2] * 3.6:0}kmh brk={r[3] * 100:0}% thr={r[4] * 100:0}% str={r[5] * 180 / Math.PI:0}deg yaw={r[7] * 180 / Math.PI:0} slip={p.Slip:0.0}deg") +
                (r[8] > 0.5 ? " ABS" : "") + (r[Analysis.Surf] != Analysis.OnTrack ? " OFF" : ""));
        }
        return new JsonObject
        {
            ["peak_brake_pct"] = (int)Math.Round(peakBrake * 100),
            ["max_slip_deg"] = Math.Round(maxSlip, 1),
            ["abs_triggered"] = absOn,
            ["off_track"] = offTrack,
            ["samples"] = samples,
        };
    }

    // ------------------------------------------------------------------ everything the SDK exposes
    public static readonly string[] Sections =
    {
        "WeekendInfo", "SessionInfo", "DriverInfo", "CarSetup", "SplitTimeInfo", "QualifyResultsInfo", "RadioInfo", "CameraInfo",
    };

    /// <summary>Live variable names (with unit and description) whose name or description contains text.</summary>
    public string VarSearch(string text = "")
    {
        if (!Connected) return "sim not connected";
        var words = Regex.Split((text ?? "").ToLowerInvariant(), @"[\s,]+").Where(w => w != "").ToList();
        var found = _ir.Vars
            .Where(h => words.Count == 0 || words.Any(w => h.Name.ToLowerInvariant().Contains(w) || h.Desc.ToLowerInvariant().Contains(w)))
            .Select(h => $"{h.Name}{(h.Count > 1 ? $"[{h.Count}]" : "")} [{h.Unit}] {h.Desc}").ToList();
        if (found.Count > 150)                                         // the full list is ~330 names: names only
            return $"{found.Count} variables (search with a word for units and descriptions): " +
                   string.Join(" ", found.Select(o => o.Split(' ')[0]));
        var all = $"{found.Count} variables\n{string.Join("\n", found)}";
        return all.Length > 9000 ? all[..9000] : all;
    }

    /// <summary>Current values of any live variables. Per-car arrays are keyed by car number and driver.</summary>
    public JsonObject VarRead(IEnumerable<string> names)
    {
        if (!Connected) return new JsonObject { ["error"] = "sim not connected" };
        var known = _ir.Vars.Select(v => v.Name).ToHashSet();
        var cars = new Dictionary<int, string>();
        try
        {
            foreach (var d in _ir.Session("DriverInfo")!["Drivers"]!.AsArray())
                if (!d.B("IsSpectator")) cars[(int)d.D("CarIdx")!.Value] = $"#{d.S("CarNumber") ?? "?"} {d.S("UserName") ?? ""}";
        }
        catch { }
        static JsonNode? One(object? v) => v switch
        {
            double d => double.IsFinite(d) ? Math.Round(d, 4) : null, int i => i, uint u => u, bool b => b, string s => s, _ => null,
        };
        var result = new JsonObject();
        foreach (var n in names.Take(60))
        {
            if (!known.Contains(n))
            {
                var low = n.ToLowerInvariant();
                var similar = known.Where(k => k.ToLowerInvariant().Contains(low) || low.Contains(k.ToLowerInvariant())).Take(8).ToList();
                result[n] = "unknown variable" + (similar.Count > 0 ? "; similar: " + string.Join(", ", similar) : "");
                continue;
            }
            var v = _ir.Get(n);
            if (v is Array arr)
            {
                var items = arr.Cast<object>().Select(One).ToList();
                if (n.StartsWith("CarIdx") && cars.Count > 0)
                {
                    var byCar = new JsonObject();
                    for (var i = 0; i < items.Count; i++)
                        if (cars.TryGetValue(i, out var who)) byCar[who] = items[i];
                    result[n] = byCar;
                }
                else result[n] = new JsonArray(items.ToArray());
            }
            else result[n] = One(v);
        }
        return result;
    }

    /// <summary>Any part of the session document (weekend, sessions and results, drivers, car setup, sectors...).</summary>
    public string Info(string section = "", string path = "")
    {
        if (!Connected) return "sim not connected";
        if (!Sections.Contains(section)) return "sections: " + string.Join(", ", Sections);
        var v = _ir.Session(section);
        foreach (var p in Regex.Split(path ?? "", "[./]").Where(p => p != ""))
        {
            var next = v switch
            {
                JsonArray a when int.TryParse(p, out var i) && i >= 0 && i < a.Count => a[i],
                JsonObject o when o.ContainsKey(p) => o[p],
                _ => Missing,
            };
            if (ReferenceEquals(next, Missing))
            {
                var here = v switch
                {
                    JsonObject o => "[" + string.Join(", ", o.Select(kv => kv.Key)) + "]",
                    JsonArray a => $"list of {a.Count}",
                    _ => Json.Str(v),
                };
                return $"no '{p}' here; available: {here}";
            }
            v = next;
        }
        var txt = Json.Str(v);
        if (txt.Length <= 9000) return txt;
        var hint = v is JsonObject obj ? "[" + string.Join(", ", obj.Select(kv => kv.Key)) + "]"
            : $"list of {(v as JsonArray)?.Count} items, add an index to the path";
        return txt[..9000] + " ...TRUNCATED; narrow with path. Here: " + hint;
    }

    private static readonly JsonNode Missing = JsonValue.Create("\0missing")!;

    private void BuildRefMetrics()
    {
        var metrics = new Dictionary<string, CornerMetrics>();
        foreach (var c in Corners)
            if (Ref is not null && Analysis.Metrics(Ref, c) is { } m) metrics[c.Id] = m;
        RefMetrics = metrics;
    }

    public void SaveMap()
    {
        lock (Sync)
        {
            if (Key is null) return;
            var doc = new JsonObject
            {
                ["track"] = TrackName.Trim(), ["car"] = CarName, ["length_m"] = (int)Math.Round(LengthM),
                ["note"] = "Auto-detected from telemetry. 'name' and 'marker' may be edited; geometry is rebuilt " +
                           "only if this file is deleted.",
                ["corners"] = Json.Node(Corners),
            };
            File.WriteAllText(TrackFile(".json"), doc.ToJsonString(Json.Indented), new UTF8Encoding(false));
        }
    }

    /// <summary>Pick up names/markers the engineer wrote into the map file, keeping geometry.</summary>
    public void ReloadMap()
    {
        lock (Sync)
        {
            try
            {
                var disk = JsonNode.Parse(File.ReadAllText(TrackFile(".json")))!["corners"].Deserialize<List<Corner>>(Json.Opts)!
                    .ToDictionary(c => c.Id);
                foreach (var c in Corners)
                {
                    if (!disk.TryGetValue(c.Id, out var d)) continue;
                    c.Name = d.Name ?? "";
                    if (d.Marker is not null) c.Marker = d.Marker;
                }
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ tick
    private void Tick()
    {
        var ir = _ir;
        ir.Freeze();
        if (Key is null || ir.I("SessionTick") is { } tick && tick % 600 == 0) LoadSession();
        if (Key is null) return;
        var s = new Snap
        {
            OnTrack = ir.B("IsOnTrack"), Lap = ir.I("Lap") ?? 0, Dist = ir.D("LapDist") ?? 0, Pct = ir.D("LapDistPct") ?? 0,
            Speed = ir.D("Speed") ?? 0, Brake = ir.D("Brake") ?? 0, Throttle = ir.D("Throttle") ?? 0,
            Steer = ir.D("SteeringWheelAngle") ?? 0, SteerMax = ir.D("SteeringWheelAngleMax") is { } sm && sm != 0 ? sm : 8.0,
            Flags = (uint)(ir.D("SessionFlags") ?? 0), PitRoad = ir.B("OnPitRoad"),
            Surface = ir.I("PlayerTrackSurface") ?? 0, Fuel = ir.D("FuelLevel"), T = ir.D("SessionTime"),
            SessionTimeLeft = ir.D("SessionTimeRemain"), SessionLapsLeft = ir.I("SessionLapsRemainEx"),
            Pos = ir.I("PlayerCarPosition") ?? 0, ClassPos = ir.I("PlayerCarClassPosition") ?? 0,
            LastLap = ir.D("LapLastLapTime") ?? 0, BestLap = ir.D("LapBestLapTime") ?? 0,
            Incidents = ir.I("PlayerCarMyIncidentCount") ?? 0, Wetness = ir.I("TrackWetness") ?? 0,
            SessionNum = ir.I("SessionNum") ?? 0, SessionState = ir.I("SessionState"),
        };
        // race over for the driver: he crosses the line after the chequered flag is out, or the sim goes to cool-down
        if ((s.SessionNum, s.SessionState) != _finSeen)
        {
            if (s.SessionState is < 5) _finished = false;
            else if (s.SessionState == 6) Finish(s);
            _finSeen = (s.SessionNum, s.SessionState);
        }
        CheckRaceAlerts(s);
        s.TrafficS = Traffic(s.Pct);
        Snap = s;
        if (++_n % 3 == 0)                                             // rivals at 20 Hz, also while the driver sits in the pits
        {
            try { TraceTick(s); }
            catch (Exception e) { Log.Error("incident trace failed", e); }
            try { TrackRivals(s.T ?? 0.0); }
            catch (Exception e)
            {
                Log.Error("rival tracking failed", e);
                _rv = new();
            }
        }
        if (!s.OnTrack)
        {
            (_buf, _bufLap, _prevPct, _nextCorner) = (new(), 0, null, 0);
            return;
        }
        var row = new double[Channels.Length];
        for (var i = 0; i < row.Length; i++) row[i] = ir.D(Channels[i]) ?? 0.0;
        var at = 0.0;
        if (_past.Count > 0)
        {
            var dt = row[Analysis.Time] - _past[^1].Row[Analysis.Time];
            at = _past[^1].At + (dt is > 0 and < 7200 ? dt : 1.0 / 60);       // a new session restarts the sim's clock
        }
        var (vx, vy) = (ir.D("VelocityX") ?? 0.0, ir.D("VelocityY") ?? 0.0);
        var idx = _past.Count;
        _past.Add(new Past(s.Lap, row, Math.Abs(vx) > 3 ? Math.Atan2(vy, vx) * 180 / Math.PI : 0, (ir.D("LatAccel") ?? 0.0) / 9.81, at));
        IndexPast(s.Lap, idx);
        if (_past.Count > PastMax + 36000)
        {
            _past.RemoveRange(0, _past.Count - PastMax);
            RebuildLapSpans();
        }
        if (_prevPct is > 0.9 && s.Pct < 0.1) FinishLap(s);
        _prevPct = s.Pct;
        if (_buf.Count == 0) (_lapFuel0, _lapValid, _bufLap) = (s.Fuel, true, s.Lap);
        else if (s.Lap > 0) _bufLap = s.Lap;
        _buf.Add(row);
        if (s.Surface != Ir.OnTrack || s.PitRoad) _lapValid = false;
        // corner finished?
        if (Corners.Count > 0 && Ref is not null && _nextCorner < Corners.Count)
        {
            var c = Corners[_nextCorner];
            if (s.Dist > c.SegEnd + 5)
            {
                _nextCorner++;
                CornerDone(c, s);
            }
        }
    }

    /// <summary>Smallest time gap (s) to any other car on track, by lap distance. 99 when alone.</summary>
    private double Traffic(double pct)
    {
        try
        {
            var (pcts, pit, me) = (_ir.Arr("CarIdxLapDistPct"), _ir.IArr("CarIdxOnPitRoad"), _ir.I("PlayerCarIdx"));
            if (pcts is null || pit is null) return 99.0;
            var (lapS, best) = (RefTime ?? 100.0, 99.0);
            for (var i = 0; i < pcts.Length; i++)
            {
                if (i == me || pcts[i] < 0 || pit[i] != 0) continue;
                var d = Math.Abs(pcts[i] - pct);
                d = Math.Min(d, 1 - d) * lapS;
                if (d < best) best = d;
            }
            return Math.Round(best, 1);
        }
        catch
        {
            return 99.0;
        }
    }

    private void IndexPast(int lap, int idx)
    {
        if (!_lapSpans.TryGetValue(lap, out var spans))
        {
            _lapSpans[lap] = new List<(int, int)> { (idx, idx + 1) };
            return;
        }
        var last = spans[^1];
        if (last.End == idx) spans[^1] = (last.Start, idx + 1);
        else spans.Add((idx, idx + 1));
    }

    private void RebuildLapSpans()
    {
        _lapSpans.Clear();
        for (var i = 0; i < _past.Count; i++) IndexPast(_past[i].Lap, i);
    }

    // ------------------------------------------------------------------ laps and corners
    private void CornerDone(Corner c, Snap s)
    {
        var lo = Math.Min(c.BrakeLo ?? c.SegStart - 120, c.SegStart) - 25;
        var g = Analysis.ResampleRange(_buf, lo, c.SegEnd + 15, LengthM);
        if (g is null || !RefMetrics.TryGetValue(c.Id, out var reference)) return;
        if (Analysis.Metrics(g, c) is not { } me) return;
        var blk = Analysis.Compare(c, me, reference);
        try
        {
            if (RivalCorner(c, g) is { } rv)
            {
                rv["you_time_in_corner_s"] = Math.Round(me.TimeS, 2);
                blk["rival"] = rv;
            }
        }
        catch (Exception e) { Log.Error("rival compare failed", e); }
        blk["lap"] = s.Lap;
        blk["id"] = c.Id;
        var slip = 0.0;                                               // largest sideways angle on this pass
        for (var i = _past.Count - 1; i >= 0 && _past[i].Lap == s.Lap && _past[i].Row[Analysis.Dist] >= c.SegStart; i--)
            if (_past[i].Row[2] > 8 && Math.Abs(_past[i].Slip) > Math.Abs(slip)) slip = _past[i].Slip;
        blk["max_slip_deg"] = Math.Round(slip, 1);
        if (History.LastOrDefault(b => b.S("id") == c.Id) is { } before && Analysis.Progress(before, blk) is { } change)
            blk["vs_your_previous_pass"] = change;
        History.Add(blk);
        if (History.Count > 20000) History.RemoveRange(0, History.Count - 20000);   // in practice: the whole session
        OnCorner?.Invoke((JsonObject)blk.DeepClone());
    }

    private void Finish(Snap s)
    {
        if (_finished || !SessionType(s).Contains("race", StringComparison.OrdinalIgnoreCase) || Laps.Count == 0) return;
        _finished = true;
        OnFinish?.Invoke();
    }

    private void FinishLap(Snap s)
    {
        if ((s.SessionState ?? 0) >= 5) Finish(s);
        var buf = _buf;
        var finishedLap = _bufLap > 0 ? _bufLap : Math.Max(0, s.Lap - 1);
        (_buf, _bufLap, _nextCorner) = (new(), 0, 0);
        if (buf.Count < 600) return;
        var full = buf[0][Analysis.Dist] < 60 && buf[^1][Analysis.Dist] > LengthM - 60;
        var lapTime = buf[^1][Analysis.Time] - buf[0][Analysis.Time] + 1.0 / 60;
        var valid = full && _lapValid;
        if (full && _lapFuel0 is { } f0 && s.Fuel is { } fuelNow && !s.PitRoad)
        {
            var used = f0 - fuelNow;
            if (used > 0.05 && used < 30)
            {
                _fuelUsed.Add(used);
                if (_fuelUsed.Count > 5) _fuelUsed.RemoveRange(0, _fuelUsed.Count - 5);
                _lapFuel.Add((finishedLap, Math.Round(used, 3)));
                if (_lapFuel.Count > 80) _lapFuel.RemoveRange(0, _lapFuel.Count - 80);
            }
        }
        var lap = new LapInfo { Lap = finishedLap, Time = Math.Round(lapTime, 3), Valid = valid };
        Laps.Add(lap);
        if (valid)
        {
            try
            {
                var g = Analysis.Resample(buf, LengthM);
                if (g is not null && (OwnRefTime is null || RefIsProvisional || lapTime < OwnRefTime - 0.01))
                {
                    AdoptRef(g, lapTime, provisional: false);
                    lap.NewRef = true;
                }
            }
            catch (Exception e) { Log.Error("reference update failed", e); }
        }
        else if (full && !s.PitRoad && Ref is null)
        {
            // Don't leave the driver blind for 10 minutes after a 1x on lap 1: build the corner map and a provisional ref right away
            try
            {
                var g = Analysis.Resample(buf, LengthM);
                if (g is not null)
                {
                    AdoptRef(g, lapTime, provisional: true);
                    Log.Info($"provisional corner map built from lap {lap.Lap} ({lapTime:0.000}, {Corners.Count} corners)");
                }
            }
            catch (Exception e) { Log.Error("provisional reference failed", e); }
        }
        Log.Info($"lap {lap.Lap}: {lapTime:0.000} valid={valid} new_ref={lap.NewRef}");
        OnLap?.Invoke(lap);
    }

    // ------------------------------------------------------------------ race-sense alerts (100% official SDK)
    private void CheckRaceAlerts(Snap s)
    {
        var st = SessionType(s);
        // 1. Sub-session transition (e.g. Practice -> Lone Qualify -> Race Grid on the same car/track)
        if (_lastSessionNum >= 0 && s.SessionNum != _lastSessionNum)
        {
            var prevType = _lastSessionType;
            (_alertedFlags, _lastPitRoad, _prevGapAhead, _prevGapBehind, _prevAheadName, _prevBehindName) = (0, null, null, null, "", "");
            History.Clear(); Laps.Clear(); _fuelUsed.Clear(); _lapFuel.Clear();
            var tt = (_ir.D("TrackTempCrew") ?? _ir.D("TrackTemp")) is { } t ? FormattableString.Invariant($" | track {t:0.0}C") : "";
            var fuel = s.Fuel is { } f ? FormattableString.Invariant($" | fuel {f:0.1}L") : "";
            var wake = st.Contains("race", StringComparison.OrdinalIgnoreCase) || st.Contains("qual", StringComparison.OrdinalIgnoreCase);
            var msg = $"SESSION PHASE: {prevType} -> {st}{tt}{fuel}";
            Log.Info(msg);
            OnAlert?.Invoke(msg, wake);
        }
        _lastSessionNum = s.SessionNum;
        _lastSessionType = st;

        // 2. Critical race flags (rising edge only; official irsdk_Flags)
        const uint meatball = 0x00100000, black = 0x00010000, furled = 0x00080000, white = 0x00000002, caution = 0x00004000 | 0x00008000;
        const uint watched = meatball | black | furled | white | caution;
        var active = s.Flags & watched;
        var raised = active & ~_alertedFlags;
        _alertedFlags = active;
        if (s.OnTrack && raised != 0)
        {
            if ((raised & meatball) != 0)
                OnAlert?.Invoke(FormattableString.Invariant(
                    $"FLAG: MEATBALL REPAIR (mandatory {_ir.D("PitRepairLeft") ?? 0:0}s, optional {_ir.D("PitOptRepairLeft") ?? 0:0}s, fast repairs available: {_ir.I("FastRepairAvailable") ?? 0})"), true);
            if ((raised & black) != 0) OnAlert?.Invoke("FLAG: BLACK FLAG (penalty)", true);
            if ((raised & furled) != 0) OnAlert?.Invoke("FLAG: FURLED BLACK (slowdown / warning)", true);
            if ((raised & white) != 0 && st.Contains("race", StringComparison.OrdinalIgnoreCase))
                OnAlert?.Invoke($"FLAG: WHITE FLAG (final lap, P{(s.ClassPos > 0 ? s.ClassPos : s.Pos)}, fuel {s.Fuel ?? 0:0.1}L)", true);
            if ((raised & caution) != 0 && st.Contains("race", StringComparison.OrdinalIgnoreCase))
                OnAlert?.Invoke("FLAG: FULL COURSE CAUTION", true);
        }

        // 3. Weather / wetness transitions (Tempest rain)
        if (_lastWetness >= 0 && s.Wetness != _lastWetness && s.OnTrack && (s.Wetness >= 2 || _lastWetness >= 2))
        {
            var precip = (int)Math.Round((_ir.D("Precipitation") ?? 0) * 100);
            var crossed = (_lastWetness < 2 && s.Wetness >= 2) || (_lastWetness >= 2 && s.Wetness < 2) || Math.Abs(s.Wetness - _lastWetness) >= 2;
            OnAlert?.Invoke($"WEATHER: track wetness {_lastWetness} -> {s.Wetness}/7 (rain {precip}%)", crossed);
        }
        _lastWetness = s.Wetness;

        // 4. Pit entry & pit exit transitions
        if (s.OnTrack)
        {
            if (_lastPitRoad is false && s.PitRoad)
            {
                var sv = ReadPitServiceObject();
                var inRace = st.Contains("race", StringComparison.OrdinalIgnoreCase);
                var (fpl, left) = (FuelPerLap(), LapsLeft());
                var need = fpl is { } p && left is { } l && s.Fuel is { } f ? Math.Max(0, (int)Math.Ceiling(p * (l + 0.5) - f)) : (int?)null;
                var fuelEnabled = sv.B("fuel_enabled");
                var fuelQueued = sv.D("fuel_to_add_l") ?? 0;
                var repair = _ir.D("PitRepairLeft") ?? 0;
                var lim = _ir.Session("WeekendInfo")?.S("TrackPitSpeedLimit") ?? "?";
                var missingFuel = inRace && need is > 1 && (!fuelEnabled || fuelQueued < need - 1);
                var wake = missingFuel || repair > 0;
                OnAlert?.Invoke($"PIT ENTRY: limit {lim} | queued {Json.Str(sv)} | repair {repair:0}s" +
                    (need is not null ? $" | need ~{need}L to finish" : ""), wake);
            }
            else if (_lastPitRoad is true && !s.PitRoad)
            {
                var inRace = st.Contains("race", StringComparison.OrdinalIgnoreCase);
                var fpl = FuelPerLap();
                var fuelLaps = fpl is { } p and > 0 && s.Fuel is { } f ? FormattableString.Invariant($" ({f / p:0.1} laps)") : "";
                OnAlert?.Invoke(FormattableString.Invariant(
                    $"PIT EXIT: P{(s.ClassPos > 0 ? s.ClassPos : s.Pos)} | fuel {s.Fuel ?? 0:0.1}L{fuelLaps} | fresh tyres may be cold"), inRace);
            }
            _lastPitRoad = s.PitRoad;
        }
        else _lastPitRoad = null;
    }

    /// <summary>Racecraft summary for a completed lap: position, gaps ahead/behind and how each gap changed since the previous lap.</summary>
    public (string Summary, bool Notable) LapRacecraftSummary()
    {
        lock (Sync)
        {
            if (Snap is not { } s || !SessionType(s).Contains("race", StringComparison.OrdinalIgnoreCase)) return ("", false);
            var parts = new List<string>();
            var pos = s.ClassPos > 0 ? s.ClassPos : s.Pos;
            if (pos > 0) parts.Add($"P{pos}");
            var notable = false;
            try
            {
                var (me, positions, f2, cls) = (_ir.I("PlayerCarIdx")!.Value, _ir.IArr("CarIdxClassPosition")!,
                    _ir.Arr("CarIdxF2Time")!, _ir.IArr("CarIdxClass")!);
                var mine = positions[me];
                if (mine > 0)
                {
                    int aheadIdx = -1, behindIdx = -1;
                    for (var i = 0; i < positions.Length; i++)
                    {
                        if (cls[i] != cls[me] || positions[i] <= 0) continue;
                        if (positions[i] == mine - 1) aheadIdx = i;
                        else if (positions[i] == mine + 1) behindIdx = i;
                    }
                    if (aheadIdx >= 0)
                    {
                        var gap = Math.Round(Math.Abs(f2[me] - f2[aheadIdx]), 1);
                        var name = DriverOf(aheadIdx)?.S("UserName")?.Split(' ').LastOrDefault() ?? $"car {aheadIdx}";
                        var delta = _prevGapAhead is { } prev && _prevAheadName == name ? Math.Round(gap - prev, 1) : (double?)null;
                        if (delta is { } d && Math.Abs(d) >= 0.4 && gap < 4.0) notable = true;
                        parts.Add(FormattableString.Invariant($"ahead {name} {gap:0.0}s") +
                            (delta is { } dd && Math.Abs(dd) >= 0.1 ? FormattableString.Invariant($" ({dd:+0.0;-0.0}s)") : ""));
                        (_prevGapAhead, _prevAheadName) = (gap, name);
                    }
                    else (_prevGapAhead, _prevAheadName) = (null, "");
                    if (behindIdx >= 0)
                    {
                        var gap = Math.Round(Math.Abs(f2[behindIdx] - f2[me]), 1);
                        var name = DriverOf(behindIdx)?.S("UserName")?.Split(' ').LastOrDefault() ?? $"car {behindIdx}";
                        var delta = _prevGapBehind is { } prev && _prevBehindName == name ? Math.Round(gap - prev, 1) : (double?)null;
                        if (delta is { } d && d <= -0.4 && gap < 3.0) notable = true;
                        parts.Add(FormattableString.Invariant($"behind {name} {gap:0.0}s") +
                            (delta is { } dd && Math.Abs(dd) >= 0.1 ? FormattableString.Invariant($" ({dd:+0.0;-0.0}s)") : ""));
                        (_prevGapBehind, _prevBehindName) = (gap, name);
                    }
                    else (_prevGapBehind, _prevBehindName) = (null, "");
                }
            }
            catch { }
            return (parts.Count > 0 ? string.Join(" | ", parts) : "", notable);
        }
    }

    // ------------------------------------------------------------------ derived numbers for the model
    public double? FuelPerLap()
    {
        lock (Sync)
            return _fuelUsed.Count == 0 ? null : _fuelUsed.Count < 5 ? _fuelUsed.Max() : _fuelUsed.Average();
    }

    public double? LapsLeft()
    {
        lock (Sync)
        {
            if (Snap is not { } s) return null;
            if (s.SessionLapsLeft is { } n and >= 0 and < 30000) return n;
            var lapS = RefTime ?? (s.BestLap > 0 ? s.BestLap : (double?)null);
            if (s.SessionTimeLeft is { } t and > 0 and < 100000 && lapS is { } l) return Math.Ceiling(t / l) + 1.0;
            return null;
        }
    }

    private JsonObject Gaps()
    {
        var o = new JsonObject();
        try
        {
            var (me, pos, f2, cls) = (_ir.I("PlayerCarIdx")!.Value, _ir.IArr("CarIdxClassPosition")!, _ir.Arr("CarIdxF2Time")!,
                _ir.IArr("CarIdxClass")!);
            var mine = pos[me];
            if (mine <= 0) return o;
            for (var i = 0; i < pos.Length; i++)
            {
                if (cls[i] != cls[me] || pos[i] <= 0) continue;
                if (pos[i] == mine - 1) o["gap_ahead_s"] = Math.Round(Math.Abs(f2[me] - f2[i]), 1);
                else if (pos[i] == mine + 1) o["gap_behind_s"] = Math.Round(Math.Abs(f2[i] - f2[me]), 1);
            }
        }
        catch { }
        return o;
    }

    public string SessionType() { lock (Sync) return SessionType(Snap); }

    private string SessionType(Snap? s)
    {
        try
        {
            return _ir.Session("SessionInfo")!["Sessions"]!.AsArray()[s?.SessionNum ?? 0].S("SessionType") ?? "?";
        }
        catch
        {
            return "?";
        }
    }

    /// <summary>Compact block sent to Radio with every phrase.</summary>
    public JsonObject State()
    {
        lock (Sync)
        {
            if (Snap is not { } s) return new JsonObject { ["sim"] = "not connected" };
            var st = new JsonObject
            {
                ["driver"] = Driver, ["car"] = CarName, ["track"] = TrackName.Trim(), ["session"] = SessionType(s),
                ["in_car"] = s.OnTrack, ["lap"] = s.Lap, ["lap_dist_m"] = (int)Math.Round(s.Dist),
                ["speed_kmh"] = (int)Math.Round(s.Speed * 3.6),
            };
            if (Rival is { } rv)
                st["fastest_rival_lap"] = new JsonObject { ["driver"] = rv.Driver, ["lap_s"] = Math.Round(rv.Lap, 3), ["set"] = rv.When };
            if (RefTime is null) st["ref_lap"] = "none yet - needs one clean lap (no off-track, no pit)";
            if (s.Pos != 0) st["class_pos"] = s.ClassPos != 0 ? s.ClassPos : s.Pos;
            foreach (var (k, v) in Gaps()) st[k] = v?.DeepClone();
            if (s.LastLap > 0) st["last_lap_s"] = Math.Round(s.LastLap, 3);
            if (s.BestLap > 0) st["best_lap_s"] = Math.Round(s.BestLap, 3);
            if (RefTime is { } rt)
            {
                st["ref_lap_s"] = Math.Round(rt, 3);
                st["ref_source"] = RefSource;
            }
            var (fpl, left) = (FuelPerLap(), LapsLeft());
            if (s.Fuel is { } fuel)
            {
                st["fuel_l"] = Math.Round(fuel, 1);
                if (fpl is { } perLap)
                {
                    st["fuel_per_lap_l"] = Math.Round(perLap, 2);
                    st["fuel_laps"] = Math.Round(fuel / perLap, 1);
                }
            }
            if (left is { } lapsLeft && s.OnTrack)
            {
                st["laps_left"] = lapsLeft;
                if (fpl is { } perLap && s.Fuel is { } f && f > 0.05 && SessionType(s).Contains("race", StringComparison.OrdinalIgnoreCase))
                {
                    st["fuel_needed_to_finish_l"] = Math.Round(perLap * lapsLeft, 1);
                    st["fuel_to_add_l"] = Math.Max(0, (int)Math.Ceiling(perLap * (lapsLeft + 0.5) - f));
                }
            }
            if (s.PitRoad) st["on_pit_road"] = true;
            if ((s.Flags & Ir.Yellow) != 0) st["yellow_flag"] = true;
            if (s.Wetness > 1) st["track_wetness_1to7"] = s.Wetness;
            st["incidents"] = s.Incidents;
            try                                                        // tyres: compound now, wear as measured at last stop
            {
                var names = new SortedDictionary<int, string>();
                if (_ir.Session("DriverInfo")?["DriverTires"] is JsonArray tyres)
                    foreach (var t in tyres) names[(int)t.D("TireIndex")!.Value] = t.S("TireCompoundType") ?? "";
                if (_ir.I("PlayerTireCompound") is { } cur)
                {
                    st["tyre_compound"] = names.GetValueOrDefault(cur, "compound " + cur);
                    if (names.Count > 1)
                        st["tyre_compounds_available"] = new JsonArray(names.Select(kv => (JsonNode?)$"{kv.Key}={kv.Value}").ToArray());
                }
                var wear = new JsonObject();
                foreach (var w in new[] { "LF", "RF", "LR", "RR" })
                    if (_ir.D(w + "wearL") is { } l)
                        wear[w] = (int)Math.Round(Math.Min(l, Math.Min(_ir.D(w + "wearM") ?? l, _ir.D(w + "wearR") ?? l)) * 100);
                if (wear.Count > 0) st["tyre_tread_left_pct_at_last_pit_visit"] = wear;
            }
            catch { }
            if (CornerAt(s.Dist) is { } now) st["now_in"] = now.Id;
            return st;
        }
    }

    /// <summary>
    /// How the driver actually drove any stretch he has already passed, from the recorded samples: one line per
    /// step with speed, pedals, steering, gear, yaw, slip. One corner (on a given lap, or back = 0 for his latest
    /// pass, 1 for the one before), a stretch of a lap by distance, or a time window that started secondsAgo and
    /// lasts seconds. Needs no reference lap.
    /// </summary>
    public string DrivingTrace(string? cornerId, int back, int? lap, double secondsAgo, double seconds, double? fromM, double? toM,
        bool compareRef = false)
    {
        lock (Sync)
        {
            if (_past.Count < 30) return "nothing recorded yet: he has not driven since the app started";
            var minLap = _lapSpans.Count > 0 ? _lapSpans.Keys.Min() : _past[0].Lap;
            var covers = $"the recording holds everything he drove since the app started: {_past[^1].At / 60:0} min, " +
                         $"laps {minLap}-{_past[^1].Lap}";
            // [from, to) index runs of one lap inside a distance band using O(1) lap spans
            List<(int From, int To)> RunsInSpan(int spanStart, int spanEnd, double a, double b)
            {
                var runs = new List<(int, int)>();
                var start = -1;
                for (var i = spanStart; i <= spanEnd; i++)
                {
                    var inside = i < spanEnd && _past[i].Row[Analysis.Dist] >= a && _past[i].Row[Analysis.Dist] <= b;
                    if (inside && start < 0) start = i;
                    else if (!inside && start >= 0)
                    {
                        if (i - start >= 30) runs.Add((start, i));
                        start = -1;
                    }
                }
                return runs;
            }
            List<(int From, int To)> Runs(double a, double b, int? onLap, int maxNewest = int.MaxValue)
            {
                var runs = new List<(int, int)>();
                if (onLap is { } targetLap)
                {
                    if (_lapSpans.TryGetValue(targetLap, out var spans))
                        foreach (var (s0, s1) in spans) runs.AddRange(RunsInSpan(s0, s1, a, b));
                    return runs;
                }
                // walk spans newest-first so latest passes return in microseconds
                var ordered = _lapSpans.Values.SelectMany(x => x).OrderByDescending(x => x.Start);
                foreach (var (s0, s1) in ordered)
                {
                    var sub = RunsInSpan(s0, s1, a, b);
                    for (var i = sub.Count - 1; i >= 0; i--)
                    {
                        runs.Add(sub[i]);
                        if (runs.Count >= maxNewest) break;
                    }
                    if (runs.Count >= maxNewest) break;
                }
                runs.Reverse();
                return runs;
            }
            int BinarySearchAt(double target)
            {
                var (lo, hi) = (0, _past.Count);
                while (lo < hi)
                {
                    var mid = (lo + hi) >> 1;
                    if (_past[mid].At < target) lo = mid + 1;
                    else hi = mid;
                }
                return lo;
            }
            var (from, to, what) = (0, 0, "");
            if (!string.IsNullOrEmpty(cornerId))
            {
                if (Corners.FirstOrDefault(c => c.Id == cornerId) is not { } c)
                    return $"unknown corner {cornerId}; known: {(Corners.Count > 0 ? string.Join(", ", Corners.Select(x => x.Id)) : "none - no corner map yet, use seconds_ago or lap with from_m/to_m instead")}";
                var runs = Runs(fromM ?? c.SegStart - 40, toM ?? c.SegEnd + 20, lap, lap is null ? back + 1 : int.MaxValue);
                if (runs.Count == 0) return $"no pass through {cornerId}{(lap is null ? "" : $" on lap {lap}")} is recorded; {covers}";
                if (lap is null && back >= runs.Count) return $"only {runs.Count} pass(es) through {cornerId} are recorded; passes_back max {runs.Count - 1}";
                (from, to) = runs[lap is null ? runs.Count - 1 - back : runs.Count - 1];
                what = $"{c.Label}, lap {_past[from].Lap} (corner zone {c.Start}-{c.End} m, apex {c.Apex} m)";
            }
            else if (lap is not null)
            {
                var runs = Runs(fromM ?? 0, toM ?? double.MaxValue, lap);
                if (runs.Count == 0) return $"lap {lap} is not recorded; {covers}";
                (from, to) = runs[^1];
                what = $"lap {lap}, {_past[from].Row[0]:0}-{_past[to - 1].Row[0]:0} m" +
                       (fromM is null && toM is null ? " (the whole lap, coarse: pass from_m / to_m or corner for detail)" : "");
            }
            else
            {
                var now = _past[^1].At;
                var (t0, t1) = (now - secondsAgo, now - secondsAgo + seconds);
                from = BinarySearchAt(t0);
                to = BinarySearchAt(t1 + 1e-6);
                if (from >= _past.Count || to - from < 10) return $"nothing was driven in that window; {covers}";
                what = $"from {now - _past[from].At:0} s ago to {now - _past[to - 1].At:0} s ago, lap {_past[from].Lap}";
            }
            var step = Math.Max(1, (to - from) / 60);
            var withRef = compareRef && Ref is not null;
            var sb = new StringBuilder();
            sb.Append("HOW HE DROVE: ").Append(what).Append(" | ").Append(covers).Append('\n');
            sb.Append("columns: lap_dist_m, seconds_from_start, kmh, brake_pct, throttle_pct, steer_deg (+ = left), gear, ")
              .Append("yaw_deg_per_s, slip_deg (car's sideways angle; large = sliding), lat_g")
              .Append(withRef ? ", ref_kmh, ref_brake_pct, ref_thr_pct" : "")
              .Append(", flags\n");
            var t = _past[from].At;
            var (vmin, vmax, peak, slip) = (double.MaxValue, 0.0, 0.0, 0.0);
            for (var i = from; i < to; i++)
            {
                var (r, p) = (_past[i].Row, _past[i]);
                (vmin, vmax, peak) = (Math.Min(vmin, r[2] * 3.6), Math.Max(vmax, r[2] * 3.6), Math.Max(peak, r[3]));
                if (r[2] > 8 && Math.Abs(p.Slip) > Math.Abs(slip)) slip = p.Slip;
                if ((i - from) % step != 0 && i != to - 1) continue;
                var flags = (r[8] > 0.5 ? " ABS" : "") + (r[Analysis.Surf] != Analysis.OnTrack ? " OFF-TRACK" : "");
                var refCol = "";
                if (withRef && Ref is { } rf)
                {
                    var ri = Math.Clamp((int)Math.Round(r[0]) - rf.X0, 0, rf.N - 1);
                    refCol = FormattableString.Invariant($", {rf.Speed[ri] * 3.6:0}, {rf.Brake[ri] * 100:0}, {rf.Thr[ri] * 100:0}");
                }
                sb.Append(FormattableString.Invariant(
                    $"{r[0]:0}, {p.At - t:0.0}, {r[2] * 3.6:0}, {r[3] * 100:0}, {r[4] * 100:0}, {r[5] * 180 / Math.PI:0}, {r[6]:0}, {r[7] * 180 / Math.PI:0}, {p.Slip:0.0}, {p.LatG:0.0}{refCol},{flags}\n"));
            }
            sb.Append(FormattableString.Invariant(
                $"summary: speed {vmin:0}-{vmax:0} km/h, peak brake {peak * 100:0} %, largest slip {slip:0.0} deg, {_past[to - 1].At - t:0.0} s long"));
            return sb.ToString();
        }
    }

    public Corner? CornerAt(double dist)
    {
        lock (Sync) return Corners.FirstOrDefault(c => c.SegStart <= dist && dist <= c.SegEnd);
    }

    public JsonArray CornerList()
    {
        lock (Sync)
            return new JsonArray(Corners.Select(c => (JsonNode?)new JsonObject
            {
                ["id"] = c.Id, ["name"] = c.Name, ["dir"] = c.Dir, ["type"] = c.Tight, ["apex_m"] = c.Apex,
            }).ToArray());
    }

    /// <summary>Where braking for this corner starts on the reference lap (the corner's start when it has none).</summary>
    public int BrakeTarget(Corner c) =>
        RefMetrics.TryGetValue(c.Id, out var m) && m.BrakeOnM is { } b and not 0 ? b : c.Start;

    /// <summary>Why proactive speech is not allowed right now, or null when it is.</summary>
    public string? Gate()
    {
        lock (Sync)
        {
            if (Snap is not { OnTrack: true } s) return "not in car";
            if (s.Brake > 0.1) return "braking";
            if (Math.Abs(s.Steer) > 0.15 * s.SteerMax) return "cornering";
            if (s.PitRoad) return "pit road";
            if (s.Surface != Ir.OnTrack) return "off track";
            if ((s.Flags & Ir.Yellow) != 0) return "yellow";
            if (s.TrafficS < 1.0) return "traffic";
            if (Ref is { } r)
            {
                var i = (int)Math.Min(Math.Max(s.Dist - r.X0, 0), r.N - 1);
                if (s.Speed < 0.5 * r.Speed[i]) return "slow";
            }
            return null;
        }
    }

    /// <summary>Seconds until the car reaches distM at reference pace (same lap only).</summary>
    public double? TimeTo(double distM)
    {
        lock (Sync)
        {
            if (Ref is not { } r || Snap is not { } s) return null;
            var (a, b) = ((int)(s.Dist - r.X0), (int)(distM - r.X0));
            if (a < 0 || a >= r.N || b < 0 || b >= r.N || b <= a) return null;
            return r.T[b] - r.T[a];
        }
    }

    // ------------------------------------------------------------------ rich car, pitbox, fuel & stint queries
    private SortedDictionary<int, string> TyreCompoundNames()
    {
        var names = new SortedDictionary<int, string>();
        try
        {
            if (_ir.Session("DriverInfo")?["DriverTires"] is JsonArray tyres)
                foreach (var t in tyres) names[(int)t.D("TireIndex")!.Value] = t.S("TireCompoundType") ?? "";
        }
        catch { }
        return names;
    }

    private JsonObject ReadPitServiceObject()
    {
        var fl = (int)(_ir.D("PitSvFlags") ?? 0);
        var tires = new JsonArray();
        foreach (var (name, bit) in new[] { ("LF", 1), ("RF", 2), ("LR", 4), ("RR", 8) })
            if ((fl & bit) != 0) tires.Add(name);
        var pressures = new JsonObject();
        foreach (var (k, v) in new[] { ("lf", "PitSvLFP"), ("rf", "PitSvRFP"), ("lr", "PitSvLRP"), ("rr", "PitSvRRP") })
            if (_ir.D(v) is { } p and > 0) pressures[k] = Math.Round(p, 1);
        var o = new JsonObject
        {
            ["fuel_enabled"] = (fl & 0x10) != 0,
            ["fuel_to_add_l"] = Math.Round(_ir.D("PitSvFuel") ?? 0, 1),
            ["tires_queued"] = tires,
            ["windshield"] = (fl & 0x20) != 0,
            ["fast_repair"] = (fl & 0x40) != 0,
        };
        if (pressures.Count > 0) o["pressures_kpa"] = pressures;
        if (_ir.I("PitSvTireCompound") is { } comp)
        {
            var names = TyreCompoundNames();
            o["compound_index"] = comp;
            if (names.TryGetValue(comp, out var cn)) o["compound_name"] = cn;
        }
        return o;
    }

    /// <summary>Complete pitbox state: queued service, repair timers, fast repairs, fuel target, pit limit.</summary>
    public JsonObject PitStatus(bool dryRun)
    {
        lock (Sync)
        {
            if (!Connected || Snap is not { } s) return new JsonObject { ["error"] = "sim not connected" };
            var o = new JsonObject
            {
                ["in_car"] = s.OnTrack,
                ["on_pit_road"] = s.PitRoad,
                ["in_pit_stall"] = _ir.B("PlayerCarInPitStall"),
                ["pitstop_active"] = _ir.B("PitstopActive"),
                ["pit_dry_run"] = dryRun,
                ["queued_service"] = ReadPitServiceObject(),
                ["repair_left_s"] = Math.Round(_ir.D("PitRepairLeft") ?? 0, 1),
                ["opt_repair_left_s"] = Math.Round(_ir.D("PitOptRepairLeft") ?? 0, 1),
                ["fast_repair_available"] = _ir.I("FastRepairAvailable") ?? 0,
                ["fast_repair_used"] = _ir.I("FastRepairUsed") ?? 0,
            };
            if (_ir.Session("WeekendInfo")?.S("TrackPitSpeedLimit") is { } lim) o["pit_speed_limit"] = lim;
            var names = TyreCompoundNames();
            if (names.Count > 0)
                o["available_compounds"] = new JsonArray(names.Select(kv => (JsonNode?)$"{kv.Key}={kv.Value}").ToArray());
            if (s.Fuel is { } fuel) o["fuel_l"] = Math.Round(fuel, 1);
            if (TankL > 0) o["tank_capacity_l"] = Math.Round(TankL, 1);
            var (fpl, left) = (FuelPerLap(), LapsLeft());
            if (fpl is { } perLap) o["fuel_per_lap_l"] = Math.Round(perLap, 2);
            if (left is { } lapsLeft) o["laps_left"] = lapsLeft;
            if (fpl is { } p && left is { } l && s.Fuel is { } f && f > 0.05)
                o["fuel_to_add_to_finish_l"] = Math.Max(0, (int)Math.Ceiling(p * (l + 0.5) - f));
            return o;
        }
    }

    /// <summary>Detailed fuel burn, range, stops needed, fuel-saving target, and pit window.</summary>
    public JsonObject FuelStrategy()
    {
        lock (Sync)
        {
            if (!Connected || Snap is not { } s) return new JsonObject { ["error"] = "sim not connected" };
            var o = new JsonObject
            {
                ["session"] = SessionType(s),
                ["lap"] = s.Lap,
                ["fuel_l"] = s.Fuel is { } f0 ? Math.Round(f0, 2) : null,
                ["tank_capacity_l"] = TankL > 0 ? Math.Round(TankL, 1) : null,
                ["pit_fuel_queued_l"] = Math.Round(_ir.D("PitSvFuel") ?? 0, 1),
                ["laps_sampled"] = _fuelUsed.Count,
            };
            if (s.Fuel is { } f && TankL > 0) o["fuel_pct"] = (int)Math.Round(f / TankL * 100);
            if (_fuelUsed.Count > 0)
            {
                var avg = _fuelUsed.Average();
                var max = _fuelUsed.Max();
                o["fuel_per_lap_avg_l"] = Math.Round(avg, 3);
                o["fuel_per_lap_max_l"] = Math.Round(max, 3);
                o["fuel_per_lap_last_l"] = Math.Round(_fuelUsed[^1], 3);
            }
            var (fpl, left) = (FuelPerLap(), LapsLeft());
            if (s.SessionTimeLeft is { } tl and > 0 and < 100000) o["session_time_left_s"] = Math.Round(tl, 0);
            if (left is { } lapsLeft) o["laps_left"] = lapsLeft;
            if (fpl is { } perLap and > 0 && s.Fuel is { } fuel)
            {
                var fuelLaps = fuel / perLap;
                o["laps_on_current_fuel"] = Math.Round(fuelLaps, 1);
                if (left is { } ll and > 0)
                {
                    var exactNeed = Math.Max(0, perLap * ll - fuel);
                    var safeNeed = Math.Max(0, perLap * (ll + 0.5) - fuel);
                    var consNeed = Math.Max(0, perLap * (ll + 1.0) - fuel);
                    o["fuel_to_add_exact_l"] = Math.Round(exactNeed, 1);
                    o["fuel_to_add_safe_l"] = (int)Math.Ceiling(safeNeed);
                    o["fuel_to_add_conservative_l"] = (int)Math.Ceiling(consNeed);
                    o["can_finish_without_pit"] = fuel >= perLap * (ll + 0.2);
                    if (exactNeed > 0 && exactNeed / (perLap * ll) <= 0.15)
                        o["save_per_lap_to_skip_pit_l"] = Math.Round(exactNeed / ll, 3);
                    if (TankL > 0 && exactNeed > 0)
                    {
                        o["stops_needed"] = (int)Math.Ceiling(safeNeed / TankL);
                        var earliestPitIn = Math.Max(0, (int)Math.Floor(ll - TankL / perLap + 0.5));
                        var latestPitIn = Math.Max(0, (int)Math.Floor(fuelLaps - 0.5));
                        o["pit_window_laps_from_now"] = new JsonObject
                        {
                            ["earliest"] = earliestPitIn, ["latest"] = latestPitIn,
                        };
                    }
                }
            }
            else o["note"] = "no clean full lap fuel sample yet";
            return o;
        }
    }

    /// <summary>Live car health, tyres, in-car controls (brake bias, TC, ABS, ARB, diff...), weather, flags.</summary>
    public JsonObject CarStatus()
    {
        lock (Sync)
        {
            if (!Connected || Snap is not { } s) return new JsonObject { ["error"] = "sim not connected" };
            var o = new JsonObject
            {
                ["in_car"] = s.OnTrack, ["speed_kmh"] = (int)Math.Round(s.Speed * 3.6),
                ["gear"] = _ir.I("Gear") ?? 0, ["rpm"] = (int)Math.Round(_ir.D("RPM") ?? 0),
                ["incidents"] = s.Incidents,
            };
            // Tyres: compound, carcass/surface temps (C), cold pressures (kPa), last-pit wear (%)
            var tyres = new JsonObject();
            var names = TyreCompoundNames();
            if (_ir.I("PlayerTireCompound") is { } cur)
                tyres["compound"] = names.GetValueOrDefault(cur, "compound " + cur);
            var temps = new JsonObject();
            var pressures = new JsonObject();
            var wear = new JsonObject();
            foreach (var w in new[] { "LF", "RF", "LR", "RR" })
            {
                var l = _ir.D(w + "tempCL") ?? _ir.D(w + "tempL");
                var m = _ir.D(w + "tempCM") ?? _ir.D(w + "tempM");
                var r = _ir.D(w + "tempCR") ?? _ir.D(w + "tempR");
                if (l is not null && m is not null && r is not null && (l > 0 || m > 0 || r > 0))
                    temps[w.ToLowerInvariant()] = new JsonArray((int)Math.Round(l.Value), (int)Math.Round(m.Value), (int)Math.Round(r.Value));
                if (_ir.D(w + "coldPressure") is { } cp and > 0) pressures[w.ToLowerInvariant()] = Math.Round(cp, 1);
                if (_ir.D(w + "wearL") is { } wl)
                    wear[w.ToLowerInvariant()] = (int)Math.Round(Math.Min(wl, Math.Min(_ir.D(w + "wearM") ?? wl, _ir.D(w + "wearR") ?? wl)) * 100);
            }
            if (temps.Count > 0) tyres["temps_c_L_M_R"] = temps;
            if (pressures.Count > 0) tyres["cold_pressures_kpa"] = pressures;
            if (wear.Count > 0) tyres["tread_left_pct_last_pit"] = wear;
            o["tyres"] = tyres;

            // In-car driver controls (dcBrakeBias, dcTractionControl, dcABS, dcAntiRollFront, etc.)
            var dc = new JsonObject();
            foreach (var v in _ir.Vars)
            {
                if (!v.Name.StartsWith("dc", StringComparison.Ordinal) || v.Count != 1) continue;
                var val = _ir.D(v.Name);
                if (val is null || !double.IsFinite(val.Value)) continue;
                var key = v.Name[2..];
                dc[key] = Math.Round(val.Value, 2);
            }
            if (dc.Count > 0) o["in_car_controls"] = dc;

            // Engine, damage & warnings
            var health = new JsonObject();
            if (_ir.D("WaterTemp") is { } wt and > 0) health["water_temp_c"] = Math.Round(wt, 1);
            if (_ir.D("OilTemp") is { } ot and > 0) health["oil_temp_c"] = Math.Round(ot, 1);
            if (_ir.D("OilPress") is { } op and > 0) health["oil_press_bar"] = Math.Round(op, 2);
            var rep = _ir.D("PitRepairLeft") ?? 0;
            var opt = _ir.D("PitOptRepairLeft") ?? 0;
            if (rep > 0) health["mandatory_repair_s"] = Math.Round(rep, 1);
            if (opt > 0) health["optional_repair_s"] = Math.Round(opt, 1);
            health["fast_repair_available"] = _ir.I("FastRepairAvailable") ?? 0;
            var ew = (uint)(_ir.D("EngineWarnings") ?? 0);
            var warns = new List<string>();
            if ((ew & 0x01) != 0) warns.Add("water_temp_high");
            if ((ew & 0x02) != 0) warns.Add("fuel_pressure_low");
            if ((ew & 0x04) != 0) warns.Add("oil_pressure_low");
            if ((ew & 0x08) != 0) warns.Add("engine_stalled");
            if ((ew & 0x10) != 0) warns.Add("pit_speed_limiter");
            if ((ew & 0x20) != 0) warns.Add("rev_limiter");
            if ((ew & 0x40) != 0) warns.Add("oil_temp_high");
            if (warns.Count > 0) health["warnings"] = new JsonArray(warns.Select(x => (JsonNode?)x).ToArray());
            o["health"] = health;

            // Track & weather
            var weather = new JsonObject();
            if ((_ir.D("TrackTempCrew") ?? _ir.D("TrackTemp")) is { } tt) weather["track_temp_c"] = Math.Round(tt, 1);
            if (_ir.D("AirTemp") is { } at) weather["air_temp_c"] = Math.Round(at, 1);
            if (_ir.D("WindVel") is { } wv) weather["wind_kmh"] = Math.Round(wv * 3.6, 1);
            if (_ir.D("WindDir") is { } wd) weather["wind_dir_deg"] = (int)Math.Round(wd * 180 / Math.PI);
            if (_ir.D("Precipitation") is { } pr and > 0) weather["precipitation_pct"] = (int)Math.Round(pr * 100);
            weather["track_wetness_1to7"] = s.Wetness;
            if (_ir.Session("WeekendInfo")?.S("TrackSkies") is { } sky) weather["skies"] = sky;
            o["weather"] = weather;

            // Decoded session flags (official irsdk_Flags bitmask; 0x40000 is servicible/pit-open, not repair)
            var flags = new List<string>();
            if ((s.Flags & 0x0001) != 0) flags.Add("checkered");
            if ((s.Flags & 0x0002) != 0) flags.Add("white");
            if ((s.Flags & 0x0004) != 0) flags.Add("green");
            if ((s.Flags & Ir.Yellow) != 0) flags.Add("yellow");
            if ((s.Flags & 0x0010) != 0) flags.Add("red");
            if ((s.Flags & 0x0020) != 0) flags.Add("blue");
            if ((s.Flags & 0x0040) != 0) flags.Add("debris");
            if ((s.Flags & 0x00010000) != 0) flags.Add("black");
            if ((s.Flags & 0x00020000) != 0) flags.Add("disqualify");
            if ((s.Flags & 0x00080000) != 0) flags.Add("furled_black");
            if ((s.Flags & 0x00100000) != 0) flags.Add("meatball_repair");
            if (flags.Count > 0) o["flags"] = new JsonArray(flags.Select(x => (JsonNode?)x).ToArray());

            return o;
        }
    }

    /// <summary>Compare any two laps corner-by-corner, or analyze pace drop/stint trend across the session.</summary>
    public JsonObject CompareLaps(int? lapA, int? lapB, bool stintTrend)
    {
        lock (Sync)
        {
            if (History.Count == 0 && Laps.Count == 0) return new JsonObject { ["error"] = "no laps or corners recorded yet" };
            var o = new JsonObject { ["ref_lap_s"] = RefTime };
            if (stintTrend || (lapA is null && lapB is null && Laps.Count >= 4))
            {
                var clean = Laps.Where(l => l.Valid).ToList();
                var src = clean.Count >= 4 ? clean : Laps;
                if (src.Count >= 2)
                {
                    var half = Math.Max(1, src.Count / 2);
                    var early = src.Take(half).ToList();
                    var late = src.Skip(src.Count - half).ToList();
                    o["stint_trend"] = new JsonObject
                    {
                        ["laps_compared"] = $"{early[0].Lap}-{early[^1].Lap} vs {late[0].Lap}-{late[^1].Lap}",
                        ["early_avg_s"] = Math.Round(early.Average(l => l.Time), 3),
                        ["late_avg_s"] = Math.Round(late.Average(l => l.Time), 3),
                        ["delta_s"] = Math.Round(late.Average(l => l.Time) - early.Average(l => l.Time), 3),
                        ["best_lap"] = Json.Node(src.OrderBy(l => l.Time).First()),
                    };
                    var earlySet = early.Select(l => l.Lap).ToHashSet();
                    var lateSet = late.Select(l => l.Lap).ToHashSet();
                    var byCorner = new List<(string Id, double Delta, double EarlyLoss, double LateLoss)>();
                    foreach (var c in Corners)
                    {
                        var ec = History.Where(b => b.S("id") == c.Id && earlySet.Contains((int)(b.D("lap") ?? -99))).ToList();
                        var lc = History.Where(b => b.S("id") == c.Id && lateSet.Contains((int)(b.D("lap") ?? -99))).ToList();
                        if (ec.Count == 0 || lc.Count == 0) continue;
                        var el = ec.Average(b => b.D("loss_s") ?? 0);
                        var ll = lc.Average(b => b.D("loss_s") ?? 0);
                        byCorner.Add((c.Label, Math.Round(ll - el, 2), Math.Round(el, 2), Math.Round(ll, 2)));
                    }
                    o["stint_corner_drift"] = new JsonArray(byCorner.OrderByDescending(x => Math.Abs(x.Delta)).Take(6)
                        .Select(x => (JsonNode?)new JsonObject
                        {
                            ["corner"] = x.Id, ["delta_s"] = x.Delta, ["early_loss_s"] = x.EarlyLoss, ["late_loss_s"] = x.LateLoss,
                        }).ToArray());
                }
            }
            var lapsWithCorners = History.Select(b => (int)(b.D("lap") ?? 0)).Distinct().Order().ToList();
            if (lapsWithCorners.Count == 0) return o;
            var bLap = lapB ?? lapsWithCorners[^1];
            var aLap = lapA ?? (lapsWithCorners.Count >= 2 ? lapsWithCorners[^2] : lapsWithCorners[^1]);
            if (lapA is not null || lapB is not null || !stintTrend)
            {
                var mapA = History.Where(b => (int)(b.D("lap") ?? -99) == aLap).GroupBy(b => b.S("id") ?? "").ToDictionary(g => g.Key, g => g.Last());
                var mapB = History.Where(b => (int)(b.D("lap") ?? -99) == bLap).GroupBy(b => b.S("id") ?? "").ToDictionary(g => g.Key, g => g.Last());
                var infoA = Laps.LastOrDefault(l => l.Lap == aLap);
                var infoB = Laps.LastOrDefault(l => l.Lap == bLap);
                o["lap_a"] = aLap; o["lap_b"] = bLap;
                if (infoA is not null) o["lap_a_s"] = infoA.Time;
                if (infoB is not null) o["lap_b_s"] = infoB.Time;
                if (infoA is not null && infoB is not null) o["lap_delta_b_minus_a_s"] = Math.Round(infoB.Time - infoA.Time, 3);
                var diffs = new List<(double Abs, JsonObject Row)>();
                foreach (var c in Corners)
                {
                    if (!mapA.TryGetValue(c.Id, out var ba) || !mapB.TryGetValue(c.Id, out var bb)) continue;
                    var dt = Math.Round((bb.D("loss_s") ?? 0) - (ba.D("loss_s") ?? 0), 2);
                    var row = new JsonObject
                    {
                        ["corner"] = c.Label, ["delta_s"] = dt,
                        ["vmin_a"] = (ba["vmin_kmh"] as JsonObject).D("you"), ["vmin_b"] = (bb["vmin_kmh"] as JsonObject).D("you"),
                        ["exit_a"] = (ba["exit_kmh"] as JsonObject).D("you"), ["exit_b"] = (bb["exit_kmh"] as JsonObject).D("you"),
                    };
                    if (Analysis.Progress(ba, bb) is { } prog) row["diff"] = prog;
                    diffs.Add((Math.Abs(dt), row));
                }
                o["corners"] = new JsonArray(diffs.OrderByDescending(d => d.Abs).Select(d => (JsonNode?)d.Row).ToArray());
            }
            return o;
        }
    }

    // ------------------------------------------------------------------ reference lap finder & switcher (100% official .ibt / .csv / optional Garage 61 API)
    private sealed record IbtRefMeta(string FullPath, string FileName, string Folder, string Format, string Driver, double LapTime,
        double? TrackTempC, string Date);
    private readonly Dictionary<string, (DateTime Mtime, string Key, IbtRefMeta? Meta)> _ibtCache = new(StringComparer.OrdinalIgnoreCase);
    private (string Key, double At, Garage61.SearchResult Result)? _g61Cache;

    private static (double Time, List<double[]>? Rows)? ExtractBestCleanLap(IbtFile ibt, double lengthM, bool extractRows)
    {
        var reqCols = extractRows
            ? Channels
            : new[] { "LapDist", "SessionTime", "PlayerTrackSurface" };
        var cols = ibt.Columns(reqCols);
        var pitCols = ibt.Columns("OnPitRoad");
        if (cols is null || pitCols is null || cols[0].Length < 600) return null;
        var d = cols[0];
        var tCol = cols[1];
        var surfCol = extractRows ? cols[Analysis.Surf] : cols[2];
        var pit = pitCols[0];

        var wraps = new List<int>();
        for (var i = 1; i < d.Length; i++)
            if (d[i] - d[i - 1] < -0.5 * lengthM) wraps.Add(i);

        (double Time, int A, int B)? best = null;
        for (var w = 0; w + 1 < wraps.Count; w++)
        {
            var (a, b) = (wraps[w], wraps[w + 1]);
            if (b - a < 600 || d[a] > 60 || d[b - 1] < lengthM - 60) continue;
            var clean = true;
            for (var i = a; i < b && clean; i++)
                clean = surfCol[i] == Analysis.OnTrack && pit[i] == 0;
            if (!clean) continue;
            var lapT = tCol[b - 1] - tCol[a] + 1.0 / 60;
            if (lapT > 15 && (best is null || lapT < best.Value.Time)) best = (lapT, a, b);
        }
        if (best is null) return null;
        if (!extractRows) return (best.Value.Time, null);
        var (lo, hi) = (best.Value.A, best.Value.B);
        var rows = new List<double[]>(hi - lo);
        for (var i = lo; i < hi; i++) rows.Add(cols.Select(c => c[i]).ToArray());
        return (best.Value.Time, rows);
    }

    private List<IbtRefMeta> ScanIbtReferences(string key, string carPath, string trackSlug, double lengthM)
    {
        var candidates = new List<(FileInfo File, string Folder)>();
        try
        {
            if (Directory.Exists(Paths.References))
            {
                var dir = new DirectoryInfo(Paths.References);
                foreach (var f in dir.GetFiles("*.ibt", SearchOption.AllDirectories)
                             .Concat(dir.GetFiles("*.csv", SearchOption.AllDirectories))
                             .OrderByDescending(x => x.LastWriteTimeUtc).Take(32))
                    candidates.Add((f, "references"));
            }
        }
        catch { }
        try
        {
            if (Directory.Exists(Paths.IbtDir) && carPath != "" && trackSlug != "")
            {
                var prefix = $"{carPath}_{trackSlug}";
                foreach (var f in new DirectoryInfo(Paths.IbtDir).GetFiles(prefix + "*.ibt")
                             .OrderByDescending(x => x.LastWriteTimeUtc).Take(16))
                    candidates.Add((f, "telemetry"));
            }
        }
        catch { }

        var results = new List<IbtRefMeta>();
        foreach (var (f, folder) in candidates)
        {
            var mtime = f.LastWriteTimeUtc;
            lock (_ibtCache)
            {
                if (_ibtCache.TryGetValue(f.FullName, out var cached) && cached.Mtime == mtime)
                {
                    if (cached.Key == key && cached.Meta is not null) results.Add(cached.Meta);
                    continue;
                }
            }
            string fileKey = "";
            IbtRefMeta? meta = null;
            try
            {
                if (f.Extension.Equals(".csv", StringComparison.OrdinalIgnoreCase))
                {
                    var parsed = Garage61.ParseCsv(File.ReadAllText(f.FullName), lengthM);
                    if (parsed is { } p)
                    {
                        fileKey = key;
                        meta = new IbtRefMeta(f.FullName, f.Name, folder, "csv", Path.GetFileNameWithoutExtension(f.Name),
                            p.LapTime, null, mtime.ToLocalTime().ToString("yyyy-MM-dd"));
                    }
                }
                else
                {
                    using var ibt = new IbtFile(f.FullName);
                    var sess = SessionYaml.Parse(ibt.SessionInfo);
                    var wk = sess["WeekendInfo"];
                    var di = sess["DriverInfo"];
                    var me = Driver_(di, (int?)di?.D("DriverCarIdx") ?? -1);
                    fileKey = Slug(me?.S("CarPath") ?? "") + "_" + Slug(wk?.S("TrackName") ?? "");
                    if (fileKey == key)
                    {
                        var best = ExtractBestCleanLap(ibt, lengthM, extractRows: false);
                        if (best is { } b)
                        {
                            var driver = me?.S("UserName") ?? "Unknown";
                            double? tt = null;
                            if (wk?.S("TrackSurfaceTemp") is { } tts &&
                                double.TryParse(tts.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture, out var tv))
                                tt = Math.Round(tv, 1);
                            meta = new IbtRefMeta(f.FullName, f.Name, folder, "ibt", driver, Math.Round(b.Time, 3), tt,
                                mtime.ToLocalTime().ToString("yyyy-MM-dd"));
                        }
                    }
                }
            }
            catch (Exception e) { Log.Info($"ref scan skip {f.Name}: {e.Message}"); }
            lock (_ibtCache) _ibtCache[f.FullName] = (mtime, fileKey, meta);
            if (meta is not null) results.Add(meta);
        }
        return results.OrderBy(r => r.LapTime).ToList();
    }

    private async Task<Garage61.SearchResult?> SearchGarage61CachedAsync(string key, int? carId, string carName,
        int? trackId, string trackDisplay, string trackConfig)
    {
        if (!Garage61.HasToken) return null;
        if (_g61Cache is { } c && c.Key == key && Clock.Now - c.At < 120 && c.Result.Error is null) return c.Result;
        var res = await Garage61.SearchLapsAsync(carId, carName, trackId, trackDisplay, trackConfig, limit: 10);
        _g61Cache = (key, Clock.Now, res);
        return res;
    }

    /// <summary>
    /// Find, inspect, and switch the active reference lap between the driver's own PB, local official .ibt/.csv files
    /// (from engineer/references/ or Documents/iRacing/telemetry/), and (when configured) Garage 61 API laps.
    /// </summary>
    public async Task<(JsonObject Result, bool MapChanged)> ReferenceLapAsync(string action, string? file = null, string? lapId = null)
    {
        string? key;
        string carPath, trackSlug, carName, trackName, trackDisplay, trackConfig;
        int? carId, trackId;
        double lengthM;
        lock (Sync)
        {
            if (Key is null) return (new JsonObject { ["error"] = "no active car/track session yet" }, false);
            (key, carPath, trackSlug, carName, trackName, trackDisplay, trackConfig, carId, trackId, lengthM) =
                (Key, CarPath, TrackSlugName, CarName, TrackName.Trim(), TrackDisplayName, TrackConfigName, CarId, TrackId, LengthM);
        }

        var act = (action ?? "list").Trim().ToLowerInvariant();
        if (act == "use_own")
        {
            lock (Sync)
            {
                if (Key != key) return (new JsonObject { ["error"] = "session changed" }, false);
                var refPath = TrackFile(".ref.npz");
                if (!File.Exists(refPath))
                    return (new JsonObject { ["error"] = "no clean own PB saved yet for this car/track" }, false);
                var z = Npz.Load(refPath);
                var g = LoadGrid(z);
                var t = (double)z["lap_time"];
                try { File.Delete(TrackFile(".custom.npz")); } catch { }
                (Ref, RefTime, OwnRefTime, RefIsCustom, RefIsProvisional) = (g, t, t, false, false);
                RefSource = "driver's own best clean lap";
                BuildRefMetrics();
                Log.Info($"reference switched to own PB: {t:0.000}s");
                return (new JsonObject
                {
                    ["switched_to"] = "own_pb", ["ref_lap_s"] = Math.Round(t, 3), ["ref_source"] = RefSource,
                }, false);
            }
        }

        if (act == "use_garage61")
        {
            if (!Garage61.HasToken)
                return (new JsonObject
                {
                    ["error"] = "Garage 61 token is not configured (optional: add it in LapVox settings or drop a .csv/.ibt into engineer/references)",
                }, false);
            Garage61.LapMeta? chosen = null;
            var search = await SearchGarage61CachedAsync(key, carId, carName, trackId, trackDisplay, trackConfig);
            if (!string.IsNullOrWhiteSpace(lapId))
            {
                chosen = search?.Laps.FirstOrDefault(l => l.Id.Equals(lapId.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? new Garage61.LapMeta(lapId.Trim(), "Garage 61 driver", 0, 0, null, "Session", "", true);
            }
            else
            {
                chosen = search?.Laps.FirstOrDefault(l => l.CanViewTelemetry);
                if (chosen is null)
                    return (new JsonObject
                    {
                        ["error"] = search?.Error ?? search?.Note ?? "no downloadable Garage 61 telemetry laps found for this car/track",
                    }, false);
            }
            return await ActivateGarage61ReferenceAsync(key, lengthM, chosen, "selected Garage 61 lap");
        }

        // Disk scan & optional Garage 61 search run outside Tel.Sync in parallel so the 60 Hz reader never stalls
        var localTask = Task.Run(() => ScanIbtReferences(key, carPath, trackSlug, lengthM));
        var g61Task = SearchGarage61CachedAsync(key, carId, carName, trackId, trackDisplay, trackConfig);
        await Task.WhenAll(localTask, g61Task);
        var found = localTask.Result;
        var g61 = g61Task.Result;

        if (act == "list")
        {
            lock (Sync)
            {
                var arr = new JsonArray();
                foreach (var r in found.Take(12))
                {
                    var item = new JsonObject
                    {
                        ["file"] = r.FileName, ["folder"] = r.Folder, ["format"] = r.Format, ["driver"] = r.Driver,
                        ["lap_s"] = r.LapTime, ["date"] = r.Date,
                    };
                    if (r.TrackTempC is { } tt) item["track_temp_c"] = tt;
                    if (OwnRefTime is { } own) item["delta_vs_own_s"] = Math.Round(r.LapTime - own, 3);
                    arr.Add(item);
                }
                var o = new JsonObject
                {
                    ["active"] = RefTime is { } rt
                        ? new JsonObject { ["lap_s"] = Math.Round(rt, 3), ["source"] = RefSource, ["is_custom"] = RefIsCustom, ["is_provisional"] = RefIsProvisional }
                        : null,
                    ["own_pb_s"] = OwnRefTime is { } opb ? Math.Round(opb, 3) : null,
                    ["live_rival_lap"] = Rival is { } rv
                        ? new JsonObject { ["driver"] = rv.Driver, ["lap_s"] = Math.Round(rv.Lap, 3), ["set"] = rv.When, ["note"] = "speed & position only (no pedal trace)" }
                        : null,
                    ["references_folder"] = Paths.References,
                    ["local_files"] = arr,
                };
                if (g61 is not null)
                {
                    var gArr = new JsonArray();
                    foreach (var l in g61.Laps)
                    {
                        var gi = new JsonObject
                        {
                            ["lap_id"] = l.Id, ["driver"] = l.Driver, ["lap_s"] = l.LapTime,
                            ["telemetry_available"] = l.CanViewTelemetry, ["session"] = l.SessionType, ["date"] = l.Date,
                        };
                        if (l.DriverRating > 0) gi["irating"] = l.DriverRating;
                        if (l.TrackTempC is { } tt) gi["track_temp_c"] = tt;
                        if (OwnRefTime is { } own) gi["delta_vs_own_s"] = Math.Round(l.LapTime - own, 3);
                        gArr.Add(gi);
                    }
                    o["garage61_laps"] = gArr;
                    if (g61.Error is not null) o["garage61_error"] = g61.Error;
                    else if (g61.Note is not null) o["garage61_note"] = g61.Note;
                }
                if (found.Count == 0 && (g61 is null || g61.Laps.Count == 0))
                    o["hint"] = $"Drop any official .ibt or Garage 61 .csv lap into {Paths.References}, or WebSearch official lap time benchmarks for {carName} at {trackName}.";
                return (o, false);
            }
        }

        if (act == "auto")
        {
            double? own;
            bool provisional;
            lock (Sync) (own, provisional) = (OwnRefTime, RefIsProvisional);
            var bestLocal = found.FirstOrDefault();
            var bestG61 = g61?.Laps.FirstOrDefault(l => l.CanViewTelemetry);
            var baseline = own is { } oT && !provisional ? oT : double.PositiveInfinity;

            // Compare best Garage 61 downloadable lap vs best local .ibt/.csv vs own PB
            if (bestG61 is not null && bestG61.LapTime < baseline - 0.05 &&
                (bestLocal is null || bestG61.LapTime < bestLocal.LapTime - 0.05))
                return await ActivateGarage61ReferenceAsync(key, lengthM, bestG61, "auto (Garage 61 lap beats own PB & local files)");

            if (bestLocal is not null && bestLocal.LapTime < baseline - 0.05)
                return ActivateLocalReference(key, lengthM, bestLocal, "auto (faster local reference beats own PB)");

            if (own is not null && File.Exists(TrackFile(".ref.npz")))
            {
                var (res, changed) = await ReferenceLapAsync("use_own");
                res["reason"] = bestLocal is null && bestG61 is null
                    ? "auto (no faster reference found; using own PB)"
                    : FormattableString.Invariant($"auto (own PB {own.Value:0.000}s is already fastest)");
                return (res, changed);
            }
            return (new JsonObject
            {
                ["error"] = "no clean own PB and no matching reference laps found yet",
                ["references_folder"] = Paths.References,
            }, false);
        }

        if (act == "use_ibt")
        {
            if (found.Count == 0)
                return (new JsonObject
                {
                    ["error"] = $"no matching local .ibt or .csv files for {carName} at {trackName}",
                    ["references_folder"] = Paths.References,
                }, false);
            IbtRefMeta? pick;
            if (string.IsNullOrWhiteSpace(file))
            {
                pick = found[0];
            }
            else
            {
                var q = file.Trim();
                pick = found.FirstOrDefault(r => r.FileName.Equals(q, StringComparison.OrdinalIgnoreCase))
                    ?? found.FirstOrDefault(r => r.Folder == "references" && r.FileName.Contains(q, StringComparison.OrdinalIgnoreCase))
                    ?? found.FirstOrDefault(r => r.FileName.Contains(q, StringComparison.OrdinalIgnoreCase) || r.Driver.Contains(q, StringComparison.OrdinalIgnoreCase));
            }
            if (pick is null)
                return (new JsonObject
                {
                    ["error"] = $"no matching local file for '{file}'; available: " + string.Join(", ", found.Take(6).Select(r => r.FileName)),
                }, false);
            return ActivateLocalReference(key, lengthM, pick, "selected local file");
        }

        return (new JsonObject { ["error"] = $"unknown action '{action}'; use list, use_own, use_ibt, use_garage61, or auto" }, false);
    }

    private (JsonObject Result, bool MapChanged) ActivateLocalReference(string key, double lengthM, IbtRefMeta pick, string reason)
    {
        GridLap? g;
        double lapTime;
        try
        {
            if (pick.Format == "csv")
            {
                var parsed = Garage61.ParseCsv(File.ReadAllText(pick.FullPath), lengthM);
                if (parsed is not { } p)
                    return (new JsonObject { ["error"] = $"could not parse telemetry CSV {pick.FileName}" }, false);
                g = Analysis.Resample(p.Rows, lengthM);
                lapTime = p.LapTime;
            }
            else
            {
                using var ibt = new IbtFile(pick.FullPath);
                var best = ExtractBestCleanLap(ibt, lengthM, extractRows: true);
                if (best is not { Rows: not null } b)
                    return (new JsonObject { ["error"] = $"no clean full lap found inside {pick.FileName}" }, false);
                g = Analysis.Resample(b.Rows, lengthM);
                lapTime = b.Time;
            }
        }
        catch (Exception e)
        {
            return (new JsonObject { ["error"] = $"failed reading {pick.FileName}: {e.Message}" }, false);
        }
        if (g is null) return (new JsonObject { ["error"] = $"could not resample {pick.FileName}" }, false);
        var src = FormattableString.Invariant($"reference .{pick.Format}: {pick.Driver} ({lapTime:0.000}s, {pick.FileName})");
        return ActivateGridReference(key, g, lapTime, src, "local_" + pick.Format, reason, pick.Driver, pick.FileName);
    }

    private async Task<(JsonObject Result, bool MapChanged)> ActivateGarage61ReferenceAsync(string key, double lengthM,
        Garage61.LapMeta pick, string reason)
    {
        var (csv, err) = await Garage61.DownloadLapCsvAsync(pick.Id);
        if (csv is null) return (new JsonObject { ["error"] = err ?? "Garage 61 download failed" }, false);
        var parsed = Garage61.ParseCsv(csv, lengthM, pick.LapTime > 10 ? pick.LapTime : null);
        if (parsed is not { } p)
            return (new JsonObject { ["error"] = $"could not parse Garage 61 CSV for lap {pick.Id}" }, false);
        var g = Analysis.Resample(p.Rows, lengthM);
        if (g is null) return (new JsonObject { ["error"] = $"could not resample Garage 61 lap {pick.Id}" }, false);
        var src = FormattableString.Invariant($"Garage 61: {pick.Driver} ({p.LapTime:0.000}s, lap {pick.Id})");
        return ActivateGridReference(key, g, p.LapTime, src, "garage61", reason, pick.Driver, pick.Id);
    }

    private (JsonObject Result, bool MapChanged) ActivateGridReference(string key, GridLap g, double lapTime, string src,
        string switchedTo, string reason, string driver, string item)
    {
        lock (Sync)
        {
            if (Key != key) return (new JsonObject { ["error"] = "session changed" }, false);
            var mapChanged = false;
            if (Corners.Count == 0)
            {
                Corners = Analysis.FindCorners(g);
                SaveMap();
                mapChanged = true;
                Log.Info($"corner map built from reference: {Corners.Count} corners");
            }
            SaveGrid(TrackFile(".custom.npz"), g, lapTime, src);
            (Ref, RefTime, RefIsCustom, RefIsProvisional, RefSource) = (g, lapTime, true, false, src);
            BuildRefMetrics();
            Log.Info($"reference switched to {src}");
            var o = new JsonObject
            {
                ["switched_to"] = switchedTo, ["reason"] = reason, ["item"] = item,
                ["driver"] = driver, ["ref_lap_s"] = Math.Round(lapTime, 3), ["ref_source"] = src,
            };
            if (OwnRefTime is { } own)
            {
                o["own_pb_s"] = Math.Round(own, 3);
                o["delta_vs_own_s"] = Math.Round(lapTime - own, 3);
            }
            return (o, mapChanged);
        }
    }

    // ------------------------------------------------------------------ consistency & theoretical best lap
    /// <summary>Theoretical optimal lap (sum of driver's best clean corners) + per-corner braking/speed consistency.</summary>
    public JsonObject ConsistencyReport()
    {
        lock (Sync)
        {
            if (History.Count == 0 && Laps.Count == 0)
                return new JsonObject { ["error"] = "no laps or corners recorded yet" };

            static double StdDev(List<double> xs)
            {
                var mean = xs.Average();
                var v = xs.Sum(x => (x - mean) * (x - mean)) / xs.Count;
                return Math.Sqrt(v);
            }

            var o = new JsonObject
            {
                ["ref_lap_s"] = RefTime is { } rt0 ? Math.Round(rt0, 3) : null,
                ["ref_source"] = RefSource,
                ["total_laps"] = Laps.Count,
            };
            var cleanLaps = Laps.Where(l => l.Valid).ToList();
            o["clean_laps"] = cleanLaps.Count;
            double? bestClean = null;
            if (cleanLaps.Count > 0)
            {
                var times = cleanLaps.Select(l => l.Time).ToList();
                bestClean = times.Min();
                o["best_clean_lap_s"] = Math.Round(bestClean.Value, 3);
                o["avg_clean_lap_s"] = Math.Round(times.Average(), 3);
                if (times.Count >= 2) o["lap_time_std_s"] = Math.Round(StdDev(times), 3);
            }

            var cornerRows = new List<(double Score, JsonObject Row)>();
            var sumBestLoss = 0.0;
            var cornersWithClean = 0;
            foreach (var c in Corners)
            {
                var passes = History.Where(b => b.S("id") == c.Id).ToList();
                if (passes.Count == 0) continue;
                var cleanPasses = passes.Where(b => !b.B("off_track")).ToList();
                var losses = (cleanPasses.Count > 0 ? cleanPasses : passes).Select(b => b.D("loss_s") ?? 0).ToList();
                var bestLoss = losses.Min();
                var worstLoss = losses.Max();
                var avgLoss = losses.Average();
                if (cleanPasses.Count > 0) { sumBestLoss += bestLoss; cornersWithClean++; }
                var offTracks = passes.Count(b => b.B("off_track"));
                var brakes = passes.Select(b => (b["brake_start_m_from_lap_start"] as JsonObject)?.D("you"))
                    .Where(v => v is not null).Select(v => v!.Value).ToList();
                var vmins = passes.Select(b => (b["vmin_kmh"] as JsonObject)?.D("you"))
                    .Where(v => v is not null).Select(v => v!.Value).ToList();

                var row = new JsonObject
                {
                    ["corner"] = c.Label, ["passes"] = passes.Count,
                    ["avg_loss_s"] = Math.Round(avgLoss, 2),
                    ["best_loss_s"] = Math.Round(bestLoss, 2),
                    ["worst_loss_s"] = Math.Round(worstLoss, 2),
                    ["spread_s"] = Math.Round(worstLoss - bestLoss, 2),
                };
                if (brakes.Count >= 2) row["brake_std_m"] = Math.Round(StdDev(brakes), 1);
                if (vmins.Count >= 2) row["vmin_std_kmh"] = Math.Round(StdDev(vmins), 1);
                if (offTracks > 0) row["off_tracks"] = offTracks;
                var score = (worstLoss - bestLoss) + Math.Max(0, avgLoss) * 0.5 + offTracks * 0.15;
                cornerRows.Add((score, row));
            }

            if (RefTime is { } rt && cornersWithClean > 0)
            {
                var theo = rt + sumBestLoss;
                if (bestClean is { } bc) theo = Math.Min(theo, bc);
                o["theoretical_best_s"] = Math.Round(theo, 3);
                if (bestClean is { } bc2) o["potential_gain_vs_best_s"] = Math.Round(Math.Max(0, bc2 - theo), 3);
                o["potential_gain_vs_ref_s"] = Math.Round(rt - theo, 3);
            }
            o["corners_by_inconsistency"] = new JsonArray(cornerRows.OrderByDescending(x => x.Score).Take(8)
                .Select(x => (JsonNode?)x.Row).ToArray());
            return o;
        }
    }

    // ------------------------------------------------------------------ compact CarSetup summary
    /// <summary>Compact readable summary of the current CarSetup YAML section (1 call instead of exploring nested paths).</summary>
    public string SetupSummary()
    {
        lock (Sync)
        {
            if (!Connected) return "sim not connected";
            if (_ir.Session("CarSetup") is not JsonObject root) return "no CarSetup available in this session";
            var lines = new List<string>();
            void Walk(string prefix, JsonNode? node)
            {
                if (node is JsonObject obj)
                {
                    var scalars = new List<string>();
                    foreach (var (k, v) in obj)
                    {
                        if (k == "UpdateCount" || v is null) continue;
                        if (v is JsonValue)
                        {
                            var sv = v.ToString();
                            if (!string.IsNullOrWhiteSpace(sv)) scalars.Add($"{k}={sv}");
                        }
                        else Walk(prefix == "" ? k : $"{prefix}.{k}", v);
                    }
                    if (scalars.Count > 0) lines.Add($"{(prefix == "" ? "Setup" : prefix)}: {string.Join(", ", scalars)}");
                }
                else if (node is JsonArray arr)
                {
                    for (var i = 0; i < arr.Count; i++) Walk($"{prefix}[{i}]", arr[i]);
                }
            }
            Walk("", root);
            if (lines.Count == 0) return "CarSetup is empty";
            var text = string.Join("\n", lines);
            return text.Length > 4500 ? text[..4500] + "\n...TRUNCATED (use session_info section=CarSetup with path for rest)" : text;
        }
    }

    // ------------------------------------------------------------------ pit commands
    public string Pit(string item, int value = 0, bool dryRun = true) =>
        PitBatch(new JsonObject { ["item"] = item, ["value"] = value, ["confirmed"] = true }, dryRun);

    /// <summary>
    /// Execute one or many pit-service changes in a single batch with one 150 ms confirm wait (instead of 400 ms per tyre).
    /// Supports both single-item (item + value) and multi-item fields (fuel_l, tires, pressures_kpa, compound, windshield, fast_repair, clear_all).
    /// </summary>
    public string PitBatch(JsonObject args, bool dryRun = true)
    {
        var cmds = new List<(string Name, int Mode, int Value)>();
        var confirmed = args.B("confirmed");

        string? Add(string item, int value = 0)
        {
            if (item == "tires")
            {
                foreach (var t in new[] { "lf", "rf", "lr", "rr" })
                    if (Add(t, value) is { } err) return err;
                return null;
            }
            if (!Ir.Pit.TryGetValue(item, out var mode)) return $"rejected: unknown item '{item}'";
            if (item is "clear_all" or "fast_repair" && !confirmed)
                return "needs confirmation: ask the driver, then call again with confirmed=true";
            if (item == "fuel" && (value < 0 || value > Math.Max(TankL, 1) + 1))
                return $"rejected: fuel must be 0..{TankL:0} l";
            if (item is "lf" or "rf" or "lr" or "rr" && value != 0 && value is < 100 or > 250)
                return "rejected: tyre pressure must be 100..250 kPa (0 keeps the current one)";
            if (item == "compound" && value is < 0 or > 3)
                return "rejected: compound index 0..3";
            cmds.Add((item, mode, value));
            return null;
        }

        // Legacy single-item form
        if (args.S("item") is { Length: > 0 } singleItem)
        {
            if (Add(singleItem, (int)(args.D("value") ?? 0)) is { } err) return err;
        }
        // Multi-item batch form
        if (args.B("clear_all")) { if (Add("clear_all") is { } err) return err; }
        if (args.B("clear_fuel")) { if (Add("clear_fuel") is { } err) return err; }
        if (args.D("fuel_l") is { } fl)
        {
            if (fl <= 0) { if (Add("clear_fuel") is { } err) return err; }
            else if (Add("fuel", (int)Math.Round(fl)) is { } err) return err;
        }
        var defaultP = (int)(args.D("pressure_kpa") ?? 0);
        var pObj = args["pressures_kpa"] as JsonObject;
        int PressFor(string w) => (int)(pObj.D(w) ?? pObj.D(w.ToUpperInvariant()) ?? defaultP);
        if (args["tires"] is JsonValue tv && tv.TryGetValue<string>(out var tSpec))
        {
            var spec = tSpec.ToLowerInvariant();
            if (spec is "none" or "clear" or "clear_tires") { if (Add("clear_tires") is { } err) return err; }
            else
            {
                var wheels = spec switch
                {
                    "all" or "4" or "four" => new[] { "lf", "rf", "lr", "rr" },
                    "left" => new[] { "lf", "lr" },
                    "right" => new[] { "rf", "rr" },
                    "front" => new[] { "lf", "rf" },
                    "rear" => new[] { "lr", "rr" },
                    _ => spec.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries),
                };
                foreach (var w in wheels) if (Add(w, PressFor(w)) is { } err) return err;
            }
        }
        else if (args["tires"] is JsonArray tArr)
        {
            foreach (var w in tArr.Select(x => (x?.ToString() ?? "").ToLowerInvariant()))
                if (w != "" && Add(w, PressFor(w)) is { } err) return err;
        }
        else if (pObj is not null)
        {
            foreach (var w in new[] { "lf", "rf", "lr", "rr" })
                if ((pObj.D(w) ?? pObj.D(w.ToUpperInvariant())) is { } pw)
                    if (Add(w, (int)Math.Round(pw)) is { } err) return err;
        }
        if (args["compound"] is not null && args.D("compound") is { } cmp)
            if (Add("compound", (int)cmp) is { } err) return err;
        if (args["windshield"] is JsonValue wv && wv.TryGetValue<bool>(out var ws))
            if (Add(ws ? "windshield" : "clear_windshield") is { } err) return err;
        if (args["fast_repair"] is JsonValue frv && frv.TryGetValue<bool>(out var fr))
            if (Add(fr ? "fast_repair" : "clear_fast_repair") is { } err) return err;

        if (cmds.Count == 0) return "rejected: specify item or pit fields (fuel_l, tires, compound, windshield, fast_repair, clear_all)";

        lock (Sync)
        {
            if (Snap is not { OnTrack: true }) return "rejected: driver is not in the car";
            if (dryRun)
                return "DRY RUN (not sent): would set " + string.Join(", ", cmds.Select(c => $"{c.Name}={c.Value}"));
            foreach (var (_, mode, val) in cmds) _ir.PitCommand(mode, val);
        }
        Thread.Sleep(150);                                             // ~9 ticks at 60 Hz: one wait for the whole batch
        lock (Sync)
        {
            _ir.Freeze();
            return "sent " + string.Join(", ", cmds.Select(c => $"{c.Name}={c.Value}")) + " | now: " + Json.Str(ReadPitServiceObject());
        }
    }

    /// <summary>Feeds recorded samples through the same path as live ones (for offline checks).</summary>
    internal ISimFeed Feed => _ir;
}
