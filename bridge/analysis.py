"""Lap maths: resampling, corner detection, per-corner metrics, comparison with a reference lap.

Pure numpy, no iRacing dependency, so it can be tested on .ibt files offline.
A raw lap is an (n, 10) float array with the columns of COLS, one row per 60 Hz sample.
A grid lap ("g") is a dict of arrays on a 1 m distance grid.
"""
import math

import numpy as np

COLS = ["dist", "t", "speed", "brake", "thr", "steer", "gear", "yaw", "abs", "surf"]
IDX = {c: i for i, c in enumerate(COLS)}
ON_TRACK = 3  # irsdk TrkLoc.on_track


def resample(raw: np.ndarray, length_m: float) -> dict | None:
    """60 Hz samples -> 1 m grid. Returns None when the samples do not cover a usable stretch."""
    if raw is None or len(raw) < 60:
        return None
    d = raw[:, IDX["dist"]]
    keep = np.concatenate(([True], d[1:] > np.maximum.accumulate(d)[:-1]))  # strictly increasing only
    raw, d = raw[keep], d[keep]
    if len(d) < 60 or d[-1] - d[0] < 100:
        return None
    x = np.arange(math.ceil(d[0]), math.floor(min(d[-1], length_m)) + 1, 1.0)
    g = {"x": x, "x0": int(x[0])}
    for c in COLS[1:]:
        g[c] = np.interp(x, d, raw[:, IDX[c]])
    g["t"] = g["t"] - g["t"][0]
    for c in ("gear", "abs", "surf"):                      # step channels: nearest, not interpolated
        g[c] = raw[np.clip(np.searchsorted(d, x), 0, len(d) - 1), IDX[c]]
    return g


def _smooth(a: np.ndarray, n: int) -> np.ndarray:
    return np.convolve(a, np.ones(n) / n, mode="same")


def _blocks(mask: np.ndarray) -> list[tuple[int, int]]:
    """[start, end) index pairs of the True runs in mask."""
    if not mask.any():
        return []
    m = np.concatenate(([0], mask.astype(np.int8), [0]))
    e = np.diff(m)
    return list(zip(np.where(e == 1)[0], np.where(e == -1)[0]))


def _brake_block(g: dict, lo: int, apex: int):
    """(start, end, peak) of the braking that belongs to the corner with this apex, as grid indices.

    It must start in [lo, apex) and be released by ~40 m past the apex; braking that carries on further
    belongs to the next corner (e.g. a kink on the way into a hairpin).
    """
    hi = min(apex + 40, len(g["x"]) - 1)
    brk = g["brake"][lo:hi + 2]
    best = None
    for bs, be in _blocks(brk >= 0.05):
        if lo + bs >= apex or lo + be > hi:
            continue
        peak = float(brk[bs:be].max())
        if peak >= 0.10 and (best is None or peak > best[2]):
            best = (int(lo + bs), int(lo + be), peak)
    return best


