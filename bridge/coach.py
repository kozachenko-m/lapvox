"""The engineer: two long-lived Claude Code sessions (Radio answers the driver, Writer pre-writes cues),
the tools Radio may call, and the scheduler that releases cached cues by track position.

Code decides WHEN to speak and WHICH data Claude sees. Claude writes every word.
"""
import asyncio
import json
import re
import time
from collections import deque
from dataclasses import dataclass

from claude_agent_sdk import (AssistantMessage, ClaudeAgentOptions, ClaudeSDKClient, ResultMessage,
                              create_sdk_mcp_server, tool)
from claude_agent_sdk.types import StreamEvent

from . import analysis as an
from .claude_cli import find_cli
from .config import CFG, DEFAULT_RULES, DATA, DRIVER, ENGINEER, LANG, LANG_NAMES, PREFS, PROMPTS, ROOT, RULES, load_rules, log
from .telemetry import Telemetry
from .voice import Mouth

SENT = re.compile(r"^(.*?[.!?…]+[\"»)]?)\s+(.*)$", re.S)
ALWAYS_PASS = re.compile(r"бокс|піт|pit|box|стоп|stop|тихо|quiet|мовч", re.I)


def _ok(text):
    return {"content": [{"type": "text", "text": text}]}


class Session:
    """One Claude Code session owned by a single task; other tasks talk to it through ask()."""

    def __init__(self, name, system_prompt, model, tools=(), mcp=None, allowed=()):
        self.name = name
        self.opts = ClaudeAgentOptions(
            cwd=str(ENGINEER), cli_path=find_cli(), system_prompt=system_prompt, setting_sources=[], model=model,
            effort=CFG.get("effort", "low"), thinking={"type": "disabled"},
            include_partial_messages=True, tools=None if tools is None else list(tools),
            allowed_tools=list(allowed), permission_mode="acceptEdits", mcp_servers=mcp or {},
            env={"DISABLE_AUTOUPDATER": "1", "DISABLE_AUTO_COMPACT": "1",   # a compaction stalls a turn ~20 s
                 "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC": "1",
                 "ENABLE_CLAUDEAI_MCP_SERVERS": "false"},    # no Gmail/Slack/... connectors in the engineer
            extra_args={"strict-mcp-config": None},          # only the in-process "car" server
            stderr=lambda line: log.debug("%s: %s", name, line))
        self.jobs: asyncio.Queue = asyncio.Queue()
        self.ready = asyncio.Event()
        self.busy = False

    async def ask(self, prompt, sink=None) -> str:
        fut = asyncio.get_running_loop().create_future()
        await self.jobs.put((prompt, sink, fut))
        return await fut

    async def run(self):
        while True:
            fut = None
            try:
                async with ClaudeSDKClient(options=self.opts) as client:
                    log.info("%s session up", self.name)
                    self.ready.set()
                    while True:
                        prompt, sink, fut = await self.jobs.get()
                        self.busy = True
                        t0, first, text, ctx = time.time(), None, [], 0
                        await client.query(prompt)
                        async for msg in client.receive_response():
                            if isinstance(msg, StreamEvent) and msg.parent_tool_use_id is None:
                                ev = msg.event
                                if ev.get("type") == "content_block_delta" and \
                                        ev["delta"].get("type") == "text_delta":
                                    first = first or time.time() - t0
                                    text.append(ev["delta"]["text"])
                                    if sink:
                                        sink.feed(ev["delta"]["text"])
                                elif sink and ev.get("type") in ("content_block_stop", "content_block_start",
                                                                 "message_delta", "message_stop"):
                                    sink.end_block()      # speak what is pending before any tool call
                            elif isinstance(msg, AssistantMessage) and getattr(msg, "error", None):
                                log.error("%s: assistant error %s", self.name, msg.error)
                            elif isinstance(msg, ResultMessage):
                                u = msg.usage or {}
                                ctx = sum(u.get(k) or 0 for k in ("input_tokens", "cache_read_input_tokens",
                                                                  "cache_creation_input_tokens"))
                                if msg.is_error:
                                    log.error("%s: turn failed: %s", self.name, msg.subtype)
                            elif isinstance(msg, StreamEvent):
                                pass
                            elif not isinstance(msg, (AssistantMessage, ResultMessage)):
                                sub = getattr(msg, "subtype", "")
                                data = str(getattr(msg, "data", ""))
                                if sub == "init":
                                    continue
                                if "compact" in sub or "compact" in data or "retry" in sub or \
                                        "reject" in str(getattr(msg, "rate_limit_info", "")):
                                    log.warning("%s +%.1fs: %s %s %s", self.name, time.time() - t0,
                                                type(msg).__name__, sub, data[:300])
                        self.busy = False
                        log.info("%s turn %.2fs (first text %s, context %d tok)", self.name, time.time() - t0,
                                 "%.2fs" % first if first else "-", ctx)
                        fut.set_result("".join(text))
                        fut = None
            except asyncio.CancelledError:
                raise
            except Exception as e:
                log.exception("%s session crashed; restarting", self.name)
                self.busy = False
                if fut and not fut.done():
                    fut.set_exception(e)
                await asyncio.sleep(3)


