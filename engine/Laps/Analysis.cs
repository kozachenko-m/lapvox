using System.Text.Json.Nodes;

namespace RaceEngineer.Engine.Laps;

/// <summary>A lap on a 1 m distance grid. X[i] is metres from the start/finish line; X0 is X[0].</summary>
public sealed class GridLap
{
    public double[] X = Array.Empty<double>();
    public int X0;
    public double[] T = Array.Empty<double>(), Speed = Array.Empty<double>(), Brake = Array.Empty<double>(),
        Thr = Array.Empty<double>(), Steer = Array.Empty<double>(), Gear = Array.Empty<double>(),
        Yaw = Array.Empty<double>(), Abs = Array.Empty<double>(), Surf = Array.Empty<double>();

    public int N => X.Length;

    public static readonly string[] Channels = { "t", "speed", "brake", "thr", "steer", "gear", "yaw", "abs", "surf" };

    public double[] this[string channel]
    {
        get => channel switch
        {
            "x" => X, "t" => T, "speed" => Speed, "brake" => Brake, "thr" => Thr, "steer" => Steer,
            "gear" => Gear, "yaw" => Yaw, "abs" => Abs, "surf" => Surf,
            _ => throw new KeyNotFoundException(channel),
        };
        set
        {
            switch (channel)
            {
                case "x": X = value; break;
                case "t": T = value; break;
                case "speed": Speed = value; break;
                case "brake": Brake = value; break;
                case "thr": Thr = value; break;
                case "steer": Steer = value; break;
                case "gear": Gear = value; break;
                case "yaw": Yaw = value; break;
                case "abs": Abs = value; break;
                case "surf": Surf = value; break;
                default: throw new KeyNotFoundException(channel);
            }
        }
    }
}

/// <summary>One corner of the map built from telemetry. Positions are metres from the start/finish line.</summary>
public sealed class Corner
{
    public int Start { get; set; }
    public int End { get; set; }
    public int Apex { get; set; }
    public int? BrakeLo { get; set; }
    public int? BrakeOn { get; set; }
    public string Dir { get; set; } = "";
    public int RadiusM { get; set; }
    public string Tight { get; set; } = "";
    public bool Flat { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int SegStart { get; set; }
    public int SegEnd { get; set; }
    public string? Marker { get; set; }

    public string Label => (Id + " " + Name).Trim();
}

/// <summary>Numbers for one pass through a corner.</summary>
public sealed class CornerMetrics
{
    public int VminKmh { get; set; }
    public int Gear { get; set; }
    public int ApexM { get; set; }
    public double TimeS { get; set; }
    public double TEntry { get; set; }
    public double TMid { get; set; }
    public double TExit { get; set; }
    public int EntryKmh { get; set; }
    public int ExitKmh { get; set; }
    public bool OffTrack { get; set; }
    public int? BrakeOnM { get; set; }
    public int BrakePeakPct { get; set; }
    public int TrailM { get; set; }
    public double CoastS { get; set; }
    public double AbsS { get; set; }
    public int? ThrottleOnM { get; set; }
    public int? FullThrottleM { get; set; }
    public int YawPeakDegS { get; set; }                 // peak rotation rate in the corner
}

/// <summary>
/// Lap maths: resampling, corner detection, per-corner metrics, comparison with a reference lap.
/// No sim dependency, so it can be checked on recorded .ibt files.
/// A raw lap is rows of the ten columns in Cols, one row per 60 Hz sample.
/// </summary>
public static class Analysis
{
    public static readonly string[] Cols = { "dist", "t", "speed", "brake", "thr", "steer", "gear", "yaw", "abs", "surf" };
    public const int Dist = 0, Time = 1, Surf = 9;
    public const int OnTrack = 3;

    /// <summary>60 Hz samples to a 1 m grid. Null when the samples do not cover a usable stretch.</summary>
    public static GridLap? Resample(IReadOnlyList<double[]> raw, double lengthM) => ResampleCore(raw, 0, lengthM, lengthM, 60, 100);

