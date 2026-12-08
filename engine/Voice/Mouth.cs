using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace RaceEngineer.Engine.Voice;

public sealed record AudioDevice(string Id, string Name);

public static class Audio
{
    public const int OutRate = 24000, InRate = 16000;

    public static List<AudioDevice> List(DataFlow flow)
    {
        var list = new List<AudioDevice>();
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.Active))
                using (d) list.Add(new AudioDevice(d.FriendlyName, d.FriendlyName));
        }
        catch { }
        return list;
    }

    /// <summary>Device whose name contains the configured one (or the other way round); the Windows default otherwise.</summary>
    public static MMDevice Find(string? name, DataFlow flow)
    {
        using var en = new MMDeviceEnumerator();
        if (!string.IsNullOrWhiteSpace(name))
        {
            foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                var friendly = d.FriendlyName;
                if (friendly.Contains(name, StringComparison.OrdinalIgnoreCase) ||
                    name.Contains(friendly, StringComparison.OrdinalIgnoreCase)) return d;
                d.Dispose();
            }
            Log.Warn($"audio device '{name}' not found, using default");
        }
        // the device Windows Settings shows as the default one. The separate "default communications
        // device" is easy to leave on a headset that is not connected, which records pure silence.
        return en.GetDefaultAudioEndpoint(flow, Role.Console);
    }
}

/// <summary>
/// Text to speech through ElevenLabs (streaming raw PCM) into one output stream.
/// Live sentences and cached clips share it and play in the order they were queued.
/// </summary>
public sealed class Mouth : IDisposable
{
    private const string Api = "https://api.elevenlabs.io";
    private readonly Settings _cfg;
    private readonly HttpClient _http;
    private readonly Channel<(int Epoch, string Text, string Lang)> _sayQueue = Channel.CreateUnbounded<(int, string, string)>();
    private readonly BufferedWaveProvider _buffer;
    private readonly object _gate = new();
    private readonly double _gain;
    private WasapiOut? _out;
    private int _epoch, _busy;
    private double _playingUntil;
    private readonly List<(double Time, string Text)> _recent = new();   // what was said, for the echo filter

    public Mouth(Settings cfg)
    {
        _cfg = cfg;
        _gain = cfg.Num("output_gain", 1.0);
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.Add("xi-api-key", cfg.ElevenKey);
        _buffer = new BufferedWaveProvider(new WaveFormat(Audio.OutRate, 16, 1), TimeSpan.FromMinutes(3))
        {
            DiscardOnBufferOverflow = true, ReadFully = true,
        };
        Open();
    }

    private void Open()
    {
        try
        {
            var device = Audio.Find(_cfg.StrOrNull("output_device"), DataFlow.Render);
            var o = new WasapiOut(device, AudioClientShareMode.Shared, true, 60);
            o.PlaybackStopped += (_, e) =>
            {
                if (e.Exception is null) return;
                Log.Error("audio output failed", e.Exception);
                lock (_gate) _out = null;                           // reopened on the next sound
            };
            o.Init(_buffer);
            o.Play();
            _out = o;
        }
        catch (Exception e)
        {
            Log.Error("cannot open the audio output", e);
        }
    }

    /// <summary>Time the last sound ends (now, while one is still playing).</summary>
    public double LastEnd => Math.Min(Clock.Now, _playingUntil);

    public bool Speaking => _busy > 0 || _sayQueue.Reader.Count > 0 || Clock.Now < _playingUntil + 0.35;

    /// <summary>Barge-in: drop everything queued and cut the current sound.</summary>
    public void Stop()
    {
        Interlocked.Increment(ref _epoch);
        while (_sayQueue.Reader.TryRead(out _)) Interlocked.Decrement(ref _busy);
        lock (_gate)
        {
            _buffer.ClearBuffer();
            _playingUntil = Clock.Now;
        }
    }

