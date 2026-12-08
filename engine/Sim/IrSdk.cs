using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace RaceEngineer.Engine.Sim;

/// <summary>
/// The official iRacing SDK surface, read-only: the shared-memory file the sim publishes, and broadcast
/// messages for pit commands. Nothing here touches steering, pedals, FFB or the sim process.
/// </summary>
public sealed class IrSdkLive : ISimFeed
{
    private const string MapName = "Local\\IRSDKMemMapFileName";
    private const string EventName = "Local\\IRSDKDataValidEvent";

    private MemoryMappedFile? _map;
    private MemoryMappedViewAccessor? _view;
    private EventWaitHandle? _dataValid;
    private List<VarInfo> _vars = new();
    private Dictionary<string, VarInfo> _byName = new();
    private (int Count, int Offset) _layout;
    private volatile byte[] _sample = Array.Empty<byte>();
    private readonly object _infoGate = new();
    private int _infoVersion = -1;
    private JsonObject? _info;

    static IrSdkLive() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public IReadOnlyList<VarInfo> Vars => _vars;

    public bool Connect()
    {
        Disconnect();
        try
        {
            _map = MemoryMappedFile.OpenExisting(MapName, MemoryMappedFileRights.Read);
            _view = _map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            if ((_view.ReadInt32(4) & 1) == 0) { Disconnect(); return false; }
            try { _dataValid = EventWaitHandle.OpenExisting(EventName); } catch { _dataValid = null; }
            LoadVars();
            return true;
        }
        catch
        {
            Disconnect();
            return false;
        }
    }

    public bool IsConnected
    {
        get
        {
            try { return _view is { } v && (v.ReadInt32(4) & 1) != 0; }
            catch { return false; }
        }
    }

    public void Disconnect()
    {
        _dataValid?.Dispose();
        _view?.Dispose();
        _map?.Dispose();
        (_dataValid, _view, _map) = (null, null, null);
        _sample = Array.Empty<byte>();
        lock (_infoGate) (_infoVersion, _info) = (-1, null);
    }

    public void Dispose() => Disconnect();

    public void WaitForData(int timeoutMs)
    {
        if (_dataValid is { } e) e.WaitOne(timeoutMs);
        else Thread.Sleep(Math.Min(timeoutMs, 16));
    }

    private void LoadVars()
    {
        var v = _view!;
        _layout = (v.ReadInt32(24), v.ReadInt32(28));
        (_vars, _byName) = ReadVarHeaders((off, buf) => v.ReadArray(off, buf, 0, buf.Length), _layout.Count, _layout.Offset);
    }

    internal static (List<VarInfo>, Dictionary<string, VarInfo>) ReadVarHeaders(Action<long, byte[]> read, int count, int offset)
    {
        var vars = new List<VarInfo>(count);
        var raw = new byte[144];
        for (var i = 0; i < count; i++)
        {
            read(offset + i * 144L, raw);
            vars.Add(new VarInfo(Text(raw, 16, 32), BitConverter.ToInt32(raw, 0), BitConverter.ToInt32(raw, 4),
                BitConverter.ToInt32(raw, 8), Text(raw, 112, 32), Text(raw, 48, 64)));
        }
        var byName = new Dictionary<string, VarInfo>();
        foreach (var x in vars) byName[x.Name] = x;
        return (vars, byName);
    }

    private static string Text(byte[] raw, int offset, int max)
    {
        var n = Array.IndexOf(raw, (byte)0, offset, max);
        return Encoding.Latin1.GetString(raw, offset, (n < 0 ? offset + max : n) - offset);
    }