    /// <summary>Fast corner-only resample: only touches samples in [fromM, toM] instead of the whole lap.</summary>
    public static GridLap? ResampleRange(IReadOnlyList<double[]> raw, double fromM, double toM, double lengthM) =>
        ResampleCore(raw, Math.Max(0, fromM), Math.Min(lengthM, toM), lengthM, 15, 20);

    private static GridLap? ResampleCore(IReadOnlyList<double[]> raw, double minDist, double maxDist, double lengthM, int minSamples, double minSpan)
    {
        if (raw.Count < minSamples) return null;
        var rows = new List<double[]>(Math.Min(raw.Count, 1024));   // strictly increasing distance only
        var max = double.NegativeInfinity;
        var lo = minDist - 25;
        var hi = maxDist + 25;
        for (var i = 0; i < raw.Count; i++)
        {
            var r = raw[i];
            var dist = r[Dist];
            if (dist < lo) continue;
            if (dist > hi) break;
            if (dist > max) { rows.Add(r); max = dist; }
        }
        if (rows.Count < minSamples) return null;
        var d = new double[rows.Count];
        for (var i = 0; i < rows.Count; i++) d[i] = rows[i][Dist];
        if (d[^1] - d[0] < minSpan) return null;
        var (first, last) = ((int)Math.Ceiling(Math.Max(d[0], minDist)), (int)Math.Floor(Math.Min(Math.Min(d[^1], maxDist), lengthM)));
        if (last < first) return null;
        var x = new double[last - first + 1];
        for (var i = 0; i < x.Length; i++) x[i] = first + i;
        var g = new GridLap { X = x, X0 = first };
        var col = new double[rows.Count];
        for (var c = 1; c < Cols.Length; c++)
        {
            for (var i = 0; i < rows.Count; i++) col[i] = rows[i][c];
            g[Cols[c]] = Num.Interp(x, d, col);
        }
        var t0 = g.T[0];
        for (var i = 0; i < g.T.Length; i++) g.T[i] -= t0;
        foreach (var name in new[] { "gear", "abs", "surf" })        // step channels: nearest, not interpolated
        {
            var c = Array.IndexOf(Cols, name);
            var step = new double[x.Length];
            for (var i = 0; i < x.Length; i++)
                step[i] = rows[Math.Clamp(Num.SearchSorted(d, x[i]), 0, d.Length - 1)][c];
            g[name] = step;
        }
        return g;
    }

    /// <summary>[start, end) index pairs of the true runs.</summary>
    private static List<(int Start, int End)> Blocks(int from, int to, Func<int, bool> on)
    {
        var runs = new List<(int, int)>();
        var start = -1;
        for (var i = from; i < to; i++)
        {
            var v = on(i);
            if (v && start < 0) start = i;
            else if (!v && start >= 0) { runs.Add((start, i)); start = -1; }
        }
        if (start >= 0) runs.Add((start, to));
        return runs;
    }

    /// <summary>
    /// (start, end, peak) of the braking that belongs to the corner with this apex, as grid indices.
    /// It must start in [lo, apex) and be released by ~40 m past the apex; braking that carries on further
    /// belongs to the next corner (e.g. a kink on the way into a hairpin).
    /// </summary>
    private static (int Start, int End, double Peak)? BrakeBlock(GridLap g, int lo, int apex)
    {
        var hi = Math.Min(apex + 40, g.N - 1);
        (int, int, double)? best = null;
        foreach (var (bs, be) in Blocks(lo, Math.Min(hi + 2, g.N), i => g.Brake[i] >= 0.05))
        {
            if (bs >= apex || be > hi) continue;
            var peak = Num.Max(g.Brake, bs, be);
            if (peak >= 0.10 && (best is null || peak > best.Value.Item3)) best = (bs, be, peak);
        }
        return best;
    }

