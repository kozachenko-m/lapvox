"""Live: needs the sim running. Records 10 s of all cars and prints the 'what happened' reconstruction."""
import json
import sys
import time

sys.path.insert(0, ".")
from bridge.telemetry import Telemetry  # noqa: E402

t = Telemetry()
t.start()
time.sleep(12)
print("connected", t.connected, "trace", len(t._trace), "state", t.snap.get("session_state"))
print(json.dumps(t.incident_report(), ensure_ascii=False, default=str)[:1500])
