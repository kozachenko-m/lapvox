"""Silent round trip through ElevenLabs: text -> TTS (PCM, not played) -> realtime STT -> text.

  python tests/cloud_check.py            checks Ukrainian and English, no sound, no microphone
"""
import asyncio
import base64
import ctypes
import json
import sys
import time
from pathlib import Path
from urllib.parse import urlencode

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
ctypes.windll.kernel32.SetPriorityClass(ctypes.windll.kernel32.GetCurrentProcess(), 0x40)
sys.stdout.reconfigure(encoding="utf-8")

import httpx
import numpy as np
import websockets

from bridge.config import CFG, ELEVEN_KEY

PHRASES = [("uk", "Скільки пального лишилось на дванадцять кіл? Гальмуй раніше перед шпилькою."),
           ("en", "Box this lap, box this lap. What's my gap to the car behind?")]


async def tts(text, lang):
    url = "https://api.elevenlabs.io/v1/text-to-speech/%s/stream?output_format=pcm_24000" % CFG["voices"][lang]
    t0, first, out = time.time(), None, bytearray()
    async with httpx.AsyncClient(timeout=30, headers={"xi-api-key": ELEVEN_KEY}) as c:
        async with c.stream("POST", url, json={"text": text, "model_id": CFG["tts_model_live"],
                                               "language_code": lang}) as r:
            if r.status_code != 200:
                raise RuntimeError("TTS %s %s" % (r.status_code, (await r.aread())[:300]))
            async for chunk in r.aiter_bytes():
                first = first or time.time() - t0
                out += chunk
    return bytes(out[:len(out) & ~1]), first


async def stt(pcm24):
    a = np.frombuffer(pcm24, dtype=np.int16).astype(float)
    n = int(len(a) * 16000 / 24000)
    pcm16 = np.interp(np.arange(n) * 1.5, np.arange(len(a)), a).astype(np.int16).tobytes()
    q = {"model_id": CFG["stt_model"], "audio_format": "pcm_16000", "commit_strategy": "vad",
         "vad_silence_threshold_secs": CFG["stt_silence_secs"], "include_language_detection": "true"}
    url = "wss://api.elevenlabs.io/v1/speech-to-text/realtime?" + urlencode(q) + "".join(
        "&" + urlencode({"keyterms": k}) for k in CFG.get("stt_keyterms", []))
    got = []
    async with websockets.connect(url, additional_headers={"xi-api-key": ELEVEN_KEY}) as ws:
        async def send():
            data = pcm16 + b"\0" * 3200 * 25                       # 2.5 s of silence so the VAD commits
            for i in range(0, len(data), 3200):
                await ws.send(json.dumps({"message_type": "input_audio_chunk", "commit": False,
                                          "sample_rate": 16000,
                                          "audio_base_64": base64.b64encode(data[i:i + 3200]).decode()}))
                await asyncio.sleep(0.1)
            return time.time()
        task = asyncio.create_task(send())
        speech_end = time.time() + len(pcm16) / 32000
        try:
            while True:
                m = json.loads(await asyncio.wait_for(ws.recv(), 6))
                k = m.get("message_type")
                if k == "committed_transcript_with_timestamps" and m.get("text"):
                    got.append((m["text"], m.get("language_code"), round(time.time() - speech_end, 2)))
                elif k not in ("session_started", "partial_transcript", "committed_transcript"):
                    got.append((k, m.get("error"), None))
                if task.done() and got:
                    break
        except asyncio.TimeoutError:
            pass
        task.cancel()
    return got


async def main():
    for lang, text in PHRASES:
        pcm, first = await tts(text, lang)
        print("[%s] TTS ok: %.1f s of audio, first bytes after %.2f s" % (lang, len(pcm) / 48000, first))
        for item in await stt(pcm):
            print("     STT:", item)

asyncio.run(main())
