"""Voice in and out, both through ElevenLabs.

Ears  : microphone -> Scribe realtime WebSocket (server VAD commits each phrase) -> (text, language).
Mouth : text -> streaming TTS (raw PCM) -> one output stream. Live sentences and cached clips share it.
Half duplex by default: while the engineer speaks the microphone is replaced by silence, so he never
hears himself. With "barge_in": true (closed headphones) speech from the driver stops playback instead.
"""
import asyncio
import base64
import json
import queue
import re
import threading
import time
from urllib.parse import urlencode

import httpx
import numpy as np
import sounddevice as sd
import websockets

from .config import CFG, ELEVEN_KEY, LANG, log

API = "https://api.elevenlabs.io"
OUT_RATE = 24000
IN_RATE = 16000
CYR = re.compile(r"[а-яіїєґ]", re.I)


def find_device(name, kind):
    """Device index by case-insensitive substring of its name; None = system default."""
    if name is None or isinstance(name, int):
        return name
    for i, d in enumerate(sd.query_devices()):
        if name.lower() in d["name"].lower() and d["max_%s_channels" % kind] > 0:
            return i
    log.warning("audio device %r not found, using default", name)
    return None


ISO3 = {"eng": "en", "ukr": "uk", "deu": "de", "fra": "fr", "spa": "es", "ita": "it", "por": "pt", "pol": "pl",
        "nld": "nl", "rus": "ru"}


def norm_lang(code, text) -> str:
    """Language of a phrase, limited to the languages that have a voice in config."""
    voices = CFG["voices"]
    code = (code or "").lower()
    code = ISO3.get(code, code[:2])
    if CYR.search(text or ""):                           # e.g. Ukrainian mis-detected as Russian
        return "uk" if "uk" in voices else LANG
    if code in voices and code != "uk":
        return code
    return "en" if "en" in voices else LANG              # Latin text while STT is pinned to another language


class Mouth:
    def __init__(self):
        self._q: queue.Queue = queue.Queue()
        self._epoch = 0
        self._playing_until = 0.0
        self._writing = False
        self.last_end = 0.0
        self.recent: list[tuple[float, str]] = []      # (time, text) of what was said, for the echo filter
        self._http = httpx.AsyncClient(timeout=httpx.Timeout(20.0, connect=5.0),
                                       headers={"xi-api-key": ELEVEN_KEY})
        self._say_q: asyncio.Queue = asyncio.Queue()
        self._stream = sd.RawOutputStream(samplerate=OUT_RATE, channels=1, dtype="int16",
                                          device=find_device(CFG.get("output_device"), "output"),
                                          latency="low")
        self._stream.start()
        threading.Thread(target=self._pump, name="audio-out", daemon=True).start()

    # ---- playback thread
    def _pump(self):
        gain = float(CFG.get("output_gain", 1.0))
        while True:
            epoch, pcm = self._q.get()
            if epoch != self._epoch or not pcm:
                continue
            if gain != 1.0:
                pcm = np.clip(np.frombuffer(pcm, dtype=np.int16) * gain, -32768, 32767).astype(np.int16).tobytes()
            self._writing = True
            try:
                for i in range(0, len(pcm), 4800):         # 100 ms slices so stop() takes effect quickly
                    if epoch != self._epoch:
                        break
                    self._stream.write(pcm[i:i + 4800])
            except Exception:
                log.exception("audio output failed")
            self._writing = False
            self.last_end = time.time()

    @property
    def speaking(self) -> bool:
        return self._writing or not self._q.empty() or self._busy > 0 or time.time() - self.last_end < 0.35

    _busy = 0

    def stop(self):
        """Barge-in: drop everything queued and cut the current sound."""
        self._epoch += 1
        while not self._say_q.empty():
            self._say_q.get_nowait()

    # ---- TTS
    async def _tts(self, text, lang, model):
        voice = CFG["voices"].get(lang) or CFG["voices"].get(LANG) or next(iter(CFG["voices"].values()))     # native voice for each language
        url = "%s/v1/text-to-speech/%s/stream?output_format=pcm_%d" % (API, voice, OUT_RATE)
        body = {"text": text, "model_id": model, "language_code": lang,
                "voice_settings": {"speed": CFG.get("tts_speed", 1.0)}}
        async with self._http.stream("POST", url, json=body) as r:
            if r.status_code != 200:
                raise RuntimeError("TTS %s: %s" % (r.status_code, (await r.aread())[:300]))
            odd = b""
            async for chunk in r.aiter_bytes():
                chunk = odd + chunk
                odd = chunk[len(chunk) & ~1:]
                if len(chunk) > 1:
                    yield chunk[:len(chunk) & ~1]

    async def render(self, text, lang) -> bytes:
        """Full clip for the cache; its exact duration is len / 2 / OUT_RATE."""
        out = bytearray()
        async for chunk in self._tts(text, lang, CFG["tts_model_clip"]):
            out += chunk
        return bytes(out)

    def play(self, pcm: bytes, text=""):
        self._q.put((self._epoch, pcm))
        self._remember(text)

    def say(self, text, lang):
        """Queue a live sentence; sentences play in the order they were queued."""
        self._busy += 1
        self._say_q.put_nowait((self._epoch, text, lang))
        self._remember(text)

    def _remember(self, text):
        if text:
            self.recent.append((time.time(), text))
            del self.recent[:-12]

    async def run(self):
        while True:
            epoch, text, lang = await self._say_q.get()
            try:
                if epoch == self._epoch:
                    t0 = time.time()
                    first = True
                    async for chunk in self._tts(text, lang, CFG["tts_model_live"]):
                        if first:
                            log.info("tts first audio %.2fs: %s", time.time() - t0, text)
                            first = False
                        self._q.put((epoch, chunk))
            except Exception as e:
                log.error("tts failed: %s", e)
            finally:
                self._busy -= 1

    def heard_self(self, text) -> bool:
        """True when a transcript is (mostly) the engineer's own recent speech picked up by the mic."""
        words = set(re.findall(r"\w+", text.lower()))
        if not words:
            return False
        now = time.time()
        for t, said in self.recent:
            if now - t < 15:
                sw = set(re.findall(r"\w+", said.lower()))
                if sw and len(words & sw) / len(words) >= 0.7:
                    return True
        return False