    /// <summary>Corner zones from path curvature (yaw rate / speed) with hysteresis.</summary>
    public static List<Corner> FindCorners(GridLap g)
    {
        var n = g.N;
        var k = new double[n];
        for (var i = 0; i < n; i++) k[i] = g.Yaw[i] / Math.Max(g.Speed[i], 5.0);
        k = Num.Smooth(k, 21);
        var ak = k.Select(Math.Abs).ToArray();
        var zones = new List<(int S, int E, int Sign)>();
        foreach (var (s0, e0) in Blocks(0, n, i => ak[i] > 0.004))    // R < 250 m
        {
            var (s, e) = (s0, e0);
            var sign = Num.Mean(k, s, e) > 0 ? 1 : -1;
            while (s > 0 && ak[s - 1] > 0.0025 && (k[s - 1] > 0) == (sign > 0)) s--;
            while (e < n && ak[e] > 0.0025 && (k[e] > 0) == (sign > 0)) e++;
            zones.Add((s, e, sign));
        }
        var merged = new List<(int S, int E, int Sign)>();
        foreach (var z in zones)                                     // same direction and close together = one corner
        {
            if (merged.Count > 0 && z.Sign == merged[^1].Sign && z.S - merged[^1].E < 30)
                merged[^1] = (merged[^1].S, Math.Max(merged[^1].E, z.E), z.Sign);
            else merged.Add(z);
        }
        var x0 = g.X0;
        var corners = new List<Corner>();
        var prevApex = -1_000_000_000;
        foreach (var (s, e, _) in merged)
        {
            if (e - s < 20) continue;
            var apex = s + Num.ArgMin(g.Speed, s, e);
            var lo = Math.Min(Math.Max(Math.Max(0, s - 300), prevApex + 15), s);   // braking before the previous apex is not ours
            var blk = BrakeBlock(g, lo, apex);
            int? brakeOn = blk?.Start;
            var lift = Num.Max(g.Thr, lo, apex + 1) - Num.Min(g.Thr, s, e);
            var steer = Num.Mean(g.Steer, s, e);
            var yawApex = Math.Abs(g.Yaw[apex]);
            if (yawApex == 0) yawApex = 1e-3;
            var radius = g.Speed[apex] / yawApex;
            // no braking of its own and either no real lift or barely a bend: nothing to coach there
            var flat = brakeOn is null && (lift < 0.20 || radius >= 250);
            if (!flat) prevApex = apex;                               // a flat kink does not cut the next braking zone
            corners.Add(new Corner
            {
                Start = s + x0, End = e + x0, Apex = apex + x0, BrakeLo = lo + x0,
                BrakeOn = brakeOn is null ? null : brakeOn + x0,
                Dir = steer > 0 ? "left" : "right",                   // iRacing: positive steering angle = left
                RadiusM = (int)Math.Round(radius),
                Tight = radius < 25 ? "hairpin" : radius < 60 ? "tight" : radius < 120 ? "medium"
                    : radius < 250 ? "fast" : "flat-ish",
                Flat = flat,
            });
        }
        // segment used for timing: from a little before braking to a little after the exit, never overlapping
        for (var i = 0; i < corners.Count; i++)
        {
            var c = corners[i];
            c.Id = "T" + (i + 1);
            c.Name = "";
            c.SegStart = Math.Max(Or(c.BrakeOn, c.Start) - 30, i > 0 ? corners[i - 1].End : x0);
            var next = i + 1 < corners.Count ? corners[i + 1] : null;
            c.SegEnd = Math.Min(c.End + 60, next is null ? (int)g.X[^1] : Or(next.BrakeOn, next.Start) - 30);
            if (c.SegEnd <= c.End) c.SegEnd = c.End;
        }
        return corners;
    }

    private static int Or(int? value, int fallback) => value is null or 0 ? fallback : value.Value;

    private static int Idx(GridLap g, double metres) => (int)Math.Min(Math.Max(metres - g.X0, 0), g.N - 1);