def find_corners(g: dict) -> list[dict]:
    """Corner zones from path curvature (yaw rate / speed) with hysteresis. Indices are metres from S/F."""
    v = np.maximum(g["speed"], 5.0)
    k = _smooth(g["yaw"] / v, 21)
    ak = np.abs(k)
    zones = []
    for s, e in _blocks(ak > 0.004):                       # R < 250 m
        sign = 1 if k[s:e].mean() > 0 else -1
        while s > 0 and ak[s - 1] > 0.0025 and (k[s - 1] > 0) == (sign > 0):
            s -= 1
        while e < len(k) and ak[e] > 0.0025 and (k[e] > 0) == (sign > 0):
            e += 1
        zones.append([s, e, sign])
    merged = []
    for z in zones:                                        # same direction and close together = one corner
        if merged and z[2] == merged[-1][2] and z[0] - merged[-1][1] < 30:
            merged[-1][1] = max(merged[-1][1], z[1])
        else:
            merged.append(z)
    x0 = g["x0"]
    out = []
    prev_apex = -10**9
    for s, e, _ in merged:
        s, e = int(s), int(e)                              # plain ints: the map is saved as JSON
        if e - s < 20:
            continue
        apex = s + int(np.argmin(g["speed"][s:e]))
        lo = min(max(0, s - 300, prev_apex + 15), s)       # braking before the previous apex is not ours
        blk = _brake_block(g, lo, apex)
        brake_on = blk[0] if blk else None
        lift = float(g["thr"][lo:apex + 1].max() - g["thr"][s:e].min())
        steer = float(g["steer"][s:e].mean())
        yaw_apex = abs(float(g["yaw"][apex])) or 1e-3
        radius = float(g["speed"][apex]) / yaw_apex
        # no braking of its own and either no real lift or barely a bend: nothing to coach there
        flat = brake_on is None and (lift < 0.20 or radius >= 250)
        if not flat:
            prev_apex = apex                               # a flat kink does not cut the next braking zone
        out.append({
            "start": s + x0, "end": e + x0, "apex": apex + x0, "brake_lo": lo + x0,
            "brake_on": None if brake_on is None else brake_on + x0,
            "dir": "left" if steer > 0 else "right",       # iRacing: positive steering angle = left
            "radius_m": int(round(radius)),
            "tight": ("hairpin" if radius < 25 else "tight" if radius < 60 else "medium"
                      if radius < 120 else "fast" if radius < 250 else "flat-ish"),
            "flat": bool(flat),
        })
    # segment used for timing: from a little before braking to a little after the exit, never overlapping
    for i, c in enumerate(out):
        c["id"] = "T%d" % (i + 1)
        c["name"] = ""
        c["seg_start"] = max((c["brake_on"] or c["start"]) - 30, out[i - 1]["end"] if i else x0)
        nxt = out[i + 1] if i + 1 < len(out) else None
        c["seg_end"] = min(c["end"] + 60, ((nxt["brake_on"] or nxt["start"]) - 30) if nxt else int(g["x"][-1]))
        if c["seg_end"] <= c["end"]:
            c["seg_end"] = c["end"]
    return out


def _i(g: dict, m: float) -> int:
    return int(min(max(m - g["x0"], 0), len(g["x"]) - 1))


def corner_metrics(g: dict, c: dict) -> dict | None:
    """Numbers for one pass through corner c (zone boundaries come from the corner map)."""
    if g["x0"] > c["seg_start"] or g["x"][-1] < c["seg_end"]:
        return None
    a, b = _i(g, c["seg_start"]), _i(g, c["seg_end"])
    s, e = _i(g, c["start"]), _i(g, c["end"])
    apex = s + int(np.argmin(g["speed"][s:e + 1]))
    blk = _brake_block(g, _i(g, c.get("brake_lo", c["seg_start"] - 120)), apex)
    m = {"vmin_kmh": round(float(g["speed"][apex]) * 3.6), "gear": int(g["gear"][apex]),
         "apex_m": int(g["x"][apex]), "time_s": float(g["t"][b] - g["t"][a]),
         "t_entry": float(g["t"][s] - g["t"][a]), "t_mid": float(g["t"][_i(g, c["apex"])] - g["t"][s]),
         "t_exit": float(g["t"][b] - g["t"][_i(g, c["apex"])]),
         "entry_kmh": round(float(g["speed"][a]) * 3.6), "exit_kmh": round(float(g["speed"][b]) * 3.6),
         "off_track": bool((g["surf"][a:b + 1] != ON_TRACK).any()),
         "brake_on_m": None, "brake_peak_pct": 0, "trail_m": 0, "coast_s": 0.0, "abs_s": 0.0}
    dt = np.diff(g["t"][a:b + 1], prepend=g["t"][a])
    if blk:
        bs, be, peak = blk
        m["brake_on_m"] = int(g["x"][bs])
        m["brake_peak_pct"] = round(peak * 100)
        st = np.abs(g["steer"][bs:be])
        lim = 0.25 * (np.abs(g["steer"][s:e + 1]).max() or 1.0)
        bz = g["brake"][bs:be]
        m["trail_m"] = int(((bz > 0.05) & (bz < 0.5 * peak) & (st > lim)).sum())
        m["abs_s"] = round(float(dt[(g["abs"][a:b + 1] > 0.5)].sum()), 2)
    both_off = (g["brake"][a:b + 1] < 0.05) & (g["thr"][a:b + 1] < 0.05)
    m["coast_s"] = round(float(dt[both_off].sum()), 2)
    on = np.where(g["thr"][apex:b + 1] >= 0.10)[0]
    m["throttle_on_m"] = int(g["x"][apex + on[0]]) if len(on) else None
    full = _blocks(g["thr"][apex:b + 1] >= 0.98)
    full = [z for z in full if z[1] - z[0] >= 25]
    m["full_throttle_m"] = int(g["x"][apex + full[0][0]]) if full else None
    return m


