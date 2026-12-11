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
    public Action? OnSession, OnFinish;

    public bool Connected { get; private set; }
    public Snap? Snap { get; private set; }
    public string? Key { get; private set; }             // "<car>_<track>" of the current session
    public string TrackName { get; private set; } = "";
    public string CarName { get; private set; } = "";
    public string Driver { get; private set; } = "";
    public double LengthM { get; private set; }
    public double TankL { get; private set; }
    public List<Corner> Corners { get; private set; } = new();       // persisted in tracks/<key>.json
    public GridLap? Ref { get; private set; }                         // reference lap on the 1 m grid
    public double? RefTime { get; private set; }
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
    private List<double[]> _buf = new();
    // Everything the driver has driven on this car and track since the app started, at 60 Hz, across laps,
    // off-tracks and sessions (practice, qualifying, race): what the engineer looks back at. At = seconds on one
    // continuous clock, because the sim's session time starts again with every session.
    private sealed record Past(int Lap, double[] Row, double Slip, double LatG, double At);
    private readonly List<Past> _past = new();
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
        TrackName = (wk.S("TrackDisplayName") ?? "") + " " + (wk.S("TrackConfigName") ?? "");
        CarName = me.S("CarScreenName") ?? "";
        Driver = me.S("UserName") ?? "";
        LengthM = double.Parse((wk.S("TrackLength") ?? "0 km").Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture) * 1000;
        TankL = (di.D("DriverCarFuelMaxLtr") ?? 0) * (di.D("DriverCarMaxFuelPct") ?? 1);
        (Corners, Ref, RefTime, RefMetrics) = (new(), null, null, new());
        History.Clear(); Laps.Clear(); _fuelUsed.Clear(); _past.Clear();
        (_buf, _nextCorner) = (new(), 0);
        var (map, reference) = (TrackFile(".json"), TrackFile(".ref.npz"));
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
                var g = new GridLap { X = (double[])z["x"], X0 = (int)(double)z["x0"] };
                foreach (var ch in GridLap.Channels) g[ch] = (double[])z[ch];
                (Ref, RefTime) = (g, (double)z["lap_time"]);
                BuildRefMetrics();
            }
            catch (Exception e) { Log.Error("bad reference lap " + reference, e); }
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

    private void AdoptRef(GridLap g, double lapTime)
    {
        if (Corners.Count == 0)
        {
            Corners = Analysis.FindCorners(g);
            SaveMap();
            Log.Info($"corner map built: {Corners.Count} corners");
        }
        (Ref, RefTime) = (g, lapTime);
        BuildRefMetrics();
        var values = new List<KeyValuePair<string, object>> { new("lap_time", lapTime), new("x", g.X), new("x0", g.X0) };
        values.AddRange(GridLap.Channels.Select(ch => new KeyValuePair<string, object>(ch, g[ch])));
        Npz.Save(TrackFile(".ref.npz"), values);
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
                    if (best[k] > 0) r["best_lap_s"] = Math.Round(best[k], 3);
                    if (last[k] > 0) r["last_lap_s"] = Math.Round(last[k], 3);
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
        }
    }

    public JsonObject? IncidentReport(double? at = null)
    {
        lock (Sync)
        {
            var t0 = at ?? (_trace.Count > 0 ? _trace[^1].T - 4 : 0);
            var tr = _trace.Where(r => t0 - 8 <= r.T && r.T <= t0 + 4).ToList();
            if (tr.Count < 20) return null;
            var (len, me, cars) = (LengthM, tr[^1].Me, tr.Min(r => r.Pcts.Length));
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
                if (b <= a || k == me) continue;
                for (var r = a; r <= b; r++)
                {
                    var v = Math.Abs(Rel(r, k));
                    if (!double.IsNaN(v) && (double.IsNaN(near[k]) || v < near[k])) near[k] = v;
                }
            }
            var order = Enumerable.Range(0, cars).Where(k => !double.IsNaN(near[k]) && near[k] < 35)
                .OrderBy(k => near[k]).Take(5).ToList();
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
            return new JsonObject
            {
                ["where"] = c is not null ? c.Label : $"{dist0:0} m into the lap",
                ["driver"] = new JsonArray(steps.Select(s => (JsonNode?)Point(s, me, true)).ToArray()),
                ["cars_nearby"] = nearby,
                ["legend"] = "t = seconds relative to the incident (0 = incident counted). rel_m = along-track " +
                             "distance to the driver: + ahead of him, - behind. Position only: no lateral data, no " +
                             "contact flag, speeds +-5 km/h. A car far faster than the cars around it into a " +
                             "braking zone missed its braking; rel_m shrinking to ~0 from behind = it ran into " +
                             "the car ahead.",
            };
        }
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
            (_buf, _prevPct, _nextCorner) = (new(), null, 0);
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
        _past.Add(new Past(s.Lap, row, Math.Abs(vx) > 3 ? Math.Atan2(vy, vx) * 180 / Math.PI : 0, (ir.D("LatAccel") ?? 0.0) / 9.81, at));
        if (_past.Count > PastMax + 36000) _past.RemoveRange(0, _past.Count - PastMax);
        if (_prevPct is > 0.9 && s.Pct < 0.1) FinishLap(s);
        _prevPct = s.Pct;
        if (_buf.Count == 0) (_lapFuel0, _lapValid) = (s.Fuel, true);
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

    // ------------------------------------------------------------------ laps and corners
    private void CornerDone(Corner c, Snap s)
    {
        var g = Analysis.Resample(_buf, LengthM);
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
        (_buf, _nextCorner) = (new(), 0);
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
            }
        }
        var lap = new LapInfo { Lap = s.Lap - 1, Time = Math.Round(lapTime, 3), Valid = valid };
        Laps.Add(lap);
        if (valid)
        {
            try
            {
                var g = Analysis.Resample(buf, LengthM);
                if (g is not null && (RefTime is null || lapTime < RefTime - 0.01))
                {
                    AdoptRef(g, lapTime);
                    lap.NewRef = true;
                }
            }
            catch (Exception e) { Log.Error("reference update failed", e); }
        }
        Log.Info($"lap {lap.Lap}: {lapTime:0.000} valid={valid} new_ref={lap.NewRef}");
        OnLap?.Invoke(lap);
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
                st["ref_source"] = "driver's own best clean lap";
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
            if (left is { } lapsLeft)
            {
                st["laps_left"] = lapsLeft;
                if (fpl is { } perLap && s.Fuel is { } f)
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
            if (History.Count > 0) st["last_corner"] = History[^1].DeepClone();
            if (History.Count > 1)                                     // the ones before it, newest first
                st["corners_before_that"] = new JsonArray(History.AsEnumerable().Reverse().Skip(1).Take(3).Select(b =>
                {
                    var copy = (JsonObject)b.DeepClone();
                    copy.Remove("rival");
                    return (JsonNode?)copy;
                }).ToArray());
            return st;
        }
    }

    /// <summary>
    /// How the driver actually drove any stretch he has already passed, from the recorded samples: one line per
    /// step with speed, pedals, steering, gear, yaw, slip. One corner (on a given lap, or back = 0 for his latest
    /// pass, 1 for the one before), a stretch of a lap by distance, or a time window that started secondsAgo and
    /// lasts seconds. Needs no reference lap.
    /// </summary>
    public string DrivingTrace(string? cornerId, int back, int? lap, double secondsAgo, double seconds, double? fromM, double? toM)
    {
        lock (Sync)
        {
            if (_past.Count < 30) return "nothing recorded yet: he has not driven since the app started";
            var covers = $"the recording holds everything he drove since the app started: {_past[^1].At / 60:0} min, " +
                         $"laps {_past.Min(p => p.Lap)}-{_past[^1].Lap}";
            // [from, to) index runs of one lap inside a distance band, oldest first
            List<(int From, int To)> Runs(double a, double b, int? onLap)
            {
                var runs = new List<(int, int)>();
                var start = -1;
                for (var i = 0; i <= _past.Count; i++)
                {
                    var inside = i < _past.Count && _past[i].Row[Analysis.Dist] >= a && _past[i].Row[Analysis.Dist] <= b
                                 && (onLap is null || _past[i].Lap == onLap);
                    if (inside && start >= 0 && _past[i].Lap != _past[start].Lap)
                    {
                        if (i - start >= 30) runs.Add((start, i));
                        start = i;
                    }
                    else if (inside && start < 0) start = i;
                    else if (!inside && start >= 0)
                    {
                        if (i - start >= 30) runs.Add((start, i));
                        start = -1;
                    }
                }
                return runs;
            }
            var (from, to, what) = (0, 0, "");
            if (!string.IsNullOrEmpty(cornerId))
            {
                if (Corners.FirstOrDefault(c => c.Id == cornerId) is not { } c)
                    return $"unknown corner {cornerId}; known: {(Corners.Count > 0 ? string.Join(", ", Corners.Select(x => x.Id)) : "none - no corner map yet, use seconds_ago or lap with from_m/to_m instead")}";
                var runs = Runs(fromM ?? c.SegStart - 40, toM ?? c.SegEnd + 20, lap);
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
                from = _past.FindIndex(r => r.At >= t0);
                to = _past.FindLastIndex(r => r.At <= t1) + 1;
                if (from < 0 || to - from < 10) return $"nothing was driven in that window; {covers}";
                what = $"from {now - _past[from].At:0} s ago to {now - _past[to - 1].At:0} s ago, lap {_past[from].Lap}";
            }
            var step = Math.Max(1, (to - from) / 60);
            var sb = new StringBuilder();
            sb.Append("HOW HE DROVE: ").Append(what).Append(" | ").Append(covers).Append('\n');
            sb.Append("columns: lap_dist_m, seconds_from_start, kmh, brake_pct, throttle_pct, steer_deg (+ = left), gear, ")
              .Append("yaw_deg_per_s, slip_deg (car's sideways angle; large = sliding), lat_g, flags\n");
            var t = _past[from].At;
            var (vmin, vmax, peak, slip) = (double.MaxValue, 0.0, 0.0, 0.0);
            for (var i = from; i < to; i++)
            {
                var (r, p) = (_past[i].Row, _past[i]);
                (vmin, vmax, peak) = (Math.Min(vmin, r[2] * 3.6), Math.Max(vmax, r[2] * 3.6), Math.Max(peak, r[3]));
                if (r[2] > 8 && Math.Abs(p.Slip) > Math.Abs(slip)) slip = p.Slip;
                if ((i - from) % step != 0 && i != to - 1) continue;
                var flags = (r[8] > 0.5 ? " ABS" : "") + (r[Analysis.Surf] != Analysis.OnTrack ? " OFF-TRACK" : "");
                sb.Append(FormattableString.Invariant(
                    $"{r[0]:0}, {p.At - t:0.0}, {r[2] * 3.6:0}, {r[3] * 100:0}, {r[4] * 100:0}, {r[5] * 180 / Math.PI:0}, {r[6]:0}, {r[7] * 180 / Math.PI:0}, {p.Slip:0.0}, {p.LatG:0.0},{flags}\n"));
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

    // ------------------------------------------------------------------ pit commands
    public string Pit(string item, int value = 0, bool dryRun = true)
    {
        if (item == "tires") return string.Join("; ", new[] { "lf", "rf", "lr", "rr" }.Select(k => Pit(k, value, dryRun)));
        if (!Ir.Pit.TryGetValue(item, out var mode)) return $"rejected: unknown item '{item}'";
        lock (Sync)
        {
            if (Snap is not { OnTrack: true }) return "rejected: driver is not in the car";
            if (item == "fuel" && (value < 0 || value > Math.Max(TankL, 1) + 1)) return $"rejected: fuel must be 0..{TankL:0} l";
            if (item is "lf" or "rf" or "lr" or "rr" && value != 0 && value is < 100 or > 250)
                return "rejected: tyre pressure must be 100..250 kPa (0 keeps the current one)";
            if (item == "compound" && value is < 0 or > 3) return "rejected: compound index 0..3";
            if (dryRun) return $"DRY RUN (not sent): would set {item}={value}";
            _ir.PitCommand(mode, value);
        }
        Thread.Sleep(400);
        lock (Sync)
        {
            _ir.Freeze();
            var fl = (int)(_ir.D("PitSvFlags") ?? 0);
            var tyres = string.Join(" ", new[] { ("LF", 1), ("RF", 2), ("LR", 4), ("RR", 8) }.Where(t => (fl & t.Item2) != 0).Select(t => t.Item1));
            return $"sent {item}={value} | now: fuel_to_add={_ir.D("PitSvFuel") ?? 0:0} l fuel={(fl & 0x10) != 0} " +
                   $"tyres={(tyres == "" ? "none" : tyres)} windshield={(fl & 0x20) != 0} fast_repair={(fl & 0x40) != 0}";
        }
    }

    /// <summary>Feeds recorded samples through the same path as live ones (for offline checks).</summary>
    internal ISimFeed Feed => _ir;
}