    /// <summary>Numbers for one pass through corner c (zone boundaries come from the corner map).</summary>
    public static CornerMetrics? Metrics(GridLap g, Corner c)
    {
        if (g.X0 > c.SegStart || g.X[^1] < c.SegEnd) return null;
        var (a, b) = (Idx(g, c.SegStart), Idx(g, c.SegEnd));
        var (s, e) = (Idx(g, c.Start), Idx(g, c.End));
        var apex = s + Num.ArgMin(g.Speed, s, e + 1);
        var mapApex = Idx(g, c.Apex);
        var blk = BrakeBlock(g, Idx(g, c.BrakeLo ?? c.SegStart - 120), apex);
        var m = new CornerMetrics
        {
            VminKmh = (int)Math.Round(g.Speed[apex] * 3.6), Gear = (int)g.Gear[apex], ApexM = (int)g.X[apex],
            TimeS = g.T[b] - g.T[a], TEntry = g.T[s] - g.T[a], TMid = g.T[mapApex] - g.T[s],
            TExit = g.T[b] - g.T[mapApex],
            EntryKmh = (int)Math.Round(g.Speed[a] * 3.6), ExitKmh = (int)Math.Round(g.Speed[b] * 3.6),
        };
        for (var i = a; i <= b; i++)
            if (g.Surf[i] != OnTrack) { m.OffTrack = true; break; }
        var yaw = 0.0;
        for (var i = s; i <= e; i++) yaw = Math.Max(yaw, Math.Abs(g.Yaw[i]));
        m.YawPeakDegS = (int)Math.Round(yaw * 180 / Math.PI);
        double Dt(int i) => i == a ? 0 : g.T[i] - g.T[i - 1];
        if (blk is var (bs, be, peak))
        {
            m.BrakeOnM = (int)g.X[bs];
            m.BrakePeakPct = (int)Math.Round(peak * 100);
            var steerMax = 0.0;
            for (var i = s; i <= e; i++) steerMax = Math.Max(steerMax, Math.Abs(g.Steer[i]));
            var lim = 0.25 * (steerMax == 0 ? 1.0 : steerMax);
            for (var i = bs; i < be; i++)
                if (g.Brake[i] > 0.05 && g.Brake[i] < 0.5 * peak && Math.Abs(g.Steer[i]) > lim) m.TrailM++;
            var abs = 0.0;
            for (var i = a; i <= b; i++)
                if (g.Abs[i] > 0.5) abs += Dt(i);
            m.AbsS = Math.Round(abs, 2);
        }
        var coast = 0.0;
        for (var i = a; i <= b; i++)
            if (g.Brake[i] < 0.05 && g.Thr[i] < 0.05) coast += Dt(i);
        m.CoastS = Math.Round(coast, 2);
        for (var i = apex; i <= b; i++)
            if (g.Thr[i] >= 0.10) { m.ThrottleOnM = (int)g.X[i]; break; }
        foreach (var (fs, fe) in Blocks(apex, b + 1, i => g.Thr[i] >= 0.98))
            if (fe - fs >= 25) { m.FullThrottleM = (int)g.X[fs]; break; }
        return m;
    }

    public static int? R5(double? v) => v is null ? null : (int)(Math.Round(v.Value / 5.0) * 5);

    private static JsonObject Pair(JsonNode? you, JsonNode? reference) => new() { ["you"] = you, ["ref"] = reference };

