using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RaceEngineer.Engine.Laps;

/// <summary>
/// Optional Garage 61 API v1 client and CSV telemetry parser (100% official REST API: https://garage61.net/api/v1).
/// Works silently when no GARAGE61_API_KEY is configured, and parses manually exported Garage 61 .csv files offline too.
/// </summary>
public static class Garage61
{
    public const string BaseUrl = "https://garage61.net/api/v1";
    public const string TokensUrl = "https://garage61.net/developer/applications";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly object CatalogSync = new();
    private static JsonObject? _catalog;
    private static DateTime _catalogLoaded;

    public sealed record CheckResult(bool Ok, string Note);

    public sealed record LapMeta(string Id, string Driver, int DriverRating, double LapTime,
        double? TrackTempC, string SessionType, string Date, bool CanViewTelemetry);

    public sealed record SearchResult(List<LapMeta> Laps, string? Error = null, string? Note = null);

    public static bool HasToken => !string.IsNullOrWhiteSpace(Settings.ReadGarage61Key());

    private static HttpRequestMessage Req(string path, string token, string accept = "application/json")
    {
        var r = new HttpRequestMessage(HttpMethod.Get, BaseUrl + path);
        r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        r.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        return r;
    }

    /// <summary>Verify an optional Garage 61 Personal Access Token against /api/v1/me.</summary>
    public static async Task<CheckResult> CheckTokenAsync(string token)
    {
        token = token.Trim();
        if (token == "") return new CheckResult(true, "Not set (optional)");
        try
        {
            using var req = Req("/me", token);
            using var res = await Http.SendAsync(req);
            if (res.IsSuccessStatusCode)
            {
                var doc = JsonNode.Parse(await res.Content.ReadAsStringAsync());
                var name = $"{doc.S("firstName")} {doc.S("lastName")}".Trim();
                return new CheckResult(true, name != "" ? $"Connected as {name}" : "Token works");
            }
            if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new CheckResult(false, "Garage 61 did not accept this token");
            return new CheckResult(false, $"Garage 61 returned {(int)res.StatusCode}");
        }
        catch
        {
            return new CheckResult(true, "Saved (Garage 61 unreachable right now)");
        }
    }

    // ------------------------------------------------------------------ car/track catalog cache
    private static async Task<JsonObject?> GetCatalogAsync(string token)
    {
        var cachePath = Path.Combine(Paths.Tracks, ".g61_catalog.json");
        lock (CatalogSync)
        {
            if (_catalog is not null && (DateTime.UtcNow - _catalogLoaded).TotalHours < 24)
                return _catalog;
        }
        try
        {
            if (File.Exists(cachePath) && (DateTime.UtcNow - File.GetLastWriteTimeUtc(cachePath)).TotalDays < 7)
            {
                var disk = JsonNode.Parse(File.ReadAllText(cachePath)) as JsonObject;
                if (disk?["cars"] is JsonArray && disk["tracks"] is JsonArray)
                {
                    lock (CatalogSync) { _catalog = disk; _catalogLoaded = DateTime.UtcNow; }
                    return disk;
                }
            }
        }
        catch { }

        using var carsReq = Req("/cars", token);
        using var tracksReq = Req("/tracks", token);
        var carsTask = Http.SendAsync(carsReq);
        var tracksTask = Http.SendAsync(tracksReq);
        await Task.WhenAll(carsTask, tracksTask);
        using var carsRes = carsTask.Result;
        using var tracksRes = tracksTask.Result;
        if (!carsRes.IsSuccessStatusCode || !tracksRes.IsSuccessStatusCode) return null;

        var carsNode = JsonNode.Parse(await carsRes.Content.ReadAsStringAsync())?["items"]?.DeepClone();
        var tracksNode = JsonNode.Parse(await tracksRes.Content.ReadAsStringAsync())?["items"]?.DeepClone();
        if (carsNode is not JsonArray || tracksNode is not JsonArray) return null;

        var cat = new JsonObject { ["cars"] = carsNode, ["tracks"] = tracksNode };
        try { File.WriteAllText(cachePath, cat.ToJsonString(Json.Opts), new UTF8Encoding(false)); } catch { }
        lock (CatalogSync) { _catalog = cat; _catalogLoaded = DateTime.UtcNow; }
        return cat;
    }

    private static string Norm(string? s) => Regex.Replace((s ?? "").ToLowerInvariant(), "[^a-z0-9]+", " ").Trim();

