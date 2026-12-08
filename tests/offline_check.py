"""Offline check of the lap maths on a recorded .ibt:  python tests/offline_check.py <file.ibt>"""
import ctypes
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
ctypes.windll.kernel32.SetPriorityClass(ctypes.windll.kernel32.GetCurrentProcess(), 0x40)  # idle priority

import irsdk
import numpy as np

from bridge import analysis as an

CH = ["LapDist", "SessionTime", "Speed", "Brake", "Throttle", "SteeringWheelAngle", "Gear", "YawRate",
      "BrakeABSactive", "PlayerTrackSurface"]
ibt = irsdk.IBT()
ibt.open(sys.argv[1])
raw = np.array([ibt.get_all(c) for c in CH], dtype=float).T
pct = np.array(ibt.get_all("LapDistPct"), dtype=float)
ibt.close()
length = float(np.percentile(raw[:, 0] / np.maximum(pct, 1e-3), 50))
print("samples", len(raw), "track length ~%.0f m" % length)

cuts = [0] + [i for i in range(1, len(pct)) if pct[i - 1] > 0.9 and pct[i] < 0.1] + [len(pct)]
laps = []
for a, b in zip(cuts, cuts[1:]):
    seg = raw[a:b]
    if len(seg) < 600:
        continue
    full = seg[0, 0] < 60 and seg[-1, 0] > length - 60
    valid = full and bool((seg[:, 9] == an.ON_TRACK).all())
    laps.append((seg[-1, 1] - seg[0, 1], valid, seg))
    print("lap %.3f full=%s valid=%s" % (laps[-1][0], full, valid))

good = sorted([l for l in laps if l[1]], key=lambda l: l[0])
if not good:
    sys.exit("no valid lap in this file")
ref = an.resample(good[0][2], length)
corners = an.find_corners(ref)
print("\nreference %.3f, %d corners" % (good[0][0], len(corners)))
refm = {}
for c in corners:
    refm[c["id"]] = m = an.corner_metrics(ref, c)
    print(c["id"], c["dir"], c["tight"], "R=%d" % c["radius_m"], "zone %d-%d apex %d" % (c["start"], c["end"], c["apex"]),
          "flat" if c["flat"] else "", "| brake_on", m and m["brake_on_m"], "peak", m and m["brake_peak_pct"],
          "vmin", m and m["vmin_kmh"], "gear", m and m["gear"])
    print("    guide:", json.dumps(an.guide_line(c, m), ensure_ascii=False) if m else None)

other = good[-1] if len(good) > 1 else next((l for l in laps if l[2] is not good[0][2] and l[2][0, 0] < 60), None)
if other:
    g = an.resample(other[2], length)
    print("\ncompare lap %.3f vs ref %.3f (total %.2f)" % (other[0], good[0][0], other[0] - good[0][0]))
    tot = 0.0
    for c in corners:
        me = an.corner_metrics(g, c)
        if me and refm[c["id"]]:
            blk = an.compare(c, me, refm[c["id"]])
            tot += blk["loss_s"]
            print(json.dumps(blk, ensure_ascii=False))
    print("sum of corner losses %.2f" % tot)
