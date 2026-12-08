"""Live: needs the sim running. Checks the read-everything helpers the engineer's tools use."""
import json
import sys

sys.path.insert(0, ".")
from bridge.telemetry import Telemetry  # noqa: E402

t = Telemetry()
if not t.ir.startup():
    sys.exit("sim not running")
t.connected = True
t.ir.freeze_var_buffer_latest()
print(t.var_search("")[:200])
print(t.var_search("tire compound")[:600])
print(json.dumps(t.var_read(["PlayerTireCompound", "AirTemp", "TrackTempCrew", "dcBrakeBias", "LFtempCM",
                             "CarIdxBestLapTime", "Nope"]), ensure_ascii=False)[:900])
print(t.info("WeekendInfo", "WeekendOptions")[:400])
print(t.info("DriverInfo", "DriverTires")[:300])
print(t.info("SessionInfo", "Sessions.0.ResultsFastestLap")[:300])
print(t.info("CarSetup")[:300])