    /// <summary>Compact, sign-proof block for the model: every pair is explicit you/ref, distances rounded to 5 m.</summary>
    public static JsonObject Compare(Corner c, CornerMetrics me, CornerMetrics r)
    {
        var dt = me.TimeS - r.TimeS;
        var phases = new (string Name, double Loss)[]
        {
            ("entry", me.TEntry - r.TEntry), ("mid", me.TMid - r.TMid), ("exit", me.TExit - r.TExit),
        };
        var worst = phases[0];
        foreach (var p in phases)
            if (p.Loss > worst.Loss) worst = p;
        var blk = new JsonObject
        {
            ["c"] = c.Label, ["dir"] = c.Dir, ["type"] = c.Tight, ["loss_s"] = Math.Round(dt, 2),
            ["loss_by_phase_s"] = new JsonObject(phases.Select(p =>
                new KeyValuePair<string, JsonNode?>(p.Name, Math.Round(p.Loss, 2)))),
            ["worst_phase"] = dt > 0.05 ? worst.Name : null,
            ["vmin_kmh"] = Pair(me.VminKmh, r.VminKmh),
            ["gear"] = Pair(me.Gear, r.Gear),
            ["exit_kmh"] = Pair(me.ExitKmh, r.ExitKmh),
            ["rotation_deg_s"] = Pair(me.YawPeakDegS, r.YawPeakDegS),
        };
        if (me.BrakeOnM is not null || r.BrakeOnM is not null)
        {
            blk["brake_start_m_from_lap_start"] = Pair(R5(me.BrakeOnM), R5(r.BrakeOnM));
            if (me.BrakeOnM is not null && r.BrakeOnM is not null)
            {
                var d = R5(me.BrakeOnM - r.BrakeOnM)!.Value;
                blk["brake_point"] = Math.Abs(d) < 5 ? "same as ref"
                    : d > 0 ? $"you braked {d} m LATER than ref" : $"you braked {-d} m EARLIER than ref";
            }
            blk["brake_peak_pct"] = Pair(me.BrakePeakPct, r.BrakePeakPct);
            blk["trail_brake_m"] = Pair(R5(me.TrailM), R5(r.TrailM));
        }
        if (me.ThrottleOnM is not null && r.ThrottleOnM is not null)
        {
            var d = R5(me.ThrottleOnM - r.ThrottleOnM)!.Value;
            if (Math.Abs(d) >= 5)
                blk["throttle"] = d > 0 ? $"you got on throttle {d} m LATER than ref"
                    : $"you got on throttle {-d} m EARLIER than ref";
        }
        if (me.CoastS - r.CoastS > 0.15) blk["coast_s"] = Pair(me.CoastS, r.CoastS);
        if (me.AbsS > 0.3) blk["abs_s"] = Pair(me.AbsS, r.AbsS);
        if (me.OffTrack) blk["off_track"] = true;
        return blk;
    }

    /// <summary>
    /// What changed between two passes of the same corner, in words that cannot be misread: this is how the
    /// engineer tells whether the driver did what he was told. Null when nothing moved.
    /// </summary>
    public static JsonObject? Progress(JsonObject before, JsonObject now)
    {
        var o = new JsonObject();
        if (before.D("loss_s") is { } l0 && now.D("loss_s") is { } l1 && Math.Abs(l1 - l0) >= 0.05)
            o["time"] = FormattableString.Invariant($"{Math.Abs(l1 - l0):0.00} s {(l1 < l0 ? "FASTER" : "SLOWER")} than your previous pass");
        static double? You(JsonObject b, string key) => (b[key] as JsonObject).D("you");
        if (You(before, "brake_start_m_from_lap_start") is { } b0 && You(now, "brake_start_m_from_lap_start") is { } b1
            && Math.Abs(b1 - b0) >= 5)
            o["brake_point"] = $"you braked {Math.Abs(b1 - b0):0} m {(b1 > b0 ? "LATER" : "EARLIER")} than on your previous pass";
        if (You(before, "brake_peak_pct") is { } p0 && You(now, "brake_peak_pct") is { } p1 && Math.Abs(p1 - p0) >= 10)
            o["brake_pressure"] = $"peak brake {p1:0} % now, {p0:0} % on your previous pass";
        if (You(before, "trail_brake_m") is { } t0 && You(now, "trail_brake_m") is { } t1 && Math.Abs(t1 - t0) >= 10)
            o["trail_braking"] = $"{t1:0} m of trail braking now, {t0:0} m on your previous pass";
        if (You(before, "vmin_kmh") is { } v0 && You(now, "vmin_kmh") is { } v1 && Math.Abs(v1 - v0) >= 2)
            o["min_speed"] = $"{Math.Abs(v1 - v0):0} km/h {(v1 > v0 ? "MORE" : "LESS")} minimum speed than on your previous pass";
        if (You(before, "exit_kmh") is { } e0 && You(now, "exit_kmh") is { } e1 && Math.Abs(e1 - e0) >= 2)
            o["exit_speed"] = $"{Math.Abs(e1 - e0):0} km/h {(e1 > e0 ? "MORE" : "LESS")} exit speed than on your previous pass";
        if (before.S("throttle") != now.S("throttle"))
            o["throttle"] = $"now: {now.S("throttle") ?? "same as ref"}; previous pass: {before.S("throttle") ?? "same as ref"}";
        if (before.B("off_track") && !now.B("off_track")) o["track_limits"] = "stayed on track this time; went off on the previous pass";
        return o.Count > 0 ? o : null;
    }