class SpeechSink:
    """Turns streamed text into spoken sentences; a leading <silent/> suppresses the whole block."""

    def __init__(self, mouth: Mouth, lang: str):
        self.mouth, self.lang = mouth, lang
        self.buf, self.decided, self.silent, self.said = "", False, False, []
        self.t0 = time.time()

    def feed(self, delta):
        self.buf += delta
        if not self.decided:
            s = self.buf.lstrip()
            if s.startswith("<silent"):
                self.decided = self.silent = True
            elif len(s) >= 8 or (s and not "<silent".startswith(s)):
                self.decided = True
        if not self.decided or self.silent:
            return
        while True:
            m = SENT.match(self.buf)
            if not m:
                break
            self._say(m.group(1))
            self.buf = m.group(2)

    def end_block(self):
        if not self.silent:
            self._say(self.buf)
        self.buf, self.decided, self.silent = "", False, False

    def _say(self, s):
        s = re.sub(r"<[^>]*>|[*_`#]", "", s).strip()
        if len(s) > 1:
            self.said.append(s)
            log.info("say +%.2fs: %s", time.time() - self.t0, s)
            if self.mouth:
                self.mouth.say(s, self.lang)


@dataclass
class Clip:
    cid: str
    text: str
    pcm: bytes
    lang: str
    persistent: bool = False     # guide cues replay every lap
    anywhere: bool = False       # strategy / after-corner cues: any straight
    until: float = 0.0           # after-corner cues go stale: not played after this time

    @property
    def dur(self):
        return len(self.pcm) / 2 / 24000


