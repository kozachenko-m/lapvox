using System.Text.Json.Nodes;

namespace RaceEngineer.Engine.Sim;

/// <summary>
/// A recorded session played back as if the sim were running: the coach can be driven from an .ibt file,
/// for tests and for trying things without the sim. A recording holds only the driver's own car.
/// </summary>
public sealed class IbtReplay : ISimFeed
{
    private readonly IbtFile _ibt;
    private readonly JsonObject _session;
    private readonly double _speed;
    private readonly byte[] _row, _frozen;
    private int _next;
    private bool _connected;

    /// <param name="speed">1 = real time, 10 = ten times faster, 0 = as fast as the coach can read.</param>
    /// <param name="skipSeconds">Start this far into the recording.</param>
    public IbtReplay(string path, double speed = 1, double skipSeconds = 0)
    {
        _ibt = new IbtFile(path);
        _session = SessionYaml.Parse(_ibt.SessionInfo);
        _speed = speed;
        _next = (int)Math.Clamp(skipSeconds * 60, 0, _ibt.Rows);
        (_row, _frozen) = (new byte[_ibt.RowLength], new byte[_ibt.RowLength]);
    }

    public bool Finished => _next >= _ibt.Rows;
    public double Progress => _ibt.Rows == 0 ? 1 : (double)_next / _ibt.Rows;

    public bool Connect() => _connected = !Finished;
    public bool IsConnected => _connected && !Finished;
    public void Disconnect() => _connected = false;

    public void WaitForData(int timeoutMs)
    {
        if (Finished) return;
        if (_speed > 0) Thread.Sleep(TimeSpan.FromSeconds(1 / 60.0 / _speed));
        _ibt.ReadRow(_next++, _row);
    }

    public void Freeze() => Buffer.BlockCopy(_row, 0, _frozen, 0, _row.Length);

    public IReadOnlyList<VarInfo> Vars => _ibt.Vars;

    public object? Get(string name) => _ibt.Var(name) is { } v ? IrSdkLive.Read(_frozen, v) : null;

    public JsonNode? Session(string section) => _session[section];

    public void PitCommand(int mode, int value) => Log.Info($"replay: pit command {mode} {value} ignored");

    public void Dispose() => _ibt.Dispose();
}
