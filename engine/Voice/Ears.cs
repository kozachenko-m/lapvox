using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace RaceEngineer.Engine.Voice;

/// <summary>
/// Microphone to ElevenLabs Scribe realtime (the server's VAD commits each phrase) to (text, language).
/// Half duplex by default: while the engineer speaks the microphone is replaced by silence, so he never
/// hears himself. With "barge_in": true (closed headphones) speech from the driver stops playback instead.
/// A local gate keeps the link closed while nobody speaks ("stt_gate"): ElevenLabs bills every second
/// of an open session, silence included, so audio leaves the PC only from just before a phrase until
/// shortly after it. With an open microphone a local voice detector decides; with push to talk, the button.
/// </summary>
public sealed class Ears
{
    private static readonly Regex Cyrillic = new("[а-яіїєґ]", RegexOptions.IgnoreCase);
    private static readonly Dictionary<string, string> Iso3 = new()
    {
        ["eng"] = "en", ["ukr"] = "uk", ["deu"] = "de", ["fra"] = "fr", ["spa"] = "es", ["ita"] = "it",
        ["por"] = "pt", ["pol"] = "pl", ["nld"] = "nl", ["rus"] = "ru",
    };
    private static readonly HashSet<string> Fatal = new()
    {
        "quota_exceeded", "rate_limited", "queue_overflow", "resource_exhausted", "unaccepted_terms",
        "session_time_limit_exceeded", "invalid_request", "chunk_size_exceeded", "commit_throttled",
    };

    private readonly Settings _cfg;
    private readonly Mouth? _mouth;
    private readonly Action<string, string> _onPhrase;
    private readonly Action<string>? _onPartial;
    private readonly Channel<byte[]> _mic = Channel.CreateUnbounded<byte[]>();
    private readonly PushToTalk? _ptt;                    // the microphone is live only while a button is held
    public bool Enabled { get; set; } = true;

    private (string Text, double At) _last = ("", 0), _partial = ("", 0);   // latest partial transcript and when it changed
    private (string Text, CancellationTokenSource Timer)? _pending;
    private int _peak, _loud;                             // speech-level chunks sent since the server last said anything
    private double _levelAt = Clock.Now, _rxAt;
    private SpeechDetector? _vad;                         // the gate of an open microphone
    private double _voiceAt, _commitAt;                   // last chunk with a voice in it; last commit we forced
    private float _speech;                                // highest probability of speech since the last level line
    private int _voiced;                                  // chunks in a row with a voice in them
    private int _sent;                                    // chunks streamed since the last level line in the log

    public Ears(Settings cfg, Mouth? mouth, Action<string, string> onPhrase, Action<string>? onPartial = null)
    {
        (_cfg, _mouth, _onPhrase, _onPartial) = (cfg, mouth, onPhrase, onPartial);
        if (cfg.Str("talk_mode") == "ptt" && cfg.IntOrNull("ptt_button") is { } button)
        {
            _ptt = new PushToTalk(cfg.Str("ptt_guid"), cfg.Str("ptt_device"), button);
            Log.Info($"push to talk on {_ptt.Device}, button {button + 1}");
        }
    }

    /// <summary>Language of a phrase, limited to the languages that have a voice in config.</summary>
    public static string NormLang(Settings cfg, string? code, string? text)
    {
        var voices = cfg.Voices;
        code = (code ?? "").ToLowerInvariant();
        code = Iso3.GetValueOrDefault(code, code.Length > 2 ? code[..2] : code);
        if (Cyrillic.IsMatch(text ?? "")) return voices.ContainsKey("uk") ? "uk" : cfg.Language;   // Ukrainian heard as Russian
        if (voices.ContainsKey(code) && code != "uk") return code;
        return voices.ContainsKey("en") ? "en" : cfg.Language;     // Latin text while STT is pinned to another language
    }

