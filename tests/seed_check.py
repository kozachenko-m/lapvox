"""Offline: seed corner map + reference from the newest .ibt, then check the rival maths on it.
usage: python tests/seed_check.py <ibt file prefix: car_track as iRacing names its .ibt files> <track length m>"""
import json
import sys

import numpy as np

sys.path.insert(0, ".")
from bridge.telemetry import Telemetry, _slug  # noqa: E402

prefix, length = sys.argv[1], float(sys.argv[2])
t = Telemetry()
car, track = prefix.split("_", 1)
t.key, t.length_m = _slug(car) + "_" + _slug(track), length
t._seed_from_ibt(t.key, prefix)
print("ref", t.ref_time, "corners", len(t.corners))
for c in t.corners:
    print(c["id"], c["dir"], c["tight"], "apex", c["apex"], "brake", c["brake_on"], "flat", c["flat"])
if t.ref is not None:
    g = t.ref
    T = np.interp(np.arange(0, int(length) + 1, 1.0), g["x"], g["t"]) * 0.99
    t.rival = {"driver": "self x0.99", "lap": t.ref_time * 0.99, "when": "test", "T": T}
    c = next(c for c in t.corners if not c["flat"])
    print(json.dumps(t.rival_corner(c, g)), "| ref", t.ref_metrics[c["id"]]["vmin_kmh"],
          round(t.ref_metrics[c["id"]]["time_s"], 2))