    public void Freeze()
    {
        if (_view is not { } v) return;
        if ((v.ReadInt32(24), v.ReadInt32(28)) != _layout) LoadVars();     // a new session can change the variables
        var (numBuf, len) = (v.ReadInt32(32), v.ReadInt32(36));
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var (best, tick) = (0, int.MinValue);
            for (var i = 0; i < numBuf && i < 4; i++)
            {
                var t = v.ReadInt32(48 + i * 16);
                if (t > tick) (best, tick) = (i, t);
            }
            var buf = new byte[len];
            v.ReadArray(v.ReadInt32(52 + best * 16), buf, 0, len);
            if (v.ReadInt32(48 + best * 16) == tick)                       // the sim did not rewrite it meanwhile
            {
                _sample = buf;
                return;
            }
        }
    }

    public object? Get(string name) => _byName.TryGetValue(name, out var h) ? Read(_sample, h) : null;

    internal static object? Read(byte[] s, VarInfo h)
    {
        if (h.Offset < 0 || h.Offset + h.Size * h.Count > s.Length) return null;
        if (h.Count == 1) return One(s, h.Type, h.Offset);
        switch (h.Type)
        {
            case 1:
                var b = new bool[h.Count];
                for (var i = 0; i < b.Length; i++) b[i] = s[h.Offset + i] != 0;
                return b;
            case 2 or 3:
                var n = new int[h.Count];
                for (var i = 0; i < n.Length; i++) n[i] = BitConverter.ToInt32(s, h.Offset + i * 4);
                return n;
            case 4:
                var f = new double[h.Count];
                for (var i = 0; i < f.Length; i++) f[i] = BitConverter.ToSingle(s, h.Offset + i * 4);
                return f;
            case 5:
                var d = new double[h.Count];
                for (var i = 0; i < d.Length; i++) d[i] = BitConverter.ToDouble(s, h.Offset + i * 8);
                return d;
            default:
                return Encoding.Latin1.GetString(s, h.Offset, h.Count).TrimEnd('\0');
        }
    }

    private static object One(byte[] s, int type, int off) => type switch
    {
        1 => s[off] != 0,
        2 => BitConverter.ToInt32(s, off),
        3 => BitConverter.ToUInt32(s, off),
        4 => (double)BitConverter.ToSingle(s, off),
        5 => BitConverter.ToDouble(s, off),
        _ => (int)s[off],
    };

    public JsonNode? Session(string section)
    {
        if (_view is not { } v) return null;
        lock (_infoGate)
        {
            try
            {
                var version = v.ReadInt32(12);
                if (version != _infoVersion || _info is null)
                {
                    var raw = new byte[v.ReadInt32(16)];
                    v.ReadArray(v.ReadInt32(20), raw, 0, raw.Length);
                    _info = SessionYaml.Parse(SessionYaml.Decode(raw));
                    _infoVersion = version;
                }
                return _info[section];
            }
            catch (Exception e)
            {
                Log.Warn("session info unreadable: " + e.Message);
                return null;
            }
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);

    [DllImport("user32.dll")]
    private static extern bool SendNotifyMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    public void PitCommand(int mode, int value)
    {
        const int pitCommand = 9;                                          // irsdk_BroadcastPitCommand
        var msg = RegisterWindowMessageW("IRSDK_BROADCASTMSG");
        SendNotifyMessageW(new IntPtr(0xFFFF), msg, new IntPtr(pitCommand | (mode << 16)), new IntPtr(value));
    }
}

/// <summary>A telemetry file recorded by the sim (.ibt): the same variables as live, one row per 60 Hz sample.</summary>
public sealed class IbtFile : IDisposable
{
    private readonly FileStream _file;
    private readonly Dictionary<string, VarInfo> _byName;
    private readonly int _rowLength, _dataOffset;
    public IReadOnlyList<VarInfo> Vars { get; }
    public int Rows { get; }
    public string SessionInfo { get; }