    /// <summary>
    /// One corner pass as one short raw line for the engineer's chat: what differs from the reference, signs
    /// spelled out, and at the end the pointer to the full samples of this pass. It is sent after every corner,
    /// so it stays small: values that match the reference are left out. The engineer decides what to say.
    /// </summary>
    public static string Line(JsonObject b)
    {
        static string Sign(double v, string format = "0.00") => (v >= 0 ? "+" : "") + v.ToString(format, System.Globalization.CultureInfo.InvariantCulture);
        static (double You, double Ref)? Two(JsonObject b, string key) =>
            b[key] is JsonObject p && p.D("you") is { } you && p.D("ref") is { } r ? (you, r) : null;
        static string Short(string s) => s.Replace("you ", "").Replace(" than ref", "").Replace(" than on your previous pass", "")
            .Replace(" than your previous pass", "").Replace(" on your previous pass", " before");
        var parts = new List<string> { $"{b.S("id")} L{b["lap"]}" };
        var time = Sign(b.D("loss_s") ?? 0) + "s";
        if (b["loss_by_phase_s"] is JsonObject ph && Math.Abs(b.D("loss_s") ?? 0) >= 0.05)
            time += $" (in {Sign(ph.D("entry") ?? 0)}, mid {Sign(ph.D("mid") ?? 0)}, out {Sign(ph.D("exit") ?? 0)})";
        parts.Add(time);
        if (b["vs_your_previous_pass"] is JsonObject prev)
        {
            var changes = prev.Where(kv => kv.Key != "throttle").Select(kv => Short(kv.Value!.ToString())).ToList();
            if (prev.S("throttle") is { } tp)
                changes.Add("throttle " + Short(tp).Replace("got on throttle ", "").Replace("now: ", "").Replace("; previous pass:", " vs"));
            if (changes.Count > 0) parts.Add("vs prev pass: " + string.Join("; ", changes));
        }
        var brake = new List<string>();
        if (b.S("brake_point") is { } bp && bp != "same as ref") brake.Add(Short(bp).Replace("braked ", ""));
        if (Two(b, "brake_peak_pct") is { } pk && Math.Abs(pk.You - pk.Ref) >= 5) brake.Add($"peak {pk.You:0}% (ref {pk.Ref:0})");
        if (Two(b, "trail_brake_m") is { } tr && Math.Abs(tr.You - tr.Ref) >= 10) brake.Add($"trail {tr.You:0} m (ref {tr.Ref:0})");
        if (brake.Count > 0) parts.Add("brake " + string.Join(", ", brake));
        if (Two(b, "vmin_kmh") is { } vm) parts.Add(vm.You == vm.Ref ? $"vmin {vm.You:0}" : $"vmin {vm.You:0} (ref {vm.Ref:0})");
        if (Two(b, "exit_kmh") is { } ex && Math.Abs(ex.You - ex.Ref) >= 2) parts.Add($"exit {ex.You:0} (ref {ex.Ref:0})");
        if (Two(b, "gear") is { } gr && gr.You != gr.Ref) parts.Add($"gear {gr.You:0} (ref {gr.Ref:0})");
        if (b.S("throttle") is { } thr) parts.Add(Short(thr).Replace("got on throttle", "throttle"));
        if (Two(b, "rotation_deg_s") is { } rot) parts.Add(Math.Abs(rot.You - rot.Ref) < 3 ? $"rot {rot.You:0} deg/s" : $"rot {rot.You:0} deg/s (ref {rot.Ref:0})");
        if (b.D("max_slip_deg") is { } slip && Math.Abs(slip) >= 3) parts.Add($"slip {Math.Abs(slip).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} deg");
        if (Two(b, "coast_s") is { } co) parts.Add($"coast {co.You}s (ref {co.Ref})".Replace(',', '.'));
        if (Two(b, "abs_s") is { } ab) parts.Add($"ABS {ab.You}s".Replace(',', '.'));
        if (b.B("off_track")) parts.Add("OFF TRACK");
        parts.Add($"slice {b.S("id")}@{b["lap"]}");
        return string.Join(" | ", parts);
    }

