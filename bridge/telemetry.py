"""Live iRacing telemetry: 60 Hz reader thread, lap recorder, corner events, fuel maths, gates, pit commands.

Only the official SDK is used: the shared-memory file (read) and broadcast messages (pit commands).
Nothing here touches steering, pedals, FFB or the sim process.
"""
import json
import math
import re
import threading
import time
from collections import deque

import irsdk
import numpy as np

from . import analysis as an
from pathlib import Path

from .config import TRACKS, documents, log

IBT_DIR = documents() / "iRacing" / "telemetry"

CH = ["LapDist", "SessionTime", "Speed", "Brake", "Throttle", "SteeringWheelAngle", "Gear", "YawRate",
      "BrakeABSactive", "PlayerTrackSurface"]
YELLOW = irsdk.Flags.yellow | irsdk.Flags.yellow_waving | irsdk.Flags.caution | irsdk.Flags.caution_waving


def _slug(s: str) -> str:
    return re.sub(r"[^a-z0-9]+", "-", str(s).lower()).strip("-")


class Telemetry:
    def __init__(self, on_corner=None, on_lap=None, on_session=None):
        self.ir = irsdk.IRSDK()
        self.on_corner, self.on_lap, self.on_session = on_corner, on_lap, on_session
        self.connected = False
        self.snap: dict = {}              # latest light-weight state, replaced atomically every tick
        self.key = None                   # "<car>_<track>" of the current session
        self.track_name = self.car_name = ""
        self.length_m = 0.0
        self.tank_l = 0.0
        self.corners: list[dict] = []     # corner map (persisted in tracks/<key>.json)
        self.ref = None                   # reference lap on the 1 m grid
        self.ref_time = None
        self.ref_metrics: dict = {}       # corner id -> metrics of the reference lap
        self.last_blocks: dict = {}       # corner id -> last comparison block
        self.history: list[dict] = []     # recent corner blocks, newest last
        self.laps: list[dict] = []        # completed laps of this session
        self.fuel_used: list[float] = []
        self._buf: list[tuple] = []
        self._lap_fuel0 = None
        self._lap_valid = True
        self._next_corner = 0
        self._prev_pct = None
        self._stop = False
        self._thread = None
        self._trace: deque = deque(maxlen=900)   # 45 s at 20 Hz: (t, my pct, my speed, all pcts, all surfaces, me)
        self._inc_pend, self._inc_last = [], None
        self.incidents: list[dict] = []          # frozen reports of the last incidents
        self.on_finish = None
        self._finished, self._fin_seen = False, None
        self._rv: dict = {}               # per-car lap timing state
        self.rival = None                 # fastest clean same-class lap seen: driver, lap, when, T (s at each m)

    # ------------------------------------------------------------------ lifecycle
    def start(self):
        self._thread = threading.Thread(target=self._run, name="telemetry", daemon=True)
        self._thread.start()

    def stop(self):
        self._stop = True

    def _run(self):
        while not self._stop:
            try:
                if not (self.ir.is_initialized and self.ir.is_connected):
                    if self.connected:
                        log.info("iRacing disconnected")
                        self.connected = False
                        self.snap = {}
                        self.ir.shutdown()
                    if not self.ir.startup():
                        time.sleep(2.0)
                        continue
                    self.connected = True
                    self.key = None
                    log.info("iRacing connected")
                self._tick()
            except Exception:
                log.exception("telemetry tick failed")
                time.sleep(1.0)
            time.sleep(1 / 60)

    # ------------------------------------------------------------------ session
    def _load_session(self):
        ir = self.ir
        wk, di = ir["WeekendInfo"], ir["DriverInfo"]
        if not wk or not di:
            return
        me = next((d for d in di["Drivers"] if d["CarIdx"] == di["DriverCarIdx"]), None)
        if me is None:
            return
        key = _slug(me.get("CarPath", "car")) + "_" + _slug(wk.get("TrackName", "track"))
        if key == self.key:
            return
        self.key = key
        self.track_name = wk.get("TrackDisplayName", "") + " " + (wk.get("TrackConfigName") or "")
        self.car_name = me.get("CarScreenName", "")
        self.driver = me.get("UserName", "")
        self.length_m = float(str(wk.get("TrackLength", "0 km")).split()[0]) * 1000
        self.tank_l = float(di.get("DriverCarFuelMaxLtr", 0)) * float(di.get("DriverCarMaxFuelPct", 1))
        self.corners, self.ref, self.ref_time, self.ref_metrics = [], None, None, {}
        self.last_blocks, self.history, self.laps, self.fuel_used = {}, [], [], []
        self._buf, self._next_corner = [], 0
        mp, rf = TRACKS / (key + ".json"), TRACKS / (key + ".ref.npz")
        if mp.exists():
            try:
                self.corners = json.loads(mp.read_text(encoding="utf-8"))["corners"]
            except Exception:
                log.exception("bad corner map %s", mp)
        if rf.exists() and self.corners:
            try:
                z = np.load(rf)
                self.ref = {k: z[k] for k in z.files if k not in ("lap_time", "x0")}
                self.ref["x0"] = int(z["x0"])
                self.ref_time = float(z["lap_time"])
                self._ref_metrics()
            except Exception:
                log.exception("bad reference lap %s", rf)
        self._rv, self.rival = {}, None
        rp = TRACKS / (key + ".rival.npz")
        if rp.exists():
            try:
                z = np.load(rp)
                self.rival = {"driver": str(z["driver"]), "lap": float(z["lap"]), "when": str(z["when"]),
                              "T": z["T"]}
            except Exception:
                log.exception("bad rival lap %s", rp)
        log.info("session: %s | %s | %.0f m | corners=%d | ref=%s | rival=%s", self.car_name,
                 self.track_name.strip(), self.length_m, len(self.corners), self.ref_time,
                 self.rival and "%.3f %s" % (self.rival["lap"], self.rival["driver"]))
        if self.ref is None:
            threading.Thread(target=self._seed_from_ibt, daemon=True, name="seed", args=(
                key, "%s_%s" % (me.get("CarPath", ""), wk.get("TrackName", "")))).start()
        if self.on_session:
            self.on_session()

    def _seed_from_ibt(self, key, prefix):
        """No reference yet: take the best clean lap from the newest recorded .ibt of this car and track."""
        try:
            files = sorted(IBT_DIR.glob(prefix + "*.ibt"), key=lambda f: f.stat().st_mtime, reverse=True)[:4]
            best = None
            for f in files:
                try:
                    ibt = irsdk.IBT()
                    ibt.open(str(f))
                    cols = [ibt.get_all(c) for c in CH]
                    pit = ibt.get_all("OnPitRoad")
                    ibt.close()
                    if any(c is None for c in cols) or pit is None or len(cols[0]) < 600:
                        continue
                    raw = np.array(cols, dtype=float).T
                    pit = np.array(pit, dtype=bool)
                except Exception as e:
                    log.info("seed: cannot read %s: %s", f.name, e)
                    continue
                d = raw[:, 0]
                wraps = np.where(np.diff(d) < -0.5 * self.length_m)[0] + 1
                for a, b in zip(wraps[:-1], wraps[1:]):
                    seg = raw[a:b]
                    if len(seg) < 600 or seg[0, 0] > 60 or seg[-1, 0] < self.length_m - 60:
                        continue
                    if (seg[:, an.IDX["surf"]] != an.ON_TRACK).any() or pit[a:b].any():
                        continue
                    t = float(seg[-1, 1] - seg[0, 1]) + 1 / 60
                    if best is None or t < best[0]:
                        best = (t, seg, f.name)
                if best:
                    break
            if best and self.key == key and self.ref is None:
                g = an.resample(best[1], self.length_m)
                if g is not None:
                    self._adopt_ref(g, best[0])
                    log.info("reference seeded from %s: %.3f, %d corners", best[2], best[0], len(self.corners))
                    if self.on_session:
                        self.on_session()
            elif not best:
                log.info("seed: no clean recorded lap for %s", prefix)
        except Exception:
            log.exception("seed from ibt failed")

    def _adopt_ref(self, g, lap_time):
        if not self.corners:
            self.corners = an.find_corners(g)
            self.save_map()
            log.info("corner map built: %d corners", len(self.corners))
        self.ref, self.ref_time = g, lap_time
        self._ref_metrics()
        np.savez_compressed(TRACKS / (self.key + ".ref.npz"), lap_time=lap_time, **{k: v for k, v in g.items()})

    # ------------------------------------------------------------------ rivals (speed/position only)
    def _rivals(self, now):
        ir = self.ir
        pcts, surf, pit, cls, me = (ir["CarIdxLapDistPct"], ir["CarIdxTrackSurface"], ir["CarIdxOnPitRoad"],
                                    ir["CarIdxClass"], ir["PlayerCarIdx"])
        if not pcts or not cls or me is None:
            return
        for k, p in enumerate(pcts):
            if k == me or p < 0 or cls[k] != cls[me]:
                self._rv.pop(k, None)
                continue
            bad = surf[k] != 3 or bool(pit[k])
            st = self._rv.get(k)
            if st is None:
                self._rv[k] = {"p": p, "t": now, "pts": None, "valid": False}
                continue
            lp, lt = st["p"], st["t"]
            if now <= lt:
                if now < lt - 1:
                    self._rv.pop(k, None)
                continue
            if lp - 0.02 < p <= lp:                          # network position stalled / stepped back a bit
                if bad:
                    st["valid"] = False
                continue
            if p < lp - 0.5:                                 # crossed start/finish
                tc = lt + (1 - lp) / ((1 - lp) + p) * (now - lt)
                pts = st["pts"]
                if pts and st["valid"] and not bad and len(pts) > 40:
                    pts.append((1.0, tc))
                    a = np.array(pts)
                    lap = tc - a[0, 1]
                    if lap > 20 and np.diff(a[:, 0]).max() < 0.06:
                        self._rival_lap(k, lap, a)
                st["pts"], st["valid"] = [(0.0, tc)], not bad
            elif p < lp:                                     # teleport (reset to pits, replay jump)
                st["pts"], st["valid"] = None, False
            if bad:
                st["valid"] = False
            if st["pts"] is not None:
                st["pts"].append((p, now))
            st["p"], st["t"] = p, now

    def _driver(self, k):
        try:
            return next(d for d in self.ir["DriverInfo"]["Drivers"] if d["CarIdx"] == k)
        except Exception:
            return {}

    def _rival_lap(self, k, lap, a):
        if self.rival is not None and lap >= self.rival["lap"] - 0.001:
            return
        if self.ref_time and lap < 0.85 * self.ref_time:     # not a real lap (cut, tow, glitch)
            return
        x = np.arange(0, int(self.length_m) + 1, 1.0)
        T = np.interp(x / self.length_m, a[:, 0], a[:, 1] - a[0, 1])
        self.rival = {"driver": self._driver(k).get("UserName", "car %d" % k), "lap": float(lap),
                      "when": time.strftime("%Y-%m-%d %H:%M"), "T": T}
        np.savez_compressed(TRACKS / (self.key + ".rival.npz"), **self.rival)
        log.info("RIVAL new reference lap %.3f by %s", lap, self.rival["driver"])

    def rival_corner(self, c, g=None):
        """Fastest same-class rival lap through corner c; with my grid lap g also where each starts slowing."""
        rv = self.rival
        if rv is None:
            return None
        T, n = rv["T"], len(rv["T"])
        a, b = int(min(max(c["seg_start"], 15), n - 16)), int(min(max(c["seg_end"], 15), n - 16))
        lo = int(min(max(c.get("brake_lo", c["seg_start"]), 15), n - 16))
        if b <= a:
            return None
        i = np.arange(min(lo, a), b + 1)
        v = 30.0 / np.maximum(T[i + 15] - T[i - 15], 1e-3) * 3.6
        apex = int(min(max(c["apex"], i[0]), i[-1]))
        out = {"driver": rv["driver"], "rival_lap_s": round(rv["lap"], 3), "rival_set": rv["when"],
               "rival_time_in_corner_s": round(float(T[b] - T[a]), 2),
               "rival_vmin_kmh": int(round(v[a - i[0]:].min())),
               "rival_entry_kmh": int(round(v[a - i[0]])), "rival_exit_kmh": int(round(v[-1])),
               "note": "rival = position/speed only, no pedal data"}
        slow_r = int(i[0] + np.argmax(v[:apex - i[0] + 1]))
        if g is not None and g["x0"] <= i[0] and g["x"][-1] >= apex:
            mine = g["speed"][i[0] - g["x0"]:apex - g["x0"] + 1]
            d = an._r5(slow_r - (i[0] + int(np.argmax(mine))))
            out["starts_slowing"] = ("same point" if abs(d) < 5 else "rival slows %d m LATER than you" % d
                                     if d > 0 else "rival slows %d m EARLIER than you" % -d)
        return out

    def standings(self):
        """Same-class cars: position, driver, best/last lap, gap. For Radio's `rivals` tool."""
        ir = self.ir
        try:
            me, cls, pos = ir["PlayerCarIdx"], ir["CarIdxClass"], ir["CarIdxClassPosition"]
            best, last, f2, pit, laps = (ir["CarIdxBestLapTime"], ir["CarIdxLastLapTime"], ir["CarIdxF2Time"],
                                         ir["CarIdxOnPitRoad"], ir["CarIdxLapCompleted"])
            rows = []
            for d in ir["DriverInfo"]["Drivers"]:
                k = d["CarIdx"]
                if d.get("CarIsPaceCar") or d.get("IsSpectator") or cls[k] != cls[me]:
                    continue
                r = {"pos": pos[k], "driver": d.get("UserName", ""), "car_no": d.get("CarNumber", ""),
                     "irating": d.get("IRating"), "license": d.get("LicString"), "laps": laps[k]}
                if best[k] > 0:
                    r["best_lap_s"] = round(best[k], 3)
                if last[k] > 0:
                    r["last_lap_s"] = round(last[k], 3)
                if pos[k] > 0 and pos[me] > 0 and k != me:
                    r["gap_to_driver_s"] = round(f2[k] - f2[me], 1)
                if pit[k]:
                    r["in_pits"] = True
                if k == me:
                    r["is_driver"] = True
                rows.append(r)
            rows.sort(key=lambda r: (r["pos"] <= 0, r["pos"], r.get("best_lap_s", 9999)))
            return rows
        except Exception as e:
            return [{"error": "no standings: %s" % e}]

    # ------------------------------------------------------------------ incidents: who was where, how fast
    def _trace_tick(self, s):
        """20 Hz: 45 s of every car's track position, so a crash can be reconstructed afterwards."""
        ir = self.ir
        pcts, surf, me = ir["CarIdxLapDistPct"], ir["CarIdxTrackSurface"], ir["PlayerCarIdx"]
        if not pcts or me is None or s["t"] is None:
            return
        t, inc = s["t"], s["incidents"] or 0
        if self._trace and t < self._trace[-1][0]:           # new session / replay rewind
            self._trace.clear()
            self._inc_pend, self._inc_last = [], None
        self._trace.append((t, s["pct"] or 0.0, s["speed"], pcts, surf, me))
        if self._inc_last is not None and inc > self._inc_last and s["on_track"]:
            self._inc_pend.append((t, inc - self._inc_last, s["lap"], round(s["dist"] or 0)))
        self._inc_last = inc
        while self._inc_pend and t >= self._inc_pend[0][0] + 4:   # wait for the aftermath, then freeze it
            t0, pts, lap, dist = self._inc_pend.pop(0)
            rep = self.incident_report(t0)
            if rep:
                rep.update(incident_points="%dx" % pts, lap=lap, wall=time.time())
                self.incidents.append(rep)
                del self.incidents[:-6]
                log.info("incident %dx lap %s at %s: near %s", pts, lap, rep["where"],
                         ", ".join(c["car"] for c in rep["cars_nearby"]) or "nobody")

    def incident_report(self, t0=None):
        tr = list(self._trace)
        if t0 is None:
            t0 = tr[-1][0] - 4 if tr else 0
        tr = [r for r in tr if t0 - 8 <= r[0] <= t0 + 4]
        if len(tr) < 20:
            return None
        L, me = self.length_m, tr[-1][5]
        T = np.array([r[0] for r in tr])
        P = np.array([r[3] for r in tr], dtype=float)
        S = np.array([r[4] for r in tr])
        mp = np.array([r[1] for r in tr])
        rel = ((P - mp[:, None] + 0.5) % 1.0 - 0.5) * L
        rel[P < 0] = np.nan
        at = lambda dt: int(np.argmin(np.abs(T - (t0 + dt))))

        def kmh(col, i):
            j = int(np.argmin(np.abs(T - (T[i] - 1.0))))
            dt = T[i] - T[j]
            if dt < 0.4 or col[i] < 0 or col[j] < 0:
                return None
            return int(round(((col[i] - col[j] + 0.5) % 1.0 - 0.5) * L / dt * 3.6))

        steps = [d for d in (-6, -4, -3, -2, -1.5, -1, -0.5, 0, 0.5, 1, 2, 3) if T[0] <= t0 + d <= T[-1]]
        a, b = at(-3), at(1.5)
        near = np.nanmin(np.abs(rel[a:b + 1]), axis=0) if b > a else np.full(P.shape[1], np.nan)
        near[me] = np.nan
        order = [int(k) for k in np.argsort(near) if not np.isnan(near[k]) and near[k] < 35][:5]
        dist0 = mp[at(0)] * L
        c = self.corner_at(dist0)
        cars = []
        for k in order:
            d = self._driver(k)
            cars.append({"car": "#%s %s" % (d.get("CarNumber", k), d.get("UserName", "")),
                         "closest_m": int(round(near[k])),
                         "trace": [{"t": s_, "rel_m": int(round(rel[at(s_), k])), "kmh": kmh(P[:, k], at(s_)),
                                    **({"off_track": True} if S[at(s_), k] != 3 else {})}
                                   for s_ in steps if not np.isnan(rel[at(s_), k])]})
        return {"where": (c["id"] + " " + c.get("name", "")).strip() if c else "%d m into the lap" % dist0,
                "driver": [{"t": s_, "kmh": int(round((tr[at(s_)][2] or 0) * 3.6)),
                         **({"off_track": True} if S[at(s_), me] != 3 else {})} for s_ in steps],
                "cars_nearby": cars,
                "legend": "t = seconds relative to the incident (0 = incident counted). rel_m = along-track "
                          "distance to the driver: + ahead of him, - behind. Position only: no lateral data, no "
                          "contact flag, speeds +-5 km/h. A car far faster than the cars around it into a "
                          "braking zone missed its braking; rel_m shrinking to ~0 from behind = it ran into "
                          "the car ahead."}

    # ------------------------------------------------------------------ everything the SDK exposes
    SECTIONS = ["WeekendInfo", "SessionInfo", "DriverInfo", "CarSetup", "SplitTimeInfo", "QualifyResultsInfo",
                "RadioInfo", "CameraInfo"]

    def var_search(self, text=""):
        """Live variable names (with unit and description) whose name or description contains text."""
        if not self.connected:
            return "sim not connected"
        words = [w for w in re.split(r"[\s,]+", (text or "").lower()) if w]
        out = []
        for h in self.ir._var_headers:
            if not words or any(w in h.name.lower() or w in h.desc.lower() for w in words):
                out.append("%s%s [%s] %s" % (h.name, "[%d]" % h.count if h.count > 1 else "", h.unit, h.desc))
        if len(out) > 150:                                   # the full list is ~330 names: names only
            return "%d variables (search with a word for units and descriptions): %s" % (
                len(out), " ".join(o.split(" ")[0] for o in out))
        return ("%d variables\n%s" % (len(out), "\n".join(out)))[:9000]

    def var_read(self, names):
        """Current values of any live variables. Per-car arrays are keyed by car number and driver."""
        if not self.connected:
            return {"error": "sim not connected"}
        ir = self.ir
        known = set(ir.var_headers_names or [])
        try:
            cars = {d["CarIdx"]: "#%s %s" % (d.get("CarNumber", "?"), d.get("UserName", ""))
                    for d in ir["DriverInfo"]["Drivers"] if not d.get("IsSpectator")}
        except Exception:
            cars = {}
        rnd = lambda v: round(v, 4) if isinstance(v, float) else v
        out = {}
        for n in names[:60]:
            if n not in known:
                low = n.lower()
                near = [k for k in known if low in k.lower() or k.lower() in low][:8]
                out[n] = "unknown variable" + ("; similar: " + ", ".join(near) if near else "")
                continue
            v = ir[n]
            if isinstance(v, list):
                v = ({cars[i]: rnd(x) for i, x in enumerate(v) if i in cars} if n.startswith("CarIdx") and cars
                     else [rnd(x) for x in v])
            out[n] = rnd(v)
        return out

    def info(self, section="", path=""):
        """Any part of the session YAML (weekend, sessions and results, drivers, car setup, sectors...)."""
        if not self.connected:
            return "sim not connected"
        if section not in self.SECTIONS:
            return "sections: " + ", ".join(self.SECTIONS)
        v = self.ir[section]
        for p in [p for p in re.split(r"[./]", path or "") if p]:
            try:
                v = v[int(p)] if isinstance(v, list) else v[p]
            except Exception:
                keys = list(v.keys()) if isinstance(v, dict) else "list of %d" % len(v) if isinstance(v, list) else v
                return "no %r here; available: %s" % (p, keys)
        txt = json.dumps(v, ensure_ascii=False, default=str)
        if len(txt) > 9000:
            hint = (list(v.keys()) if isinstance(v, dict) else "list of %d items, add an index to the path" % len(v))
            return txt[:9000] + " ...TRUNCATED; narrow with path. Here: %s" % hint
        return txt

    def _ref_metrics(self):
        self.ref_metrics = {}
        for c in self.corners:
            m = an.corner_metrics(self.ref, c)
            if m:
                self.ref_metrics[c["id"]] = m

    def save_map(self):
        if self.key:
            (TRACKS / (self.key + ".json")).write_text(json.dumps(
                {"track": self.track_name.strip(), "car": self.car_name, "length_m": round(self.length_m),
                 "note": "Auto-detected from telemetry. 'name' and 'marker' may be edited; geometry is rebuilt "
                         "only if this file is deleted.",
                 "corners": self.corners}, ensure_ascii=False, indent=1), encoding="utf-8")

    def reload_map(self):
        """Pick up names/markers Claude wrote into the map file, keeping geometry."""
        try:
            disk = {c["id"]: c for c in json.loads(
                (TRACKS / (self.key + ".json")).read_text(encoding="utf-8"))["corners"]}
            for c in self.corners:
                for k in ("name", "marker"):
                    if k in disk.get(c["id"], {}):
                        c[k] = disk[c["id"]][k]
        except Exception:
            pass

    # ------------------------------------------------------------------ tick
    def _tick(self):
        ir = self.ir
        ir.freeze_var_buffer_latest()
        if self.key is None or ir["SessionTick"] is not None and ir["SessionTick"] % 600 == 0:
            self._load_session()
        if self.key is None:
            return
        on_track = bool(ir["IsOnTrack"])
        pct = ir["LapDistPct"]
        speed = ir["Speed"] or 0.0
        s = {
            "on_track": on_track, "lap": ir["Lap"], "dist": ir["LapDist"], "pct": pct, "speed": speed,
            "brake": ir["Brake"] or 0.0, "throttle": ir["Throttle"] or 0.0,
            "steer": ir["SteeringWheelAngle"] or 0.0, "steer_max": ir["SteeringWheelAngleMax"] or 8.0,
            "flags": ir["SessionFlags"] or 0, "pit_road": bool(ir["OnPitRoad"]),
            "surface": ir["PlayerTrackSurface"], "fuel": ir["FuelLevel"], "t": ir["SessionTime"],
            "session_time_left": ir["SessionTimeRemain"], "session_laps_left": ir["SessionLapsRemainEx"],
            "pos": ir["PlayerCarPosition"], "class_pos": ir["PlayerCarClassPosition"],
            "last_lap": ir["LapLastLapTime"], "best_lap": ir["LapBestLapTime"],
            "delta_best": ir["LapDeltaToBestLap"], "incidents": ir["PlayerCarMyIncidentCount"],
            "wetness": ir["TrackWetness"], "session_num": ir["SessionNum"],
            "session_state": ir["SessionState"],
        }
        # race over for the driver: he crosses the line after the chequered flag is out, or the sim goes to cool-down
        if (s["session_num"], s["session_state"]) != self._fin_seen:
            if s["session_state"] is not None and s["session_state"] < 5:
                self._finished = False
            elif s["session_state"] == 6:
                self._finish()
            self._fin_seen = (s["session_num"], s["session_state"])
        s["traffic_s"] = self._traffic(pct)
        self.snap = s
        self._n = getattr(self, "_n", 0) + 1
        if self._n % 3 == 0:                                 # rivals at 20 Hz, also while the driver sits in the pits
            try:
                self._trace_tick(s)
            except Exception:
                log.exception("incident trace failed")
            try:
                self._rivals(s["t"] or 0.0)
            except Exception:
                log.exception("rival tracking failed")
                self._rv = {}
        if not on_track:
            self._buf, self._prev_pct, self._next_corner = [], None, 0
            return
        row = tuple(float(ir[c] or 0.0) for c in CH)
        if self._prev_pct is not None and self._prev_pct > 0.9 and pct < 0.1:
            self._finish_lap()
        self._prev_pct = pct
        if not self._buf:
            self._lap_fuel0, self._lap_valid = s["fuel"], True
        self._buf.append(row)
        if s["surface"] != an.ON_TRACK or s["pit_road"]:
            self._lap_valid = False
        # corner finished?
        if self.corners and self.ref is not None and self._next_corner < len(self.corners):
            c = self.corners[self._next_corner]
            if s["dist"] > c["seg_end"] + 5:
                self._next_corner += 1
                self._corner_done(c)

    def _traffic(self, pct) -> float:
        """Smallest time gap (s) to any other car on track, by lap distance. 99 when alone."""
        try:
            ir = self.ir
            pcts, pit, me = ir["CarIdxLapDistPct"], ir["CarIdxOnPitRoad"], ir["PlayerCarIdx"]
            lap_s = self.ref_time or 100.0
            best = 99.0
            for i, p in enumerate(pcts):
                if i == me or p < 0 or pit[i]:
                    continue
                d = abs(p - pct)
                d = min(d, 1 - d) * lap_s
                if d < best:
                    best = d
            return round(best, 1)
        except Exception:
            return 99.0

    # ------------------------------------------------------------------ laps and corners
    def _grid(self):
        return an.resample(np.array(self._buf, dtype=float), self.length_m)

    def _corner_done(self, c):
        g = self._grid()
        ref = self.ref_metrics.get(c["id"])
        if g is None or ref is None:
            return
        me = an.corner_metrics(g, c)
        if me is None:
            return
        blk = an.compare(c, me, ref)
        try:
            rv = self.rival_corner(c, g)
            if rv:
                rv["you_time_in_corner_s"] = round(me["time_s"], 2)
                blk["rival"] = rv
        except Exception:
            log.exception("rival compare failed")
        blk["lap"] = self.snap.get("lap")
        blk["id"] = c["id"]
        self.last_blocks[c["id"]] = blk
        self.history.append(blk)
        del self.history[:-40]
        if self.on_corner:
            self.on_corner(blk)

    def _finish(self):
        if not self._finished and "race" in self.session_type().lower() and self.laps:
            self._finished = True
            if self.on_finish:
                self.on_finish()

    def _finish_lap(self):
        if (self.snap.get("session_state") or 0) >= 5:
            self._finish()
        buf, self._buf, self._next_corner = self._buf, [], 0
        if len(buf) < 600:
            return
        raw = np.array(buf, dtype=float)
        d = raw[:, an.IDX["dist"]]
        full = d[0] < 60 and d[-1] > self.length_m - 60
        lap_time = float(raw[-1, an.IDX["t"]] - raw[0, an.IDX["t"]]) + 1 / 60
        valid = bool(full and self._lap_valid)
        fuel_now = self.snap.get("fuel")
        if full and self._lap_fuel0 is not None and fuel_now is not None and not self.snap.get("pit_road"):
            used = self._lap_fuel0 - fuel_now
            if 0.05 < used < 30:
                self.fuel_used.append(used)
                del self.fuel_used[:-5]
        lap = {"lap": self.snap.get("lap", 0) - 1, "time": round(lap_time, 3), "valid": valid}
        self.laps.append(lap)
        new_ref = False
        if valid:
            try:
                g = an.resample(raw, self.length_m)
                if g is not None and (self.ref_time is None or lap_time < self.ref_time - 0.01):
                    self._adopt_ref(g, lap_time)
                    new_ref = True
            except Exception:
                log.exception("reference update failed")
        lap["new_ref"] = new_ref
        log.info("lap %s: %.3f valid=%s new_ref=%s", lap["lap"], lap_time, valid, new_ref)
        if self.on_lap:
            self.on_lap(lap)

    # ------------------------------------------------------------------ derived numbers for Claude
    def fuel_per_lap(self):
        if not self.fuel_used:
            return None
        return max(self.fuel_used) if len(self.fuel_used) < 5 else sum(self.fuel_used) / len(self.fuel_used)

    def laps_left(self):
        s = self.snap
        n = s.get("session_laps_left")
        if n is not None and 0 <= n < 30000:
            return float(n)
        t = s.get("session_time_left")
        lap_s = self.ref_time or (s.get("best_lap") if (s.get("best_lap") or 0) > 0 else None)
        if t is not None and 0 < t < 100000 and lap_s:
            return math.ceil(t / lap_s) + 1.0
        return None

    def gaps(self):
        try:
            ir = self.ir
            me, pos, f2 = ir["PlayerCarIdx"], ir["CarIdxClassPosition"], ir["CarIdxF2Time"]
            cls = ir["CarIdxClass"]
            mine = pos[me]
            if mine <= 0:
                return {}
            out = {}
            for i, p in enumerate(pos):
                if cls[i] != cls[me] or p <= 0:
                    continue
                if p == mine - 1:
                    out["gap_ahead_s"] = round(abs(f2[me] - f2[i]), 1)
                elif p == mine + 1:
                    out["gap_behind_s"] = round(abs(f2[i] - f2[me]), 1)
            return out
        except Exception:
            return {}

    def session_type(self):
        try:
            return self.ir["SessionInfo"]["Sessions"][self.snap.get("session_num", 0)]["SessionType"]
        except Exception:
            return "?"

    def state(self) -> dict:
        """Compact block sent to Radio with every phrase."""
        s = self.snap
        if not s:
            return {"sim": "not connected"}
        st = {"driver": getattr(self, "driver", ""), "car": self.car_name, "track": self.track_name.strip(), "session": self.session_type(),
              "in_car": s["on_track"], "lap": s["lap"], "lap_dist_m": round(s["dist"] or 0),
              "speed_kmh": round((s["speed"] or 0) * 3.6)}
        if self.rival:
            st["fastest_rival_lap"] = {"driver": self.rival["driver"], "lap_s": round(self.rival["lap"], 3),
                                       "set": self.rival["when"]}
        if not self.ref_time:
            st["ref_lap"] = "none yet - needs one clean lap (no off-track, no pit)"
        if s["pos"]:
            st["class_pos"] = s["class_pos"] or s["pos"]
        st.update(self.gaps())
        if (s["last_lap"] or 0) > 0:
            st["last_lap_s"] = round(s["last_lap"], 3)
        if (s["best_lap"] or 0) > 0:
            st["best_lap_s"] = round(s["best_lap"], 3)
        if self.ref_time:
            st["ref_lap_s"] = round(self.ref_time, 3)
            st["ref_source"] = "driver's own best clean lap"
        fpl, left = self.fuel_per_lap(), self.laps_left()
        if s["fuel"] is not None:
            st["fuel_l"] = round(s["fuel"], 1)
        if fpl:
            st["fuel_per_lap_l"] = round(fpl, 2)
            st["fuel_laps"] = round(s["fuel"] / fpl, 1)
        if left is not None:
            st["laps_left"] = left
            if fpl:
                st["fuel_needed_to_finish_l"] = round(fpl * left, 1)
                st["fuel_to_add_l"] = max(0, math.ceil(fpl * (left + 0.5) - s["fuel"]))
        if s["pit_road"]:
            st["on_pit_road"] = True
        if s["flags"] & YELLOW:
            st["yellow_flag"] = True
        if (s["wetness"] or 0) > 1:
            st["track_wetness_1to7"] = s["wetness"]
        st["incidents"] = s["incidents"]
        try:                                                 # tyres: compound now, wear as measured at last stop
            ir = self.ir
            names = {t["TireIndex"]: t["TireCompoundType"] for t in ir["DriverInfo"].get("DriverTires") or []}
            cur = ir["PlayerTireCompound"]
            if cur is not None:
                st["tyre_compound"] = names.get(cur, "compound %d" % cur)
                if len(names) > 1:
                    st["tyre_compounds_available"] = ["%d=%s" % (i, n) for i, n in sorted(names.items())]
            wear = {w: min(ir[w + "wear" + p] for p in "LMR") for w in ("LF", "RF", "LR", "RR")
                    if ir[w + "wearL"] is not None}
            if wear:
                st["tyre_tread_left_pct_at_last_pit_visit"] = {w: round(v * 100) for w, v in wear.items()}
        except Exception:
            pass
        cur = self.corner_at(s["dist"] or 0)
        if cur:
            st["now_in"] = cur["id"]
        if self.history:
            st["last_corner"] = self.history[-1]
        return st

    def corner_at(self, dist):
        for c in self.corners:
            if c["seg_start"] <= dist <= c["seg_end"]:
                return c
        return None

    def corner_list(self) -> list[dict]:
        return [{"id": c["id"], "name": c.get("name", ""), "dir": c["dir"], "type": c["tight"],
                 "apex_m": c["apex"]} for c in self.corners]

    def gate(self) -> str | None:
        """Why proactive speech is not allowed right now, or None when it is."""
        s = self.snap
        if not s or not s["on_track"]:
            return "not in car"
        if s["brake"] > 0.1:
            return "braking"
        if abs(s["steer"]) > 0.15 * s["steer_max"]:
            return "cornering"
        if s["pit_road"]:
            return "pit road"
        if s["surface"] != an.ON_TRACK:
            return "off track"
        if s["flags"] & YELLOW:
            return "yellow"
        if s["traffic_s"] < 1.0:
            return "traffic"
        if self.ref is not None:
            i = int(min(max((s["dist"] or 0) - self.ref["x0"], 0), len(self.ref["x"]) - 1))
            if s["speed"] < 0.5 * self.ref["speed"][i]:
                return "slow"
        return None

    def time_to(self, dist_m: float) -> float | None:
        """Seconds until the car reaches dist_m at reference pace (same lap only)."""
        if self.ref is None or not self.snap:
            return None
        x0, n = self.ref["x0"], len(self.ref["x"])
        a, b = int((self.snap["dist"] or 0) - x0), int(dist_m - x0)
        if not (0 <= a < n and 0 <= b < n) or b <= a:
            return None
        return float(self.ref["t"][b] - self.ref["t"][a])

    # ------------------------------------------------------------------ pit commands
    PIT = {"fuel": irsdk.PitCommandMode.fuel, "lf": irsdk.PitCommandMode.lf, "rf": irsdk.PitCommandMode.rf,
           "lr": irsdk.PitCommandMode.lr, "rr": irsdk.PitCommandMode.rr,
           "clear_tires": irsdk.PitCommandMode.clear_tires, "windshield": irsdk.PitCommandMode.ws,
           "clear_windshield": irsdk.PitCommandMode.clear_ws, "fast_repair": irsdk.PitCommandMode.fr,
           "clear_fast_repair": irsdk.PitCommandMode.clear_fr, "clear_fuel": irsdk.PitCommandMode.clear_fuel,
           "clear_all": irsdk.PitCommandMode.clear, "compound": irsdk.PitCommandMode.tc}

    def pit(self, item: str, value: int = 0, dry_run: bool = True) -> str:
        if item == "tires":
            return "; ".join(self.pit(k, value, dry_run) for k in ("lf", "rf", "lr", "rr"))
        if item not in self.PIT:
            return "rejected: unknown item %r" % item
        if not self.snap.get("on_track"):
            return "rejected: driver is not in the car"
        value = int(value or 0)
        if item == "fuel" and not 0 <= value <= max(self.tank_l, 1) + 1:
            return "rejected: fuel must be 0..%d l" % self.tank_l
        if item in ("lf", "rf", "lr", "rr") and value and not 100 <= value <= 250:
            return "rejected: tyre pressure must be 100..250 kPa (0 keeps the current one)"
        if item == "compound" and not 0 <= value <= 3:
            return "rejected: compound index 0..3"
        if dry_run:
            return "DRY RUN (not sent): would set %s=%d" % (item, value)
        self.ir.pit_command(self.PIT[item], value)
        time.sleep(0.4)
        self.ir.freeze_var_buffer_latest()
        fl = self.ir["PitSvFlags"] or 0
        return "sent %s=%d | now: fuel_to_add=%.0f l fuel=%s tyres=%s windshield=%s fast_repair=%s" % (
            item, value, self.ir["PitSvFuel"] or 0, bool(fl & 0x10),
            "".join(n for n, b in (("LF ", 1), ("RF ", 2), ("LR ", 4), ("RR ", 8)) if fl & b).strip() or "none",
            bool(fl & 0x20), bool(fl & 0x40))