class Ears:
    def __init__(self, mouth: Mouth, on_phrase, on_partial=None):
        self.mouth, self.on_phrase, self.on_partial = mouth, on_phrase, on_partial
        self.enabled = True
        self._q: asyncio.Queue = asyncio.Queue()
        self._pending = None
        self.ptt = None                         # push to talk: the microphone is live only while a button is held
        if CFG.get("talk_mode") == "ptt" and CFG.get("ptt_button") is not None:
            from .buttons import PushToTalk
            self.ptt = PushToTalk(CFG.get("ptt_guid", ""), CFG.get("ptt_device", ""), CFG["ptt_button"])
            log.info("push to talk on %s, button %d", self.ptt.device, self.ptt.button + 1)

    def _mic(self, loop):
        def cb(indata, frames, t, status):
            loop.call_soon_threadsafe(self._q.put_nowait, bytes(indata))
        stream = sd.RawInputStream(samplerate=IN_RATE, channels=1, dtype="int16", blocksize=IN_RATE // 10,
                                   device=find_device(CFG.get("input_device"), "input"), callback=cb)
        stream.start()
        return stream

    async def run(self):
        loop = asyncio.get_running_loop()
        mic = self._mic(loop)
        q = {"model_id": CFG["stt_model"], "audio_format": "pcm_%d" % IN_RATE, "commit_strategy": "vad",
             "vad_silence_threshold_secs": CFG.get("stt_silence_secs", 0.6), "include_language_detection": "true"}
        if CFG.get("stt_language"):                          # auto-detect drifts (Ukrainian heard as Portuguese)
            q["language_code"] = CFG["stt_language"]
        url = "wss://api.elevenlabs.io/v1/speech-to-text/realtime?" + urlencode(q) + "".join(
            "&" + urlencode({"keyterms": k}) for k in CFG.get("stt_keyterms", []))
        silence = base64.b64encode(b"\0" * (IN_RATE // 10 * 2)).decode()
        backoff = 1.0
        try:
            while True:
                try:
                    async with websockets.connect(url, additional_headers={"xi-api-key": ELEVEN_KEY},
                                                  max_size=2 ** 22) as ws:
                        log.info("STT connected (%s)", CFG["stt_model"])
                        backoff = 1.0
                        t_conn = self._rx_t = time.time()
                        self._loud, self._partial = 0, ("", t_conn)
                        recv = asyncio.create_task(self._recv(ws))
                        was_talking = False
                        try:
                            while not recv.done():
                                chunk = await self._q.get()
                                while self._q.qsize() > 30:            # never fall behind real time
                                    chunk = self._q.get_nowait()
                                muted = not self.enabled or (self.mouth.speaking and not CFG.get("barge_in"))
                                talking = self.ptt.open if self.ptt else True
                                if self.ptt:                           # the button decides, even over the engineer
                                    muted = not self.enabled or not talking
                                now = time.time()
                                pk = max(abs(v) for v in memoryview(chunk).cast("h")[::8]) if chunk else 0
                                self._peak = max(self._peak, pk)
                                if now - self._lvl_t > 30:
                                    log.info("mic peak %d (last 30 s), partial=%r", self._peak, self._partial[0][:60])
                                    self._lvl_t, self._peak = now, 0
                                # background noise can keep the server VAD from ever closing a phrase: close it
                                # ourselves once the partial text has stopped changing
                                # the link can go deaf without closing: audio goes out, nothing comes back
                                if not muted and pk > 1500:
                                    self._loud += 1
                                if self._loud >= 30 and now - self._rx_t > 6 and now - t_conn > 20:
                                    raise RuntimeError("no reply to %.0f s of speech-level audio" % (self._loud / 10))
                                if now - t_conn > 240 and not self._partial[0] and pk < 300 and not self._pending:
                                    log.info("STT periodic reconnect")
                                    break
                                force = bool(CFG.get("stt_force_commit")) and bool(self._partial[0]) \
                                    and now - self._partial[1] > 3.0
                                if self.ptt and was_talking and not talking and self._partial[0]:
                                    force = True                       # button released: that was the phrase
                                was_talking = talking
                                if force:
                                    log.info("STT forced commit: %s", self._partial[0])
                                    self._partial = ("", now)
                                await ws.send(json.dumps({
                                    "message_type": "input_audio_chunk", "commit": force, "sample_rate": IN_RATE,
                                    "audio_base_64": silence if muted else base64.b64encode(chunk).decode()}))
                            if recv.done():
                                recv.result()
                        finally:
                            recv.cancel()
                except asyncio.CancelledError:
                    raise
                except Exception as e:
                    log.warning("STT link lost: %s; retry in %.0fs", e, backoff)
                    await asyncio.sleep(backoff)
                    backoff = min(backoff * 2, 20.0)
        finally:
            mic.stop()
            mic.close()

    async def _recv(self, ws):
        async for raw in ws:
            m = json.loads(raw)
            kind = m.get("message_type")
            self._rx_t, self._loud = time.time(), 0
            if kind == "partial_transcript":
                txt = (m.get("text") or "").strip()
                if txt != self._partial[0]:
                    self._partial = (txt, time.time())
                if txt and self.on_partial:
                    self.on_partial(txt)
            elif kind == "committed_transcript":
                self._partial = ("", time.time())
                text = (m.get("text") or "").strip()
                if text:
                    self._flush()
                    self._pending = (text, asyncio.get_running_loop().call_later(1.5, self._flush))
            elif kind == "committed_transcript_with_timestamps":
                text = (m.get("text") or "").strip()
                if self._pending:
                    self._pending[1].cancel()
                    text = text or self._pending[0]
                    self._pending = None
                if text:
                    self._emit(text, norm_lang(m.get("language_code"), text))
            elif kind == "session_started":
                pass
            elif kind and (kind.endswith("error") or kind in (
                    "quota_exceeded", "rate_limited", "queue_overflow", "resource_exhausted", "unaccepted_terms",
                    "session_time_limit_exceeded", "invalid_request", "chunk_size_exceeded", "commit_throttled")):
                if kind == "session_time_limit_exceeded":
                    return                                   # reconnect quietly
                raise RuntimeError("%s: %s" % (kind, m.get("error")))

    def _flush(self):
        if self._pending:
            text, timer = self._pending
            timer.cancel()
            self._pending = None
            self._emit(text, norm_lang(None, text))

    _last = ("", 0.0)
    _partial = ("", 0.0)      # latest partial transcript and when it last changed
    _peak, _lvl_t = 0, 0.0
    _loud, _rx_t = 0, 0.0     # speech-level chunks sent since the server last said anything

    def _emit(self, text, lang):
        """One phrase reaches the engineer once, even though the server reports it in two messages."""
        if text == self._last[0] and time.time() - self._last[1] < 5:
            return
        self._last = (text, time.time())
        self.on_phrase(text, lang)
