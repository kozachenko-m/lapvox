using System.Text.Json.Nodes;

namespace RaceEngineer.Engine.Sim;

/// <summary>One live variable the sim exposes. Type: 0 char, 1 bool, 2 int, 3 bitfield, 4 float, 5 double.</summary>
public sealed record VarInfo(string Name, int Type, int Offset, int Count, string Unit, string Desc)
{
    public int Size => Type switch { 0 or 1 => 1, 5 => 8, _ => 4 };
}

/// <summary>
/// Where telemetry comes from. iRacing is the only source today; the coach above it only needs named
/// variables, the session document and pit commands, so another sim or a replay can stand in.
/// </summary>
public interface ISimFeed : IDisposable
{
    bool Connect();
    bool IsConnected { get; }
    void Disconnect();

    /// <summary>Blocks until the sim publishes a new sample, or the timeout passes.</summary>
    void WaitForData(int timeoutMs);

    /// <summary>Latches the newest sample; Get reads from it until the next Freeze.</summary>
    void Freeze();

    IReadOnlyList<VarInfo> Vars { get; }

    /// <summary>bool, int, uint, double, or an array of them; null when the sim has no such variable.</summary>
    object? Get(string name);

    /// <summary>A top-level section of the session document (WeekendInfo, DriverInfo...).</summary>
    JsonNode? Session(string section);

    void PitCommand(int mode, int value);
}

public static class SimFeedExtensions
{
    public static double? D(this ISimFeed f, string name) => f.Get(name) switch
    {
        double d => d, int i => i, uint u => u, bool b => b ? 1 : 0, _ => null,
    };

    public static int? I(this ISimFeed f, string name) => f.Get(name) switch
    {
        int i => i, uint u => (int)u, bool b => b ? 1 : 0, double d => (int)d, _ => null,
    };

    public static bool B(this ISimFeed f, string name) => f.D(name) is { } d && d != 0;

    public static double[]? Arr(this ISimFeed f, string name) => f.Get(name) switch
    {
        double[] d => d,
        int[] i => Array.ConvertAll(i, x => (double)x),
        bool[] b => Array.ConvertAll(b, x => x ? 1.0 : 0.0),
        _ => null,
    };

    public static int[]? IArr(this ISimFeed f, string name) => f.Get(name) switch
    {
        int[] i => i,
        bool[] b => Array.ConvertAll(b, x => x ? 1 : 0),
        double[] d => Array.ConvertAll(d, x => (int)x),
        _ => null,
    };
}

/// <summary>iRacing's constants that the coach uses.</summary>
public static class Ir
{
    public const int OnTrack = 3;                             // irsdk_TrkLoc: on the racing surface
    public const uint Yellow = 0x8 | 0x100 | 0x4000 | 0x8000; // yellow, yellow waving, caution, caution waving

    public static readonly Dictionary<string, int> Pit = new()
    {
        ["clear_all"] = 0, ["windshield"] = 1, ["fuel"] = 2, ["lf"] = 3, ["rf"] = 4, ["lr"] = 5, ["rr"] = 6,
        ["clear_tires"] = 7, ["fast_repair"] = 8, ["clear_windshield"] = 9, ["clear_fast_repair"] = 10,
        ["clear_fuel"] = 11, ["compound"] = 12,
    };
}