    public async Task Run(CancellationToken ct)
    {
        using var mic = new Microphone(_cfg.StrOrNull("input_device"), chunk => _mic.Writer.TryWrite(chunk));
        var query = new List<(string, string)>
        {
            ("model_id", _cfg.Str("stt_model", "scribe_v2_realtime")), ("audio_format", $"pcm_{Audio.InRate}"),
            ("commit_strategy", "vad"),
            ("vad_silence_threshold_secs", _cfg.Num("stt_silence_secs", 0.6).ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("include_language_detection", "true"),
        };
        if (_cfg.Str("stt_language") is { Length: > 0 } pinned) query.Add(("language_code", pinned));   // auto-detect drifts
        query.AddRange(_cfg.List("stt_keyterms").Select(k => ("keyterms", k)));
        var url = "wss://api.elevenlabs.io/v1/speech-to-text/realtime?" +
                  string.Join("&", query.Select(q => $"{q.Item1}={Uri.EscapeDataString(q.Item2)}"));
        var silence = Convert.ToBase64String(new byte[Audio.InRate / 10 * 2]);
        var backoff = 1.0;
        var gate = _cfg.Bool("stt_gate", true);
        var hold = _cfg.Num("stt_gate_hold_secs", 2.0);
        var lead = new Queue<byte[]>();                      // the half second before the gate opened: the start of the first word
        if (gate && _ptt is null)
        {
            try { _vad = new SpeechDetector(); }
            catch (Exception e)
            {
                Log.Warn($"voice detector did not load ({e.Message}): the microphone streams all the time");
                gate = false;
            }
        }
        if (gate) Log.Info("STT gate on: the link opens only while somebody speaks");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                lead.Clear();
                while (gate)
                {
                    var chunk = await _mic.Reader.ReadAsync(ct);
                    var h = Hear(chunk);
                    if (h.Muted)
                    {
                        lead.Clear();
                        continue;
                    }
                    lead.Enqueue(chunk);
                    while (lead.Count > 5) lead.Dequeue();
                    if (h.Voice) break;
                }
                using var ws = new ClientWebSocket();
                ws.Options.SetRequestHeader("xi-api-key", _cfg.ElevenKey);
                await ws.ConnectAsync(new Uri(url), ct);
                Log.Info($"STT connected ({_cfg.Str("stt_model", "scribe_v2_realtime")})");
                backoff = 1.0;
                var connectedAt = _rxAt = Clock.Now;
                (_loud, _partial) = (0, ("", connectedAt));
                using var linkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var recv = Receive(ws, linkCts.Token);
                var wasTalking = _ptt is not null && lead.Count > 0;
                Task Send(string audio, bool commit)
                {
                    _sent++;
                    var msg = new JsonObject
                    {
                        ["message_type"] = "input_audio_chunk", ["commit"] = commit, ["sample_rate"] = Audio.InRate,
                        ["audio_base_64"] = audio,
                    };
                    return ws.SendAsync(Encoding.UTF8.GetBytes(msg.ToJsonString()), WebSocketMessageType.Text, true, ct);
                }
                try
                {
                    foreach (var early in lead) await Send(Convert.ToBase64String(early), false);
                    while (!recv.IsCompleted)
                    {
                        var chunk = await _mic.Reader.ReadAsync(ct);
                        while (_mic.Reader.Count > 30 && _mic.Reader.TryRead(out var newer)) chunk = newer;   // never fall behind real time
                        var (muted, talking, pk, _) = Hear(chunk);
                        var now = Clock.Now;
                        // the link can go deaf without closing: audio goes out, nothing comes back
                        if (!muted && pk > 1500) _loud++;
                        if (_loud >= 30 && now - _rxAt > 6 && now - connectedAt > 20)
                            throw new InvalidOperationException($"no reply to {_loud / 10.0:0} s of speech-level audio");
                        if (now - connectedAt > 240 && _partial.Text == "" && pk < 300 && _pending is null)
                        {
                            Log.Info("STT periodic reconnect");
                            break;
                        }
                        // background noise can keep the server VAD from ever closing a phrase: close it
                        // ourselves once the partial text has stopped changing
                        var force = _cfg.Bool("stt_force_commit", false) && _partial.Text != "" && now - _partial.At > 3.0;
                        if (_ptt is not null && wasTalking && !talking && _partial.Text != "") force = true;   // button released
                        wasTalking = talking;
                        // the gate closes once the voice has been gone for a while and the server owes us nothing:
                        // no phrase half heard, no committed phrase still waiting for its language
                        if (gate && now - Math.Max(_voiceAt, connectedAt) > hold && _pending is null && now - _commitAt > 1.5)
                        {
                            if (_partial.Text == "")
                            {
                                Log.Info($"STT idle: link closed after {now - connectedAt:0} s");
                                break;
                            }
                            if (now - _partial.At > 3.0) force = true;   // the server VAD never closed the phrase
                        }
                        if (force)
                        {
                            Log.Info("STT forced commit: " + _partial.Text);
                            (_partial, _commitAt) = (("", now), now);
                        }
                        await Send(muted ? silence : Convert.ToBase64String(chunk), force);
                    }
                    if (recv.IsCompleted) await recv;                // surface its error, if any
                }
                finally
                {
                    linkCts.Cancel();
                    try { await recv; } catch { }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                Log.Warn($"STT link lost: {e.Message}; retry in {backoff:0}s");
                try { await Task.Delay(TimeSpan.FromSeconds(backoff), ct); } catch (OperationCanceledException) { break; }
                backoff = Math.Min(backoff * 2, 20.0);
            }
        }
        _ptt?.Dispose();
        _vad?.Dispose();
    }

