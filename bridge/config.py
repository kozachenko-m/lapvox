"""Paths and settings shared by every module of the bridge."""
import json
import logging
import os
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent       # the code: nothing about a driver, car or track lives here
PROMPTS = ROOT / "engineer"                         # RADIO.md, WRITER.md


def documents() -> Path:
    """The user's real Documents folder (it may be redirected, e.g. to OneDrive)."""
    try:
        import ctypes
        buf = ctypes.create_unicode_buffer(260)
        if ctypes.windll.shell32.SHGetFolderPathW(None, 5, None, 0, buf) == 0 and buf.value:
            return Path(buf.value)
    except Exception:
        pass
    return Path.home() / "Documents"


# Everything the engineer learns or is told on this PC lives outside the code folder.
DATA = Path(os.environ.get("RACE_ENGINEER_HOME") or documents() / "RaceEngineer")
ENGINEER = DATA / "engineer"          # cwd of the Claude sessions: everything Claude may edit lives here
TRACKS = ENGINEER / "tracks"          # corner maps, reference and rival laps, built from telemetry
LOGS = DATA / "logs"
PIDFILE = DATA / "bridge.pid"         # written by the running coach, read by the app
RULES = ENGINEER / "rules.json"
PREFS = ENGINEER / "prefs.md"

for d in (ENGINEER, TRACKS, LOGS):
    d.mkdir(parents=True, exist_ok=True)


def _load_env():
    for f in (DATA / ".env", ROOT / ".env"):
        if f.exists():
            for line in f.read_text(encoding="utf-8-sig").splitlines():
                if "=" in line and not line.lstrip().startswith("#"):
                    k, v = line.split("=", 1)
                    os.environ.setdefault(k.strip(), v.strip())


_load_env()
CFG = json.loads((ROOT / "config.json").read_text(encoding="utf-8"))
_local = DATA / "config.json"                       # this PC's overrides
if _local.exists():
    CFG.update(json.loads(_local.read_text(encoding="utf-8-sig")))
ELEVEN_KEY = os.environ.get("ELEVENLABS_API_KEY", "")
DRIVER = CFG.get("driver_name") or "the driver"
LANG = CFG.get("language", "en")                    # language the engineer starts in
LANG_NAMES = {"en": "English", "uk": "Ukrainian", "de": "German", "fr": "French", "es": "Spanish",
              "it": "Italian", "pt": "Portuguese", "pl": "Polish", "nl": "Dutch"}

if not PREFS.exists():
    PREFS.write_text("# Driver preferences\n\nThe engineer appends one line here whenever the driver asks for "
                     "something by voice that has no setting. Edit by hand freely.\n\n", encoding="utf-8")

DEFAULT_RULES = {
    "mode": "coach",            # coach | guide | quiet (quiet = answers only)
    "verbosity": "normal",      # short | normal | detailed
    "mute_corners": [],
    "focus_corners": [],
    "mute_until": 0,            # unix time; proactive speech is off until then
    "address_word": "",         # if set, only phrases containing it reach the engineer
}


def load_rules() -> dict:
    rules = dict(DEFAULT_RULES)
    try:
        rules.update(json.loads(RULES.read_text(encoding="utf-8")))
    except Exception:
        pass
    return rules


def setup_logging() -> logging.Logger:
    log = logging.getLogger("bridge")
    if not log.handlers:
        log.setLevel(logging.INFO)
        fmt = logging.Formatter("%(asctime)s %(levelname).1s %(message)s", "%H:%M:%S")
        fh = logging.FileHandler(LOGS / "bridge.log", encoding="utf-8")
        fh.setFormatter(fmt)
        log.addHandler(fh)
        if sys.stderr is not None:                  # the packaged app has no console
            sh = logging.StreamHandler()
            sh.setFormatter(fmt)
            log.addHandler(sh)
    return log


log = setup_logging()