class Coach:
    def __init__(self, voice=True):
        self.loop = asyncio.get_running_loop()
        self.tel = Telemetry(on_corner=lambda b: self.loop.call_soon_threadsafe(self._corner_evt, b),
                             on_lap=lambda lap: self.loop.call_soon_threadsafe(self._lap_evt, lap),
                             on_session=lambda: self.loop.call_soon_threadsafe(self._session_evt))
        self.mouth = Mouth() if voice else None
        self.rules = load_rules()
        self._rules_mtime = 0.0
        self.lang = LANG
        self.journal: deque = deque(maxlen=6)
        self.clips: dict[str, Clip] = {}
        self.cue_q: asyncio.Queue = asyncio.Queue()
        self.played_lap = 0
        self.last_proactive = 0.0
        self._corners_sent = None
        self._fuel_warn_lap = -99
        self._notes_sent = None
        self._prev_loss: dict = {}
        self._praise_t = 0.0
        self.tel.on_finish = lambda: self.loop.call_soon_threadsafe(self._finish_evt)
        self.stats = {"heard": 0, "filtered": 0, "silent": 0, "answered": 0, "cues": 0}
        radio_prompt = (PROMPTS / "RADIO.md").read_text(encoding="utf-8").replace("@CODE@", str(ROOT)).replace(
            "@DATA@", str(DATA)).replace(
            "@PREFS@", PREFS.read_text(encoding="utf-8") if PREFS.exists() else "(none yet)").replace("@DRIVER@", DRIVER)
        tools = self._tools()
        # Radio is a full Claude Code session (web, files, shell, subagents) - only the connectors stay out.
        full = ["Read", "Edit", "Write", "Glob", "Grep", "WebSearch", "WebFetch", "Bash", "PowerShell",
                "Agent", "Task", "TodoWrite", "NotebookEdit", "ToolSearch", "Skill"]
        self.radio = Session("radio", radio_prompt, CFG["radio_model"], tools=None,
                             mcp={"car": create_sdk_mcp_server(name="car", version="1.0.0", tools=tools)},
                             allowed=full + ["mcp__car__" + t.name for t in tools])
        self.writer = Session("writer", (PROMPTS / "WRITER.md").read_text(encoding="utf-8").replace("@DRIVER@", DRIVER),
                              CFG["writer_model"])

    # ------------------------------------------------------------------ tools Radio can call
    def _tools(self):
        coach = self

        @tool("pit", "Set one pit-service item for the next stop. Speak the read-back before calling. "
                     "items: fuel (value = litres to ADD), tires (all four; value = pressure kPa or 0 to keep), "
                     "lf/rf/lr/rr (one tyre), clear_tires, windshield, clear_windshield, fast_repair, "
                     "clear_fast_repair, clear_fuel, clear_all, compound (value = 0-based tyre compound index).",
              {"type": "object", "properties": {"item": {"type": "string"}, "value": {"type": "integer"},
                                                "confirmed": {"type": "boolean"}}, "required": ["item"]})
        async def pit(args):
            item = args["item"]
            if item in ("clear_all", "fast_repair") and not args.get("confirmed"):
                return _ok("needs confirmation: ask the driver, then call again with confirmed=true")
            res = await asyncio.to_thread(coach.tel.pit, item, args.get("value", 0), CFG.get("pit_dry_run", True))
            log.info("pit %s -> %s", args, res)
            return _ok(res)

        @tool("corner_data", "Numbers for one corner: the driver's last pass vs the reference, and his last passes. "
                             "corner = id such as T5.",
              {"type": "object", "properties": {"corner": {"type": "string"}}, "required": ["corner"]})
        async def corner_data(args):
            cid = args["corner"].upper()
            passes = [b for b in coach.tel.history if b["id"] == cid][-3:]
            c = next((c for c in coach.tel.corners if c["id"] == cid), None)
            if c is None:
                return _ok("unknown corner %s; known: %s" % (cid, ", ".join(
                    c["id"] for c in coach.tel.corners) or "none - no reference lap yet"))
            out = {"ref": coach.tel.ref_metrics.get(cid), "passes": passes or "no pass recorded yet this session"}
            if not passes:
                out["rival"] = coach.tel.rival_corner(c)
            return _ok(json.dumps(out, ensure_ascii=False))

        @tool("rivals", "Opponents in the driver's class right now: position, driver, iRating, best and last lap, gap "
                        "to the driver (negative = ahead), who is in the pits; plus the fastest rival lap recorded on "
                        "this car/track (kept between sessions). Per-corner rival numbers are in corner_data.",
              {"type": "object", "properties": {}})
        async def rivals(args):
            rv = coach.tel.rival
            return _ok(json.dumps({"standings": coach.tel.standings()[:30], "fastest_recorded_rival_lap":
                                   rv and {"driver": rv["driver"], "lap_s": round(rv["lap"], 3),
                                           "set": rv["when"]}}, ensure_ascii=False))

        @tool("lap_summary", "Lap times of this session and, for the last lap, time lost per corner vs the "
                             "reference, biggest first.", {"type": "object", "properties": {}})
        async def lap_summary(args):
            last = {}
            for b in coach.tel.history:
                last[b["id"]] = b
            worst = sorted(last.values(), key=lambda b: -b["loss_s"])[:6]
            return _ok(json.dumps({"laps": coach.tel.laps[-12:], "ref_lap_s": coach.tel.ref_time,
                                   "corners_by_loss": [{"c": b["c"], "loss_s": b["loss_s"],
                                                        "worst_phase": b["worst_phase"]} for b in worst]},
                                  ensure_ascii=False))

        @tool("set_rules", "Change how the engineer behaves. Pass only what changes. mode: coach (cues before "
                           "corners where he loses time) | guide (a cue before every corner, for learning a "
                           "track) | quiet (answers only). verbosity: short | normal | detailed. mute_corners / "
                           "focus_corners: full new lists of corner ids. quiet_minutes: no proactive speech "
                           "for N minutes (0 cancels). address_word: if non-empty, only phrases containing it "
                           "are answered.",
              {"type": "object", "properties": {
                  "mode": {"type": "string", "enum": ["coach", "guide", "quiet"]},
                  "verbosity": {"type": "string", "enum": ["short", "normal", "detailed"]},
                  "mute_corners": {"type": "array", "items": {"type": "string"}},
                  "focus_corners": {"type": "array", "items": {"type": "string"}},
                  "quiet_minutes": {"type": "number"}, "address_word": {"type": "string"}}})
        async def set_rules(args):
            r = load_rules()
            for k in ("mode", "verbosity", "address_word"):
                if k in args:
                    r[k] = args[k]
            for k in ("mute_corners", "focus_corners"):
                if k in args:
                    r[k] = [str(c).upper() for c in args[k]]
            if "quiet_minutes" in args:
                r["mute_until"] = int(time.time() + 60 * args["quiet_minutes"]) if args["quiet_minutes"] else 0
            RULES.write_text(json.dumps(r, ensure_ascii=False, indent=2), encoding="utf-8")
            coach._apply_rules(r)
            note = ""
            if r["mode"] == "guide" and coach.tel.ref is None:
                note = " | guide mode needs one clean lap first: there is no reference lap for this car/track yet"
            return _ok("rules now: " + json.dumps(r, ensure_ascii=False) + note)

        @tool("name_corner", "Save the name the driver uses for a corner (shown in CORNERS and in cues).",
              {"type": "object", "properties": {"corner": {"type": "string"}, "name": {"type": "string"}},
               "required": ["corner", "name"]})
        async def name_corner(args):
            return _ok(coach._edit_corner(args["corner"], "name", args["name"]))

        @tool("add_marker", "Save the driver's own visual reference for a corner (e.g. 'brake at the 100 board'). "
                            "It is used in guide cues. Omit corner to use the corner he is in or just left.",
              {"type": "object", "properties": {"corner": {"type": "string"}, "marker": {"type": "string"}},
               "required": ["marker"]})
        async def add_marker(args):
            cid = args.get("corner")
            if not cid:
                d = coach.tel.snap.get("dist") or 0
                c = coach.tel.corner_at(d) or next((c for c in reversed(coach.tel.corners) if c["end"] < d), None)
                cid = c["id"] if c else None
            if not cid:
                return _ok("no corner known at this position; ask which corner")
            return _ok(coach._edit_corner(cid, "marker", args["marker"]))

        @tool("telemetry", "Read ANY live iRacing variable (everything the sim's SDK exposes: tyres, temperatures, "
                           "pressures, brake bias, TC/ABS settings, weather, flags, pit service, per-car arrays "
                           "CarIdx*...). Pass names = exact variable names to get current values, or search = "
                           "words to find variable names with units and descriptions (empty search lists all).",
              {"type": "object", "properties": {"names": {"type": "array", "items": {"type": "string"}},
                                                "search": {"type": "string"}}})
        async def telemetry(args):
            if args.get("names"):
                return _ok(json.dumps(coach.tel.var_read(args["names"]), ensure_ascii=False, default=str)[:9000])
            return _ok(coach.tel.var_search(args.get("search", "")))

        @tool("session_info", "Read the sim's session data: section = WeekendInfo (track, weather, rules), "
                              "SessionInfo (sessions, results, fastest laps), DriverInfo (all drivers, cars, "
                              "iRating, tyre compounds), CarSetup (the driver's current setup), SplitTimeInfo (sectors), "
                              "QualifyResultsInfo, RadioInfo, CameraInfo. path narrows it, dot-separated, list "
                              "indexes as numbers, e.g. section=SessionInfo path=Sessions.2.ResultsPositions.",
              {"type": "object", "properties": {"section": {"type": "string"}, "path": {"type": "string"}},
               "required": ["section"]})
        async def session_info(args):
            return _ok(coach.tel.info(args.get("section", ""), args.get("path", "")))

        @tool("incident", "What happened around the driver in a crash or contact: for each recent incident (and for "
                          "the last seconds right now) the cars near him second by second - distance ahead/"
                          "behind, their speed, who went off track - plus his own speed. Use it when he asks "
                          "what happened / who hit him. seconds_ago: look at a moment that far back (max 40) "
                          "instead of the recorded incidents.",
              {"type": "object", "properties": {"seconds_ago": {"type": "number"}}})
        async def incident(args):
            tel, now = coach.tel, time.time()
            if args.get("seconds_ago") and tel._trace:
                reps = [tel.incident_report(tel._trace[-1][0] - min(float(args["seconds_ago"]), 40))]
            else:
                reps = [dict({k: v for k, v in r.items() if k != "wall"}, seconds_ago=round(now - r["wall"]))
                        for r in tel.incidents[-2:]]
                if tel._inc_pend or not reps:                 # it has just happened: not frozen yet
                    reps.append(dict(tel.incident_report() or {"note": "no position data yet"},
                                     seconds_ago="last 12 s, live"))
            return _ok(json.dumps([r for r in reps if r], ensure_ascii=False, default=str)[:14000])

        @tool("shutdown", "Switch yourself off completely (the whole voice bridge exits; the driver has to start it "
                          "again from the PC). Only when he clearly asks you to turn off / shut down / "
                          "вимкнись / зупинись зовсім - not for 'be quiet' (that is set_rules). Say goodbye in "
                          "a few words first, then call this.", {"type": "object", "properties": {}})
        async def shutdown(args):
            log.info("shutdown requested by voice")

            def bye():
                import os
                import subprocess
                subprocess.Popen(["taskkill", "/F", "/T", "/PID", str(os.getpid())],   # with the CLI children
                                 creationflags=0x08000000)
            coach.loop.call_later(4.0, bye)                    # let the goodbye finish playing
            return _ok("shutting down in 4 seconds")

        return [pit, corner_data, lap_summary, rivals, incident, telemetry, shutdown, session_info, set_rules, name_corner,
                add_marker]

    def _edit_corner(self, cid, field, value):
        cid = cid.upper()
        for c in self.tel.corners:
            if c["id"] == cid:
                c[field] = value
                self.tel.save_map()
                self._corners_sent = None
                return "saved: %s %s = %s" % (cid, field, value)
        return "unknown corner %s; known: %s" % (cid, ", ".join(c["id"] for c in self.tel.corners) or "none yet")

    # ------------------------------------------------------------------ rules
    def _apply_rules(self, r):
        old_mode = self.rules.get("mode")
        self.rules = r
        if r["mode"] != old_mode:
            self.clips = {k: c for k, c in self.clips.items() if not c.persistent}
            if r["mode"] == "guide":
                self.cue_q.put_nowait(("guide", None))
        for cid in r["mute_corners"]:
            self.clips.pop(cid, None)

    def _watch_rules(self):
        try:
            m = RULES.stat().st_mtime
        except OSError:
            return
        if m != self._rules_mtime:
            self._rules_mtime = m
            self._apply_rules(load_rules())

    def proactive_on(self):
        return (CFG.get("proactive", True) and self.rules["mode"] != "quiet"
                and time.time() >= self.rules.get("mute_until", 0))

    # ------------------------------------------------------------------ reactive: the driver speaks
    def on_phrase(self, text, lang):
        self.stats["heard"] += 1
        words = re.findall(r"\w+", text)
        aw = (self.rules.get("address_word") or "").lower()
        if (len(words) < 2 and not ALWAYS_PASS.search(text)) or (aw and aw not in text.lower()) \
                or (self.mouth and self.mouth.heard_self(text)):
            self.stats["filtered"] += 1
            log.info("heard, filtered out: %s", text)
            return
        asyncio.create_task(self._radio_turn(text, lang))

    def on_partial(self, text):
        if CFG.get("barge_in") and self.mouth and self.mouth.speaking and len(text.split()) >= 2:
            self.mouth.stop()

    async def _radio_turn(self, text, lang):
        state = self.tel.state()
        state["rules"] = {k: v for k, v in self.rules.items() if v != DEFAULT_RULES.get(k)} or "defaults"
        prompt = 'DRIVER[%s]: "%s"\nSTATE: %s' % (lang, text.replace('"', "'"), json.dumps(state, ensure_ascii=False))
        sig = json.dumps(self.tel.corner_list(), ensure_ascii=False)
        if sig != self._corners_sent and self.tel.corners:
            self._corners_sent = sig
            prompt += "\nCORNERS: " + sig
        prompt += self._notebook()
        sink = SpeechSink(self.mouth, lang)
        log.info("DRIVER[%s]: %s", lang, text)
        try:
            out = await self.radio.ask(prompt, sink)
        except Exception as e:
            log.error("radio turn failed: %s", e)
            return
        spoken = " ".join(sink.said)
        if spoken:
            # Cues follow the language the driver talks to the engineer in. A stray "Thank you" or a phrase meant for
            # other drivers must not flip them: the configured language comes back on any answered phrase, any other
            # language needs a real sentence that the engineer answered.
            if lang != self.lang and (lang == LANG or len(re.findall(r"\w+", text)) >= 4):
                log.info("cue language -> %s", lang)
                self.lang = lang
                self.clips = {k: c for k, c in self.clips.items() if c.lang == lang}
            self.stats["answered"] += 1
            self.journal.append("DRIVER: %s | ENGINEER: %s" % (text, spoken))
            log.info("ENGINEER: %s", spoken)
        else:
            self.stats["silent"] += 1
            log.info("ENGINEER: <silent>")
        self.tel.reload_map()

    # ------------------------------------------------------------------ the engineer's own notebook
    def _note_files(self):
        """Files the engineer keeps itself, in its working folder: one about the driver, one per car+track."""
        files = [("driver.md", ENGINEER / "driver.md")]
        if self.tel.key:
            files.append(("tracks/%s.md" % self.tel.key, ENGINEER / "tracks" / (self.tel.key + ".md")))
        return files

    def _notebook(self, force=False) -> str:
        """NOTEBOOK block for a prompt - only when the notes or the car/track changed since it was last sent."""
        parts, sig = [], []
        for name, path in self._note_files():
            try:
                txt, mt = path.read_text(encoding="utf-8-sig").strip(), path.stat().st_mtime
            except OSError:
                txt, mt = "", 0
            sig.append((name, mt))
            parts.append("--- %s%s\n%s" % (name, "" if txt else " (does not exist yet)", txt[-4000:]))
        if sig == self._notes_sent and not force:
            return ""
        self._notes_sent = sig
        return "\nNOTEBOOK (your own notes, read and written by you):\n" + "\n".join(parts)

    def _track_notes(self) -> str:
        try:
            return (ENGINEER / "tracks" / (self.tel.key + ".md")).read_text(encoding="utf-8-sig").strip()[-1500:]
        except (OSError, TypeError):
            return ""

    # ------------------------------------------------------------------ proactive: cues
    def _session_evt(self):
        self.clips.clear()
        self._corners_sent = None
        if self.rules["mode"] == "guide":
            self.cue_q.put_nowait(("guide", None))

    def _corner_evt(self, blk):
        cid = blk["id"]
        old = self.clips.get(cid)
        if old and not old.persistent:
            del self.clips[cid]
        if not self.proactive_on() or self.rules["mode"] != "coach" or cid in self.rules["mute_corners"]:
            return
        prev, self._prev_loss[cid] = self._prev_loss.get(cid), blk["loss_s"]
        thr = CFG.get("min_loss_s", 0.12)
        # a good pass is worth a word too: clearly faster than his best, or a corner he just fixed
        if CFG.get("after_corner", True) and not blk.get("off_track") and time.time() - self._praise_t > 25 and (
                blk["loss_s"] <= -0.10 or (prev is not None and prev >= thr + 0.08 and blk["loss_s"] <= 0.03)):
            self._praise_t = time.time()
            self.cue_q.put_nowait(("after", dict(blk, good=True, was_loss_s=prev)))
            return
        if blk["loss_s"] >= CFG.get("min_loss_s", 0.12) or cid in self.rules["focus_corners"]:
            self.cue_q.put_nowait(("coach", blk))
            if CFG.get("after_corner", True):                # right away: what went wrong in the corner just driven
                self.cue_q.put_nowait(("after", blk))

    def _finish_evt(self):
        log.info("race finished: debrief")
        self.clips.clear()
        st = self.tel.state()
        st["laps"] = self.tel.laps[-30:]
        asyncio.create_task(self.radio.ask(
            "SYSTEM: the driver has just taken the chequered flag - the race is over. Speak to him now, in %s: a "
            "debrief of three or four short sentences - finishing position, his best lap, incidents, one thing "
            "he did well and one thing to work on next time. Call `rivals` and `lap_summary` first for the "
            "facts; use only numbers you have. Afterwards add two or three lines about this race to the track "
            "notes file in your notebook (date, result, best lap, what to work on).\nSTATE: %s%s" % (
                LANG_NAMES.get(self.lang, self.lang), json.dumps(st, ensure_ascii=False), self._notebook(True)),
            SpeechSink(self.mouth, self.lang)))

    def _lap_evt(self, lap):
        self.played_lap = 0
        if lap.get("new_ref") and self.rules["mode"] == "guide":
            self.cue_q.put_nowait(("guide", None))
        fpl, left, fuel = self.tel.fuel_per_lap(), self.tel.laps_left(), self.tel.snap.get("fuel")
        if self.proactive_on() and fpl and left and fuel is not None and fuel / fpl < left \
                and lap["lap"] - self._fuel_warn_lap >= 5 and "race" in self.tel.session_type().lower():
            self._fuel_warn_lap = lap["lap"]
            self.cue_q.put_nowait(("strategy", {"c": "FUEL", "id": "FUEL", "fuel_laps": round(fuel / fpl, 1),
                                                "laps_left": left, "fuel_per_lap_l": round(fpl, 2),
                                                "fuel_short_by_l": round(fpl * left - fuel, 1)}))

    def _max_words(self, c, focus=False):
        """Words that fit on the straight before corner c at reference pace."""
        tel = self.tel
        if tel.ref is None:
            return 0
        i = tel.corners.index(c)
        prev_end = tel.corners[i - 1]["end"] if i else tel.ref["x0"]
        target = (tel.ref_metrics.get(c["id"]) or {}).get("brake_on_m") or c["start"]
        x0, n = tel.ref["x0"], len(tel.ref["x"])
        a, b = min(max(prev_end - x0, 0), n - 1), min(max(target - x0, 0), n - 1)
        window = float(tel.ref["t"][b] - tel.ref["t"][a]) if b > a else 0.0
        if i == 0:
            window = max(window, 6.0)                       # start/finish straight continues from last lap
        rate = 2.5 if self.lang == "en" else 2.0
        return int(max(0, min((window - 2.5) * rate, 18 if focus else 12)))

    async def run_writer(self):
        await self.writer.ready.wait()
        while True:
            items = [await self.cue_q.get()]
            while not self.cue_q.empty():
                items.append(self.cue_q.get_nowait())
            try:
                for mode in ("after", "guide", "strategy", "coach"):
                    batch = [b for m, b in items if m == mode]
                    if batch:
                        await self._write(mode, batch)
            except Exception:
                log.exception("writer batch failed")

    async def _write(self, mode, batch):
        tel, lang = self.tel, self.lang
        by_id = {c["id"]: c for c in tel.corners}
        data, src = [], {}
        if mode == "guide":
            if tel.ref is None:
                return
            for c in tel.corners:
                ref = tel.ref_metrics.get(c["id"])
                if ref and not c.get("flat") and c["id"] not in self.rules["mute_corners"]:
                    d = an.guide_line(c, ref)
                    d["max_words"] = self._max_words(c, True)
                    if d["max_words"] >= 3:
                        d["id"] = c["id"]
                        data.append(d)
        elif mode == "strategy":
            for b in batch[-1:]:
                data.append(dict(b, max_words=12))
        elif mode == "after":
            b = max(batch, key=lambda b: abs(b["loss_s"]))     # one remark: the biggest swing of this bunch
            dist = tel.snap.get("dist") or 0                  # words that fit before the next braking point
            tgt = next((x for x in ((tel.ref_metrics.get(c["id"]) or {}).get("brake_on_m") or c["start"]
                                    for c in tel.corners if not c.get("flat")) if x > dist), None)
            t = tel.time_to(tgt) if tgt else 8.0
            mw = int(min(((t or 0) - 2.2) * 2.0, 8))          # ~1.5 s to write and voice it, 2 words/s
            if mw < 3:
                return
            data.append(dict(b, id="AFTER", max_words=mw))
        else:
            for b in {b["id"]: b for b in batch}.values():   # newest pass per corner
                c = by_id.get(b["id"])
                if c is None or b["id"] in self.rules["mute_corners"]:
                    continue
                focus = b["id"] in self.rules["focus_corners"]
                mw = self._max_words(c, focus)
                if mw >= 3:
                    data.append(dict(b, max_words=mw, focus=focus))
        if not data:
            return
        for d in data:
            src[d["id"]] = json.dumps(d, ensure_ascii=False)
        prompt = "LANG: %s\nMODE: %s\nRULES: %s\nPREFS: %s\nTRACK NOTES: %s\nRADIO: %s\nDATA:\n%s" % (
            lang, mode, json.dumps(self.rules, ensure_ascii=False),
            " ".join(l for l in PREFS.read_text(encoding="utf-8").splitlines() if l.startswith("-")) or "-",
            self._track_notes().replace("\n", " | ") or "-",
            " || ".join(self.journal) or "-", "\n".join(src.values()))
        out = await self.writer.ask(prompt)
        for line in out.splitlines():
            line = line.strip()
            if not line.startswith("{"):
                continue
            try:
                cue = json.loads(line)
            except ValueError:
                continue
            cid, text = cue.get("id"), (cue.get("text") or "").strip()
            if not text or cue.get("skip") or cid not in src:
                continue
            bad = [n for n in re.findall(r"\d+", text) if len(n) >= 2 and n not in src[cid]]
            if bad:                                           # a number that is not in the data: drop the cue
                log.warning("cue for %s dropped, numbers %s not in data: %s", cid, bad, text)
                continue
            try:
                pcm = await self.mouth.render(text, lang) if self.mouth else b"\0" * 48000
            except Exception as e:
                log.error("cue render failed: %s", e)
                continue
            self.clips[cid] = Clip(cid, text, pcm, lang, persistent=mode == "guide",
                                   anywhere=mode in ("strategy", "after"),
                                   until=time.time() + 8 if mode == "after" else 0.0)
            log.info("cue ready %s (%.1fs): %s", cid, self.clips[cid].dur, text)

    async def run_scheduler(self):
        """20 Hz: release a cached cue so that it ends before the braking point, or not at all."""
        while True:
            await asyncio.sleep(0.05)
            self._watch_rules()
            if not self.clips or not self.proactive_on():
                continue
            tel, now = self.tel, time.time()
            if tel.gate() or self.radio.busy or (self.mouth and self.mouth.speaking) \
                    or now - self.last_proactive < 2.0 or (self.mouth and now - self.mouth.last_end < 2.0):
                continue
            dist = tel.snap.get("dist") or 0
            margin = 2.0 if self.rules["mode"] == "guide" else 1.0
            nxt = next((c for c in tel.corners if ((tel.ref_metrics.get(c["id"]) or {}).get("brake_on_m")
                                                   or c["start"]) > dist), None)
            for k in [k for k, c in self.clips.items() if c.until and now > c.until]:
                del self.clips[k]
            if nxt is None:                                   # past the last braking point: run to the line
                t, clip = 99.0, None
            else:
                target = (tel.ref_metrics.get(nxt["id"]) or {}).get("brake_on_m") or nxt["start"]
                t = tel.time_to(target)
                if t is None:
                    continue
                clip = self.clips.get(nxt["id"])
            if clip and clip.dur + 0.5 <= t <= clip.dur + margin + 0.6:
                limit = CFG.get("max_cues_per_lap", 3)
                if clip.persistent or nxt["id"] in self.rules["focus_corners"] or self.played_lap < limit:
                    self._release(clip)
                continue
            strat = next((c for c in self.clips.values() if c.anywhere), None)
            if strat and t >= strat.dur + (0.6 if strat.until else 2.0) and not (clip and t <= clip.dur + margin + 3.0):
                self._release(strat)

    def _release(self, clip: Clip):
        log.info("cue play %s: %s", clip.cid, clip.text)
        if self.mouth:
            self.mouth.play(clip.pcm, clip.text)
        self.last_proactive = time.time()
        if not clip.anywhere:
            self.played_lap += 1
        self.stats["cues"] += 1
        self.journal.append("CUE before %s: %s" % (clip.cid, clip.text))
        if not clip.persistent:
            self.clips.pop(clip.cid, None)

    async def warm_up(self):
        await asyncio.gather(self.radio.ready.wait(), self.writer.ready.wait())
        await asyncio.gather(
            self.radio.ask('DRIVER[en]: "(system check, not the driver - reply <silent/>)"\nSTATE: {}'),
            self.writer.ask("LANG: en\nMODE: coach\nRULES: {}\nPREFS: -\nRADIO: -\nDATA:\n"
                            '{"c":"T0","id":"T0","max_words":0,"note":"system check, skip"}'))
        log.info("sessions warm")
        st = self.tel.state()
        await self.radio.ask("SYSTEM: you have just come online. Greet the driver in %s in one short sentence "
                             "so he knows you are on the radio; if STATE has a reference lap or a rival lap, "
                             "you may mention it in a few words.\nSTATE: " % LANG_NAMES.get(LANG, LANG) + json.dumps(st, ensure_ascii=False)
                             + self._notebook(True),
                             SpeechSink(self.mouth, LANG))