    /// <summary>
    /// One microphone chunk: is the microphone muted, is the button held, how loud is it, is somebody speaking.
    /// With push to talk the button is the gate. With an open microphone the voice detector is.
    /// </summary>
    private (bool Muted, bool Talking, int Peak, bool Voice) Hear(byte[] chunk)
    {
        var muted = !Enabled || (_mouth is { Speaking: true } && !_cfg.Bool("barge_in", false));
        var talking = _ptt?.Open ?? true;
        if (_ptt is not null) muted = !Enabled || !talking;   // the button decides, even over the engineer
        var now = Clock.Now;
        var pk = 0;
        for (var i = 0; i + 1 < chunk.Length; i += 16) pk = Math.Max(pk, Math.Abs((int)BitConverter.ToInt16(chunk, i)));
        _peak = Math.Max(_peak, pk);
        if (now - _levelAt > 30)
        {
            Log.Info($"mic peak {_peak}, speech {_speech:0.00}, streamed {_sent / 10.0:0} s (last 30 s), partial='{Head(_partial.Text, 60)}'");
            (_levelAt, _peak, _sent, _speech) = (now, 0, 0, 0);
        }
        var voice = false;
        if (!muted && _ptt is not null) voice = true;
        else if (!muted && _vad is not null)
        {
            var p = _vad.Feed(chunk);
            _speech = Math.Max(_speech, p);
            _voiced = p >= _cfg.Num("stt_gate_speech", 0.5) ? _voiced + 1 : 0;
            voice = _voiced >= 2;                            // 200 ms of voice: a cough or a single syllable of noise is not a phrase
        }
        else _voiced = 0;
        if (voice) _voiceAt = now;
        return (muted, talking, pk, voice);
    }

    private static string Head(string s, int n) => s.Length > n ? s[..n] : s;

    private async Task Receive(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[1 << 16];
        using var ms = new MemoryStream();
        while (ws.State == WebSocketState.Open)
        {
            ms.SetLength(0);
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buf, ct);
                if (r.MessageType == WebSocketMessageType.Close) return;
                ms.Write(buf, 0, r.Count);
            } while (!r.EndOfMessage);
            var m = JsonNode.Parse(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
            var kind = m.S("message_type") ?? "";
            (_rxAt, _loud) = (Clock.Now, 0);
            var text = (m.S("text") ?? "").Trim();
            switch (kind)
            {
                case "partial_transcript":
                    if (text != _partial.Text) _partial = (text, Clock.Now);
                    if (text != "") _onPartial?.Invoke(text);
                    break;
                case "committed_transcript":
                    _partial = ("", Clock.Now);
                    if (text != "")
                    {
                        Flush();
                        var timer = new CancellationTokenSource();
                        _pending = (text, timer);
                        _ = FlushLater(timer.Token);
                    }
                    break;
                case "committed_transcript_with_timestamps":
                    if (_pending is { } p)
                    {
                        p.Timer.Cancel();
                        if (text == "") text = p.Text;
                        _pending = null;
                    }
                    if (text != "") Emit(text, NormLang(_cfg, m.S("language_code"), text));
                    break;
                case "session_started":
                    break;
                case "session_time_limit_exceeded":
                    return;                                          // reconnect quietly
                default:
                    if (kind.EndsWith("error") || Fatal.Contains(kind))
                        throw new InvalidOperationException($"{kind}: {m?["error"]}");
                    break;
            }
        }
    }

    private async Task FlushLater(CancellationToken timer)
    {
        try { await Task.Delay(1500, timer); } catch { return; }
        Flush();
    }

    private void Flush()
    {
        if (_pending is not { } p) return;
        p.Timer.Cancel();
        _pending = null;
        Emit(p.Text, NormLang(_cfg, null, p.Text));
    }

    /// <summary>One phrase reaches the engineer once, even though the server reports it in two messages.</summary>
    private void Emit(string text, string lang)
    {
        if (text == _last.Text && Clock.Now - _last.At < 5) return;
        _last = (text, Clock.Now);
        _onPhrase(text, lang);
    }
}