    private void Enqueue(int epoch, ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length < 2) return;
        lock (_gate)
        {
            if (epoch != _epoch) return;
            if (_out is null) Open();
            if (_gain != 1.0)
            {
                var scaled = new byte[pcm.Length];
                for (var i = 0; i + 1 < pcm.Length; i += 2)
                {
                    var v = (int)Math.Clamp(BitConverter.ToInt16(pcm[i..]) * _gain, short.MinValue, short.MaxValue);
                    scaled[i] = (byte)v;
                    scaled[i + 1] = (byte)(v >> 8);
                }
                _buffer.AddSamples(scaled);
            }
            else _buffer.AddSamples(pcm);
            _playingUntil = Math.Max(Clock.Now, _playingUntil) + pcm.Length / 2.0 / Audio.OutRate;
        }
    }

    // ---- TTS
    private async IAsyncEnumerable<byte[]> Tts(string text, string lang, string model,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var voices = _cfg.Voices;                                   // native voice for each language
        var voice = voices.GetValueOrDefault(lang) ?? voices.GetValueOrDefault(_cfg.Language) ?? voices.Values.First();
        var body = new JsonObject
        {
            ["text"] = text, ["model_id"] = model, ["language_code"] = lang,
            ["voice_settings"] = new JsonObject { ["speed"] = _cfg.Num("tts_speed", 1.0) },
        };
        using var req = new HttpRequestMessage(HttpMethod.Post,
            $"{Api}/v1/text-to-speech/{voice}/stream?output_format=pcm_{Audio.OutRate}") { Content = JsonContent.Create(body) };
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode)
        {
            var err = await res.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"TTS {(int)res.StatusCode}: {(err.Length > 300 ? err[..300] : err)}");
        }
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        var buf = new byte[16384];
        var odd = 0;                                                // a sample split across two reads
        while (true)
        {
            var n = await stream.ReadAsync(buf.AsMemory(odd), ct);
            if (n <= 0) break;
            n += odd;
            var even = n & ~1;
            if (even > 0) yield return buf[..even];
            odd = n - even;
            if (odd == 1) buf[0] = buf[even];
        }
    }

    /// <summary>Full clip for the cache; its exact duration is length / 2 / OutRate.</summary>
    public async Task<byte[]> Render(string text, string lang)
    {
        using var ms = new MemoryStream();
        await foreach (var chunk in Tts(text, lang, _cfg.Str("tts_model_clip", "eleven_flash_v2_5"))) ms.Write(chunk);
        return ms.ToArray();
    }

    public void Play(byte[] pcm, string text = "")
    {
        Enqueue(_epoch, pcm);
        Remember(text);
    }

    /// <summary>Queue a live sentence; sentences play in the order they were queued.</summary>
    public void Say(string text, string lang)
    {
        Interlocked.Increment(ref _busy);
        _sayQueue.Writer.TryWrite((_epoch, text, lang));
        Remember(text);
    }

    private void Remember(string text)
    {
        if (text == "") return;
        lock (_recent)
        {
            _recent.Add((Clock.Now, text));
            if (_recent.Count > 12) _recent.RemoveRange(0, _recent.Count - 12);
        }
    }

    public async Task Run(CancellationToken ct)
    {
        await foreach (var (epoch, text, lang) in _sayQueue.Reader.ReadAllAsync(ct))
        {
            try
            {
                if (epoch != _epoch) continue;
                var (t0, first) = (Clock.Now, true);
                await foreach (var chunk in Tts(text, lang, _cfg.Str("tts_model_live", "eleven_flash_v2_5"), ct))
                {
                    if (first)
                    {
                        Log.Info($"tts first audio {Clock.Now - t0:0.00}s: {text}");
                        first = false;
                    }
                    Enqueue(epoch, chunk);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Log.Error("tts failed: " + e.Message); }
            finally { Interlocked.Decrement(ref _busy); }
        }
    }

    private static HashSet<string> Words(string s) =>
        Regex.Matches(s.ToLowerInvariant(), @"\w+").Select(m => m.Value).ToHashSet();

    /// <summary>True when a transcript is (mostly) the engineer's own recent speech picked up by the mic.</summary>
    public bool HeardSelf(string text)
    {
        var words = Words(text);
        if (words.Count == 0) return false;
        var now = Clock.Now;
        lock (_recent)
            foreach (var (t, said) in _recent)
            {
                if (now - t >= 15) continue;
                var mine = Words(said);
                if (mine.Count > 0 && (double)words.Count(mine.Contains) / words.Count >= 0.7) return true;
            }
        return false;
    }

    public void Dispose()
    {
        try { _out?.Stop(); } catch { }
        _out?.Dispose();
        _http.Dispose();
    }
}
