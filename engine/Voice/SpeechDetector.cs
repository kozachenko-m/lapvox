using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace RaceEngineer.Engine.Voice;

/// <summary>
/// Is there a human voice in the microphone right now: the Silero VAD model (MIT, github.com/snakers4/silero-vad)
/// run locally on 32 ms windows of 16 kHz audio. Loudness cannot tell a voice from a sneeze, a paddle click or
/// the sim's sound leaking out of a headset; this can.
/// </summary>
public sealed class SpeechDetector : IDisposable
{
    private const int Window = 512, Context = 64;         // the model wants each window led by the tail of the previous one
    public static string ModelPath => Path.Combine(Paths.Root, "models", "silero_vad.onnx");

    private readonly InferenceSession _session;
    private readonly float[] _input = new float[Context + Window];
    private readonly long[] _rate = { Audio.InRate };
    private float[] _state = new float[2 * 128];
    private int _filled;

    public SpeechDetector()
    {
        // one thread, no spinning: the sim owns the CPU
        using var options = new SessionOptions
        {
            IntraOpNumThreads = 1, InterOpNumThreads = 1, ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        _session = new InferenceSession(ModelPath, options);
    }

    /// <summary>Feeds 16-bit mono PCM; the highest probability of speech among the windows it completed (0 if none).</summary>
    public float Feed(byte[] pcm)
    {
        var best = 0f;
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            _input[Context + _filled++] = BitConverter.ToInt16(pcm, i) / 32768f;
            if (_filled < Window) continue;
            best = Math.Max(best, Run());
            Array.Copy(_input, Window, _input, 0, Context);
            _filled = 0;
        }
        return best;
    }

    private float Run()
    {
        var inputs = new[]
        {
            NamedOnnxValue.CreateFromTensor("input", new DenseTensor<float>(_input, new[] { 1, Context + Window })),
            NamedOnnxValue.CreateFromTensor("state", new DenseTensor<float>(_state, new[] { 2, 1, 128 })),
            NamedOnnxValue.CreateFromTensor("sr", new DenseTensor<long>(_rate, new[] { 1 })),
        };
        using var results = _session.Run(inputs);
        var probability = 0f;
        foreach (var r in results)
        {
            if (r.Name == "output") probability = r.AsEnumerable<float>().First();
            else if (r.Name == "stateN") _state = r.AsEnumerable<float>().ToArray();
        }
        return probability;
    }

    public void Dispose() => _session.Dispose();
}