/// <summary>The microphone as 100 ms chunks of 16 kHz mono 16-bit PCM, whatever format the device records in.</summary>
public sealed class Microphone : IDisposable
{
    private readonly WasapiCapture _capture;
    private readonly Action<byte[]> _onChunk;
    private readonly int _rate, _channels, _bytesPerSample;
    private readonly bool _float;
    private readonly byte[] _chunk = new byte[Audio.InRate / 10 * 2];
    private int _filled;
    private long _inputCount, _binIndex;                  // samples read so far, and the output sample being built
    private double _binSum;
    private int _binCount;
    private short _lastOut;

    public Microphone(string? deviceName, Action<byte[]> onChunk)
    {
        _onChunk = onChunk;
        var device = Audio.Find(deviceName, DataFlow.Capture);
        Log.Info($"microphone: {device.FriendlyName}");
        _capture = new WasapiCapture(device, true, 50);
        var f = _capture.WaveFormat;
        (_rate, _channels, _bytesPerSample) = (f.SampleRate, f.Channels, f.BitsPerSample / 8);
        _float = f.Encoding == WaveFormatEncoding.IeeeFloat ||
                 (f is WaveFormatExtensible ext && ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"));
        _capture.DataAvailable += (_, e) => Feed(e.Buffer, e.BytesRecorded);
        _capture.RecordingStopped += (_, e) =>
        {
            if (e.Exception is not null) Log.Error("microphone stopped", e.Exception);
        };
        _capture.StartRecording();
    }

    private void Feed(byte[] data, int length)
    {
        var frame = _bytesPerSample * _channels;
        for (var at = 0; at + frame <= length; at += frame)
        {
            var sum = 0.0;
            for (var c = 0; c < _channels; c++) sum += Sample(data, at + c * _bytesPerSample);
            // every input sample falls into one 16 kHz bin; a bin's value is the mean of its samples,
            // which is also the low-pass a plain decimation would lack
            var bin = _inputCount++ * Audio.InRate / _rate;
            if (bin != _binIndex)
            {
                for (; _binIndex < bin; _binIndex++) Emit();
                (_binSum, _binCount) = (0, 0);
            }
            _binSum += sum / _channels;
            _binCount++;
        }
    }

    private double Sample(byte[] d, int at) => _float
        ? BitConverter.ToSingle(d, at)
        : _bytesPerSample switch
        {
            2 => BitConverter.ToInt16(d, at) / 32768.0,
            3 => ((d[at] | d[at + 1] << 8 | (sbyte)d[at + 2] << 16)) / 8388608.0,
            4 => BitConverter.ToInt32(d, at) / 2147483648.0,
            _ => (d[at] - 128) / 128.0,
        };

    private void Emit()
    {
        if (_binCount > 0) _lastOut = (short)Math.Clamp(_binSum / _binCount * 32767.0, short.MinValue, short.MaxValue);
        _chunk[_filled++] = (byte)_lastOut;
        _chunk[_filled++] = (byte)(_lastOut >> 8);
        if (_filled < _chunk.Length) return;
        _onChunk((byte[])_chunk.Clone());
        _filled = 0;
    }

    public void Dispose()
    {
        try { _capture.StopRecording(); } catch { }
        _capture.Dispose();
    }
}