    public IbtFile(string path)
    {
        _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, FileOptions.SequentialScan);
        var head = new byte[144];
        _file.ReadExactly(head, 0, 144);
        var (infoLen, infoOffset) = (BitConverter.ToInt32(head, 16), BitConverter.ToInt32(head, 20));
        var (numVars, varOffset) = (BitConverter.ToInt32(head, 24), BitConverter.ToInt32(head, 28));
        _rowLength = BitConverter.ToInt32(head, 36);
        _dataOffset = BitConverter.ToInt32(head, 52);
        (var vars, _byName) = IrSdkLive.ReadVarHeaders((off, buf) =>
        {
            _file.Position = off;
            _file.ReadExactly(buf, 0, buf.Length);
        }, numVars, varOffset);
        Vars = vars;
        Rows = _rowLength > 0 ? (int)((_file.Length - _dataOffset) / _rowLength) : 0;
        var info = new byte[Math.Max(0, infoLen)];
        _file.Position = infoOffset;
        _file.ReadExactly(info, 0, info.Length);
        SessionInfo = SessionYaml.Decode(info);
    }

    public int RowLength => _rowLength;
    public VarInfo? Var(string name) => _byName.GetValueOrDefault(name);

    /// <summary>One sample, raw: variables sit at their Offset in it.</summary>
    public void ReadRow(int row, byte[] buf)
    {
        _file.Position = _dataOffset + (long)row * _rowLength;
        _file.ReadExactly(buf, 0, _rowLength);
    }

    /// <summary>Whole columns as doubles, one array per name; null when the file lacks one of them.</summary>
    public double[][]? Columns(params string[] names)
    {
        var heads = new VarInfo[names.Length];
        for (var i = 0; i < names.Length; i++)
            if (!_byName.TryGetValue(names[i], out heads[i]!)) return null;
        var cols = names.Select(_ => new double[Rows]).ToArray();
        const int chunk = 2048;
        var buf = new byte[_rowLength * chunk];
        _file.Position = _dataOffset;
        for (var row = 0; row < Rows;)
        {
            var n = Math.Min(chunk, Rows - row);
            _file.ReadExactly(buf, 0, n * _rowLength);
            for (var r = 0; r < n; r++, row++)
            {
                var at = r * _rowLength;
                for (var c = 0; c < heads.Length; c++)
                {
                    var off = at + heads[c].Offset;
                    cols[c][row] = heads[c].Type switch
                    {
                        1 => buf[off] != 0 ? 1 : 0,
                        2 => BitConverter.ToInt32(buf, off),
                        3 => BitConverter.ToUInt32(buf, off),
                        4 => BitConverter.ToSingle(buf, off),
                        5 => BitConverter.ToDouble(buf, off),
                        _ => buf[off],
                    };
                }
            }
        }
        return cols;
    }

    public void Dispose() => _file.Dispose();
}

/// <summary>
/// The sim's session document. It is YAML in name only: a strict, indentation-based subset (maps, lists of
/// maps, scalars), with driver and team names that are not valid YAML. Reading that subset directly is
/// both simpler and safer than a YAML library.
/// </summary>
public static class SessionYaml
{
    public static string Decode(byte[] raw)
    {
        var n = Array.IndexOf(raw, (byte)0);
        Encoding enc;
        try { enc = Encoding.GetEncoding(1252); } catch { enc = Encoding.Latin1; }
        return enc.GetString(raw, 0, n < 0 ? raw.Length : n);
    }

    public static JsonObject Parse(string text)
    {
        var lines = new List<(int Indent, string Text)>();
        foreach (var l in text.Split('\n'))
        {
            var t = l.TrimEnd('\r', ' ');
            if (t.Length == 0 || t == "---" || t == "...") continue;
            var indent = 0;
            while (indent < t.Length && t[indent] == ' ') indent++;
            lines.Add((indent, t[indent..]));
        }
        var pos = 0;
        return lines.Count == 0 ? new JsonObject() : Map(lines, ref pos, lines[0].Indent);
    }

    private static JsonObject Map(List<(int Indent, string Text)> lines, ref int pos, int indent)
    {
        var obj = new JsonObject();
        while (pos < lines.Count && lines[pos].Indent == indent && !lines[pos].Text.StartsWith("- "))
        {
            var t = lines[pos].Text;
            var colon = t.IndexOf(':');
            if (colon < 0) { pos++; continue; }
            var (key, rest) = (t[..colon].Trim(), t[(colon + 1)..].Trim());
            pos++;
            if (rest.Length > 0) obj[key] = Scalar(rest);
            else if (pos < lines.Count && lines[pos].Indent >= indent && lines[pos].Text.StartsWith("- "))
                obj[key] = List(lines, ref pos, lines[pos].Indent);
            else if (pos < lines.Count && lines[pos].Indent > indent)
                obj[key] = Map(lines, ref pos, lines[pos].Indent);
            else obj[key] = null;
        }
        return obj;
    }

    private static JsonArray List(List<(int Indent, string Text)> lines, ref int pos, int indent)
    {
        var arr = new JsonArray();
        while (pos < lines.Count && lines[pos].Indent == indent && lines[pos].Text.StartsWith("- "))
        {
            lines[pos] = (indent + 2, lines[pos].Text[2..].TrimStart());   // "- key: v" is a map two columns in
            arr.Add(Map(lines, ref pos, indent + 2));
        }
        return arr;
    }

    private static JsonNode? Scalar(string s)
    {
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') return JsonValue.Create(s[1..^1]);
        if (long.TryParse(s, System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out var l)) return JsonValue.Create(l);
        if (s.Contains('.') && !s.Any(char.IsLetter) && double.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var d)) return JsonValue.Create(d);
        return JsonValue.Create(s);
    }
}