    private static long? MatchCar(JsonArray cars, int? iracingCarId, string carName)
    {
        if (iracingCarId is { } cid and > 0)
        {
            var pid = cid.ToString(CultureInfo.InvariantCulture);
            foreach (var c in cars)
                if (string.Equals(c.S("platform"), "iracing", StringComparison.OrdinalIgnoreCase) && c.S("platform_id") == pid)
                    return (long?)c.D("id");
        }
        var target = Norm(carName);
        if (target == "") return null;
        JsonNode? best = null;
        var bestScore = 0;
        var tokens = target.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var c in cars)
        {
            if (!string.Equals(c.S("platform"), "iracing", StringComparison.OrdinalIgnoreCase)) continue;
            var n = Norm(c.S("name"));
            if (n == target) return (long?)c.D("id");
            var score = tokens.Count(t => n.Contains(t, StringComparison.Ordinal));
            if (score > bestScore) { bestScore = score; best = c; }
        }
        return bestScore >= Math.Max(1, tokens.Length - 1) ? (long?)best.D("id") : null;
    }

    private static long? MatchTrack(JsonArray tracks, int? iracingTrackId, string trackName, string trackConfig)
    {
        if (iracingTrackId is { } tid and > 0)
        {
            var pid = tid.ToString(CultureInfo.InvariantCulture);
            foreach (var t in tracks)
                if (string.Equals(t.S("platform"), "iracing", StringComparison.OrdinalIgnoreCase) && t.S("platform_id") == pid)
                    return (long?)t.D("id");
        }
        var full = Norm($"{trackName} {trackConfig}");
        var baseName = Norm(trackName);
        if (baseName == "") return null;
        JsonNode? best = null;
        var bestScore = 0;
        var tokens = full.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var t in tracks)
        {
            if (!string.Equals(t.S("platform"), "iracing", StringComparison.OrdinalIgnoreCase)) continue;
            var n = Norm($"{t.S("name")} {t.S("variant")}");
            if (n == full || Norm(t.S("name")) == baseName && string.IsNullOrWhiteSpace(trackConfig))
                return (long?)t.D("id");
            var score = tokens.Count(tok => n.Contains(tok, StringComparison.Ordinal));
            if (score > bestScore) { bestScore = score; best = t; }
        }
        return bestScore >= Math.Max(1, tokens.Length - 1) ? (long?)best.D("id") : null;
    }

    // ------------------------------------------------------------------ search & download
    /// <summary>Search Garage 61 laps visible to this user's token for the current iRacing car &amp; track.</summary>
    public static async Task<SearchResult> SearchLapsAsync(int? carId, string carName, int? trackId, string trackName,
        string trackConfig, int limit = 10)
    {
        var token = Settings.ReadGarage61Key();
        if (string.IsNullOrWhiteSpace(token))
            return new SearchResult(new(), Note: "Garage 61 token not configured (optional)");

        try
        {
            var cat = await GetCatalogAsync(token);
            if (cat is null) return new SearchResult(new(), Error: "could not load Garage 61 car/track catalog (check token)");
            var g61Car = MatchCar(cat["cars"]!.AsArray(), carId, carName);
            var g61Track = MatchTrack(cat["tracks"]!.AsArray(), trackId, trackName, trackConfig);
            if (g61Car is null || g61Track is null)
                return new SearchResult(new(), Error: $"could not match {(g61Car is null ? carName : trackName)} in Garage 61 catalog");

            // Avoid seeTelemetry=true query param (Garage 61 restricts that filter to Pro plans); filter client-side instead
            var url = $"/laps?cars={g61Car}&tracks={g61Track}&lapTypes=1&group=driver&limit=50";
            using var req = Req(url, token);
            using var res = await Http.SendAsync(req);
            if (res.StatusCode == (HttpStatusCode)429)
                return new SearchResult(new(), Error: "Garage 61 rate limit reached; try again shortly");
            if (!res.IsSuccessStatusCode)
                return new SearchResult(new(), Error: $"Garage 61 /laps returned {(int)res.StatusCode}");

            var items = JsonNode.Parse(await res.Content.ReadAsStringAsync())?["items"] as JsonArray;
            if (items is null || items.Count == 0)
                return new SearchResult(new(), Note: "no Garage 61 laps visible for this car/track under your account or teams");

            var list = new List<LapMeta>();
            foreach (var it in items)
            {
                if (it is null || !it.B("clean") || it.B("incomplete") || it.B("offtrack") || it.B("pitlane")) continue;
                var lt = it.D("lapTime") ?? 0;
                if (lt <= 15) continue;
                var id = it.S("id") ?? "";
                if (id == "") continue;
                var drv = it["driver"] is JsonObject dObj
                    ? $"{dObj.S("firstName")} {dObj.S("lastName")}".Trim()
                    : "Garage 61 driver";
                if (drv == "") drv = "Garage 61 driver";
                var rating = (int)(it.D("driverRating") ?? 0);
                var tt = it.D("trackTemp") is { } ttv ? Math.Round(ttv, 1) : (double?)null;
                var st = (int)(it.D("sessionType") ?? 0) switch { 1 => "Practice", 2 => "Qualify", 3 => "Race", _ => "Session" };
                var dt = it.S("startTime") is { Length: >= 10 } s ? s[..10] : "";
                var canView = it.B("canViewTelemetry");
                list.Add(new LapMeta(id, drv, rating, Math.Round(lt, 3), tt, st, dt, canView));
            }
            var ordered = list.OrderByDescending(l => l.CanViewTelemetry).ThenBy(l => l.LapTime).Take(limit).ToList();
            return new SearchResult(ordered);
        }
        catch (Exception e)
        {
            return new SearchResult(new(), Error: "Garage 61 search failed: " + e.Message);
        }
    }

    /// <summary>Download raw CSV telemetry for a Garage 61 lap ID.</summary>
    public static async Task<(string? Csv, string? Error)> DownloadLapCsvAsync(string lapId)
    {
        var token = Settings.ReadGarage61Key();
        if (string.IsNullOrWhiteSpace(token)) return (null, "Garage 61 token not configured");
        try
        {
            using var req = Req($"/laps/{Uri.EscapeDataString(lapId)}/csv", token, "text/csv");
            using var res = await Http.SendAsync(req);
            if (res.StatusCode == (HttpStatusCode)429) return (null, "Garage 61 rate limit reached; try again shortly");
            if (res.StatusCode == HttpStatusCode.Forbidden) return (null, "telemetry for this lap is private on Garage 61");
            if (!res.IsSuccessStatusCode) return (null, $"Garage 61 CSV download returned {(int)res.StatusCode}");
            var csv = await res.Content.ReadAsStringAsync();
            return string.IsNullOrWhiteSpace(csv) ? (null, "Garage 61 returned an empty CSV") : (csv, null);
        }
        catch (Exception e)
        {
            return (null, "Garage 61 download failed: " + e.Message);
        }
    }

    // ------------------------------------------------------------------ CSV -> Telemetry.Channels rows
    /// <summary>
    /// Parse a Garage 61 CSV lap (from the API or exported from garage61.net) into standard 10-channel telemetry rows
    /// ready for Analysis.Resample(). Self-adapts to 0..1 vs 0..100 percentages, rad vs deg steer, and missing time column.
    /// </summary>
    public static (double LapTime, List<double[]> Rows)? ParseCsv(string csvText, double lengthM, double? knownLapTime = null)
    {
        if (string.IsNullOrWhiteSpace(csvText) || lengthM <= 100) return null;
        using var reader = new StringReader(csvText.TrimStart('\uFEFF'));
        var headerLine = reader.ReadLine();
        if (headerLine is null) return null;

        var sep = headerLine.Contains(';') && !headerLine.Contains(',') ? ';' : ',';
        var cols = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var headerParts = headerLine.Split(sep);
        for (var i = 0; i < headerParts.Length; i++)
        {
            var key = headerParts[i].Trim().Trim('"');
            if (key != "" && !cols.ContainsKey(key)) cols[key] = i;
        }

        int Col(params string[] names)
        {
            foreach (var n in names) if (cols.TryGetValue(n, out var idx)) return idx;
            return -1;
        }

        var iDist = Col("LapDist");
        var iPct = Col("LapDistPct");
        var iTime = Col("LapCurrentLapTime", "SessionTime", "Time", "LapTime");
        var iSpeed = Col("Speed");
        var iBrake = Col("Brake");
        var iThr = Col("Throttle");
        var iSteer = Col("SteeringWheelAngle", "Steer");
        var iGear = Col("Gear");
        var iYawRate = Col("YawRate");
        var iYaw = Col("Yaw");
        var iAbs = Col("BrakeABSactive", "ABS", "AbsActive");
        var iPosType = Col("PositionType");
        var iSurf = Col("PlayerTrackSurface");

        if ((iDist < 0 && iPct < 0) || iSpeed < 0) return null;

        var raw = new List<double[]>();
        var yaws = new List<double>();
        double maxPct = 0, maxBrake = 0, maxThr = 0, maxAbsSteer = 0;
        var hasTime = false;
        double firstTime = double.NaN, prevTime = double.NaN;

        static double Val(string[] parts, int idx, double def = 0)
        {
            if (idx < 0 || idx >= parts.Length) return def;
            var s = parts[idx].Trim().Trim('"');
            if (s.Equals("true", StringComparison.OrdinalIgnoreCase)) return 1;
            if (s.Equals("false", StringComparison.OrdinalIgnoreCase)) return 0;
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : def;
        }

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var p = line.Split(sep);
            if (p.Length < 3) continue;

            var dist = iDist >= 0 ? Val(p, iDist) : Val(p, iPct);
            if (iDist < 0) maxPct = Math.Max(maxPct, dist);
            var t = iTime >= 0 ? Val(p, iTime, double.NaN) : double.NaN;
            if (double.IsFinite(t))
            {
                if (double.IsNaN(firstTime)) firstTime = t;
                if (double.IsFinite(prevTime) && t > prevTime) hasTime = true;
                prevTime = t;
            }
            var spd = Val(p, iSpeed);
            var brk = Val(p, iBrake);
            var thr = Val(p, iThr);
            var str = Val(p, iSteer);
            var gear = Val(p, iGear);
            var yr = iYawRate >= 0 ? Val(p, iYawRate) : 0;
            var abs = Val(p, iAbs);
            var surf = (double)Analysis.OnTrack;
            if (iPosType >= 0)
            {
                var pt = (int)Math.Round(Val(p, iPosType, 3));
                surf = pt switch { 3 => Analysis.OnTrack, 4 => 1.0, 1 or 2 => 2.0, _ => Analysis.OnTrack };
            }
            else if (iSurf >= 0) surf = Val(p, iSurf, Analysis.OnTrack);

            maxBrake = Math.Max(maxBrake, brk);
            maxThr = Math.Max(maxThr, thr);
            maxAbsSteer = Math.Max(maxAbsSteer, Math.Abs(str));
            raw.Add(new[] { dist, t, spd, brk, thr, str, gear, yr, abs, surf });
            if (iYawRate < 0 && iYaw >= 0) yaws.Add(Val(p, iYaw));
        }

        if (raw.Count < 100) return null;

        const int ColDist = 0, ColTime = 1, ColSpeed = 2, ColBrake = 3, ColThr = 4, ColSteer = 5, ColYaw = 7;

        // Normalize units
        var distScale = iDist >= 0 ? 1.0 : (maxPct > 1.5 ? lengthM / 100.0 : lengthM);
        var brkScale = maxBrake > 1.5 ? 0.01 : 1.0;
        var thrScale = maxThr > 1.5 ? 0.01 : 1.0;
        var steerScale = maxAbsSteer > 15.0 ? Math.PI / 180.0 : 1.0;
        for (var i = 0; i < raw.Count; i++)
        {
            raw[i][ColDist] *= distScale;
            raw[i][ColBrake] = Math.Clamp(raw[i][ColBrake] * brkScale, 0, 1);
            raw[i][ColThr] = Math.Clamp(raw[i][ColThr] * thrScale, 0, 1);
            raw[i][ColSteer] *= steerScale;
        }

        // Synthesize monotonic elapsed time from distance & speed if the CSV omitted a time column
        if (!hasTime)
        {
            raw[0][ColTime] = 0;
            for (var i = 1; i < raw.Count; i++)
            {
                var dd = raw[i][ColDist] - raw[i - 1][ColDist];
                if (dd < 0) dd = 0;
                var v = Math.Max(0.5 * (raw[i][ColSpeed] + raw[i - 1][ColSpeed]), 1.0);
                raw[i][ColTime] = raw[i - 1][ColTime] + dd / v;
            }
            var total = raw[^1][ColTime];
            if (knownLapTime is { } kt and > 10 && total > 5)
            {
                var k = kt / total;
                for (var i = 0; i < raw.Count; i++) raw[i][ColTime] *= k;
            }
        }
        else
        {
            var t0 = double.IsFinite(raw[0][ColTime]) ? raw[0][ColTime] : firstTime;
            for (var i = 0; i < raw.Count; i++)
                raw[i][ColTime] = double.IsFinite(raw[i][ColTime]) ? raw[i][ColTime] - t0
                    : (i > 0 ? raw[i - 1][ColTime] : 0);
        }

        // Derive YawRate from Yaw if YawRate wasn't exported directly
        if (iYawRate < 0 && yaws.Count == raw.Count)
        {
            for (var i = 1; i < raw.Count; i++)
            {
                var dt = raw[i][ColTime] - raw[i - 1][ColTime];
                if (dt <= 1e-4) continue;
                var dy = yaws[i] - yaws[i - 1];
                while (dy > Math.PI) dy -= 2 * Math.PI;
                while (dy < -Math.PI) dy += 2 * Math.PI;
                raw[i][ColYaw] = dy / dt;
            }
            if (raw.Count > 1) raw[0][ColYaw] = raw[1][ColYaw];
        }

        var lapTime = knownLapTime is { } klt and > 10 ? klt : raw[^1][ColTime] - raw[0][ColTime];
        if (lapTime <= 10) return null;
        return (Math.Round(lapTime, 3), raw);
    }
}