    /// <summary>What can honestly be said about a corner from the reference lap alone (guide mode).</summary>
    public static JsonObject GuideLine(Corner c, CornerMetrics r)
    {
        var d = new JsonObject
        {
            ["c"] = c.Label, ["dir"] = c.Dir, ["type"] = c.Tight, ["gear"] = r.Gear,
            ["min_speed_kmh"] = r.VminKmh, ["src"] = "telemetry",
        };
        if (r.BrakeOnM is not null)
        {
            d["brake_m_before_apex"] = R5(Math.Max(r.ApexM - r.BrakeOnM.Value, 0));
            d["brake_peak_pct"] = r.BrakePeakPct;
        }
        else d["no_brake"] = c.Flat ? "flat out" : "lift only";
        if (!string.IsNullOrEmpty(c.Marker)) d["driver_marker"] = c.Marker;
        return d;
    }
}

/// <summary>The handful of array operations the lap maths needs.</summary>
public static class Num
{
    /// <summary>Linear interpolation of (xp, fp) at x; xp ascending, ends clamped.</summary>
    public static double[] Interp(double[] x, double[] xp, double[] fp)
    {
        var y = new double[x.Length];
        var j = 0;
        for (var i = 0; i < x.Length; i++)
        {
            var v = x[i];
            if (v <= xp[0]) { y[i] = fp[0]; continue; }
            if (v >= xp[^1]) { y[i] = fp[^1]; continue; }
            if (xp[j] > v) j = 0;
            while (j + 1 < xp.Length - 1 && xp[j + 1] <= v) j++;
            var span = xp[j + 1] - xp[j];
            y[i] = span <= 0 ? fp[j] : fp[j] + (fp[j + 1] - fp[j]) * (v - xp[j]) / span;
        }
        return y;
    }

    /// <summary>First index whose value is not below v (a ascending).</summary>
    public static int SearchSorted(double[] a, double v)
    {
        var (lo, hi) = (0, a.Length);
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (a[mid] < v) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    /// <summary>Centred moving average over n samples (n odd), zero beyond the ends.</summary>
    public static double[] Smooth(double[] a, int n)
    {
        var (half, y) = (n / 2, new double[a.Length]);
        for (var i = 0; i < a.Length; i++)
        {
            var sum = 0.0;
            for (var k = Math.Max(0, i - half); k <= Math.Min(a.Length - 1, i + half); k++) sum += a[k];
            y[i] = sum / n;
        }
        return y;
    }

    public static int ArgMin(double[] a, int from, int to)
    {
        var best = from;
        for (var i = from + 1; i < to; i++)
            if (a[i] < a[best]) best = i;
        return best - from;
    }

    public static int ArgMax(double[] a, int from, int to)
    {
        var best = from;
        for (var i = from + 1; i < to; i++)
            if (a[i] > a[best]) best = i;
        return best - from;
    }

    public static double Max(double[] a, int from, int to)
    {
        var m = double.NegativeInfinity;
        for (var i = from; i < to; i++) m = Math.Max(m, a[i]);
        return m;
    }

    public static double Min(double[] a, int from, int to)
    {
        var m = double.PositiveInfinity;
        for (var i = from; i < to; i++) m = Math.Min(m, a[i]);
        return m;
    }

    public static double Mean(double[] a, int from, int to)
    {
        var sum = 0.0;
        for (var i = from; i < to; i++) sum += a[i];
        return to > from ? sum / (to - from) : 0;
    }

    /// <summary>x modulo 1, never negative.</summary>
    public static double Mod1(double x) => x - Math.Floor(x);
}