def _r5(v):
    return None if v is None else int(round(v / 5.0) * 5)


def compare(c: dict, me: dict, ref: dict) -> dict:
    """Compact, sign-proof block for Claude: every pair is explicit you/ref, distances rounded to 5 m."""
    dt = me["time_s"] - ref["time_s"]
    ph = {"entry": me["t_entry"] - ref["t_entry"], "mid": me["t_mid"] - ref["t_mid"],
          "exit": me["t_exit"] - ref["t_exit"]}
    blk = {"c": (c["id"] + " " + c.get("name", "")).strip(), "dir": c["dir"], "type": c["tight"],
           "loss_s": round(dt, 2), "loss_by_phase_s": {k: round(v, 2) for k, v in ph.items()},
           "worst_phase": max(ph, key=ph.get) if dt > 0.05 else None,
           "vmin_kmh": {"you": me["vmin_kmh"], "ref": ref["vmin_kmh"]},
           "gear": {"you": me["gear"], "ref": ref["gear"]},
           "exit_kmh": {"you": me["exit_kmh"], "ref": ref["exit_kmh"]}}
    if me["brake_on_m"] is not None or ref["brake_on_m"] is not None:
        blk["brake_start_m_from_lap_start"] = {"you": _r5(me["brake_on_m"]), "ref": _r5(ref["brake_on_m"])}
        if me["brake_on_m"] is not None and ref["brake_on_m"] is not None:
            d = _r5(me["brake_on_m"] - ref["brake_on_m"])
            blk["brake_point"] = ("same as ref" if abs(d) < 5 else
                                  "you braked %d m LATER than ref" % d if d > 0 else
                                  "you braked %d m EARLIER than ref" % -d)
        blk["brake_peak_pct"] = {"you": me["brake_peak_pct"], "ref": ref["brake_peak_pct"]}
        blk["trail_brake_m"] = {"you": _r5(me["trail_m"]), "ref": _r5(ref["trail_m"])}
    if me["throttle_on_m"] is not None and ref["throttle_on_m"] is not None:
        d = _r5(me["throttle_on_m"] - ref["throttle_on_m"])
        if abs(d) >= 5:
            blk["throttle"] = ("you got on throttle %d m LATER than ref" % d if d > 0
                               else "you got on throttle %d m EARLIER than ref" % -d)
    if me["coast_s"] - ref["coast_s"] > 0.15:
        blk["coast_s"] = {"you": me["coast_s"], "ref": ref["coast_s"]}
    if me["abs_s"] > 0.3:
        blk["abs_s"] = {"you": me["abs_s"], "ref": ref["abs_s"]}
    if me["off_track"]:
        blk["off_track"] = True
    return blk


def guide_line(c: dict, ref: dict) -> dict:
    """What can honestly be said about a corner from the reference lap alone (guide mode)."""
    d = {"c": (c["id"] + " " + c.get("name", "")).strip(), "dir": c["dir"], "type": c["tight"],
         "gear": ref["gear"], "min_speed_kmh": ref["vmin_kmh"], "src": "telemetry"}
    if ref["brake_on_m"] is not None:
        d["brake_m_before_apex"] = _r5(max(ref["apex_m"] - ref["brake_on_m"], 0))
        d["brake_peak_pct"] = ref["brake_peak_pct"]
    else:
        d["no_brake"] = "lift only" if not c.get("flat") else "flat out"
    if c.get("marker"):
        d["driver_marker"] = c["marker"]
    return d
