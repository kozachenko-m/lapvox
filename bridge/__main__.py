"""Race engineer voice bridge.

  python -m bridge              full bridge: microphone, voice, telemetry, Claude sessions
  python -m bridge --text       no audio: type phrases in the console, read answers (for testing)
  python -m bridge --devices    list audio devices
  python -m bridge --say "..."  speak one sentence (TTS check)
  python -m bridge --listen     print what the microphone hears (STT check), no Claude
  python -m bridge --probe      JSON for the app window: Claude Code status, audio devices, languages
  python -m bridge --capture-button   JSON of the next wheel button pressed (to assign push to talk)
"""
import argparse
import asyncio
import ctypes
import json
import os
import sys


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--text", action="store_true")
    ap.add_argument("--devices", action="store_true")
    ap.add_argument("--say")
    ap.add_argument("--lang", default=None)
    ap.add_argument("--listen", action="store_true")
    ap.add_argument("--probe", action="store_true", help="print what the app needs to know as JSON and exit")
    ap.add_argument("--capture-button", action="store_true", help="print the next wheel button pressed as JSON")
    a = ap.parse_args()

    try:  # stay out of the sim's way: BELOW_NORMAL priority for this process and its children
        ctypes.windll.kernel32.SetPriorityClass(ctypes.windll.kernel32.GetCurrentProcess(), 0x4000)
    except Exception:
        pass
    for k in [k for k in os.environ if k.startswith(("ANTHROPIC_", "CLAUDE_CODE_", "CLAUDECODE"))]:
        os.environ.pop(k, None)                  # the Claude sessions run on the subscription login, unnested
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(encoding="utf-8")
        except Exception:
            pass

    if a.devices:
        import sounddevice as sd
        print(sd.query_devices())
        return
    if a.probe:
        print(json.dumps(probe(), ensure_ascii=False))
        return
    if a.capture_button:
        from .buttons import capture
        print(json.dumps(capture(), ensure_ascii=False))
        return
    try:
        asyncio.run(run(a))
    except Exception:
        from .config import log
        log.exception("the coach stopped on an error")      # the app shows errors from the log
        raise


def probe() -> dict:
    """For the app window: is Claude Code usable from here, and which audio devices and languages exist."""
    from . import claude_cli
    from .config import CFG
    out = {"claude": claude_cli.status(), "inputs": [], "outputs": [], "languages": sorted(CFG.get("voices", {})),
           "engine_error": ""}
    try:                                        # everything the coach needs can be loaded (a packaging check)
        from . import coach  # noqa: F401
    except Exception as e:
        out["engine_error"] = "%s: %s" % (type(e).__name__, e)
    try:
        import sounddevice as sd
        devs = sd.query_devices()
        api = sd.default.hostapi if sd.default.hostapi >= 0 else 0
        for d in devs:                                  # the default API (MME) cuts names at 31 characters:
            if d["hostapi"] != api or "Sound Mapper" in d["name"]:
                continue
            full = next((o["name"] for o in devs if o["hostapi"] != api and o["name"].startswith(d["name"])),
                        d["name"])                      # show the full name, keep the short one as the id
            for kind in ("input", "output"):
                if d["max_%s_channels" % kind] > 0:
                    out[kind + "s"].append({"id": d["name"], "name": full})
    except Exception:
        pass
    return out


async def run(a):
    from .config import ELEVEN_KEY, LANG, PIDFILE, log
    if not ELEVEN_KEY and not a.text:
        sys.exit("ELEVENLABS_API_KEY is missing: paste it in the Race Engineer app")

    if a.say:
        from .voice import Mouth
        mouth = Mouth()
        task = asyncio.create_task(mouth.run())
        mouth.say(a.say, a.lang or LANG)
        await asyncio.sleep(0.5)
        while mouth.speaking:
            await asyncio.sleep(0.1)
        task.cancel()
        return

    if a.listen:
        from .voice import Ears, Mouth
        mouth = Mouth()
        ears = Ears(mouth, lambda t, l: log.info("HEARD[%s]: %s", l, t))
        await ears.run()
        return

    from .coach import Coach
    PIDFILE.write_text(str(os.getpid()))
    coach = Coach(voice=not a.text)
    coach.tel.start()
    tasks = [asyncio.create_task(coach.radio.run()), asyncio.create_task(coach.writer.run()),
             asyncio.create_task(coach.run_writer()), asyncio.create_task(coach.run_scheduler())]
    if coach.mouth:
        tasks.append(asyncio.create_task(coach.mouth.run()))
    await coach.warm_up()
    try:
        if a.text:
            print("Type a phrase (prefix 'xx:' to set its language, e.g. 'en:'), empty line to quit.")
            while True:
                line = (await asyncio.to_thread(sys.stdin.readline)).strip().lstrip("﻿")
                if not line:
                    break
                lang = LANG
                if len(line) > 3 and line[2] == ":" and line[:2].isalpha():
                    lang, line = line[:2].lower(), line[3:].strip()
                await coach._radio_turn(line, lang)
        else:
            from .voice import Ears
            ears = Ears(coach.mouth, coach.on_phrase, coach.on_partial)
            log.info("listening")
            await ears.run()
    finally:
        log.info("stats: %s", coach.stats)
        coach.tel.stop()
        for t in tasks:
            t.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)
        PIDFILE.unlink(missing_ok=True)


if __name__ == "__main__":
    try:
        main()
    except KeyboardInterrupt:
        pass
