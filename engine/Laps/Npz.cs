using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace RaceEngineer.Engine.Laps;

/// <summary>
/// Reads and writes NumPy .npz archives: the format reference and rival laps have been saved in since the
/// first version, kept so that laps recorded before stay usable. Values are double arrays, numbers or text.
/// </summary>
public static class Npz
{
    public static Dictionary<string, object> Load(string path)
    {
        var result = new Dictionary<string, object>();
        using var zip = ZipFile.OpenRead(path);
        foreach (var entry in zip.Entries)
        {
            using var ms = new MemoryStream();
            using (var s = entry.Open()) s.CopyTo(ms);
            var name = entry.FullName.EndsWith(".npy") ? entry.FullName[..^4] : entry.FullName;
            result[name] = ReadNpy(ms.ToArray());
        }
        return result;
    }

    private static object ReadNpy(byte[] b)
    {
        if (b.Length < 10 || b[0] != 0x93 || Encoding.ASCII.GetString(b, 1, 5) != "NUMPY") throw new InvalidDataException("not a .npy");
        var (headerLen, dataAt) = b[6] == 1 ? (BitConverter.ToUInt16(b, 8), 10) : ((int)BitConverter.ToUInt32(b, 8), 12);
        var header = Encoding.Latin1.GetString(b, dataAt, headerLen);
        dataAt += headerLen;
        var descr = Regex.Match(header, @"'descr':\s*'([^']+)'").Groups[1].Value;
        var dims = Regex.Match(header, @"'shape':\s*\(([^)]*)\)").Groups[1].Value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToArray();
        var count = dims.Aggregate(1, (a, d) => a * d);
        if (descr.StartsWith("<U"))
        {
            var chars = int.Parse(descr[2..]);
            return Encoding.UTF32.GetString(b, dataAt, chars * 4).TrimEnd('\0');
        }
        var values = new double[count];
        for (var i = 0; i < count; i++)
            values[i] = descr switch
            {
                "<f8" => BitConverter.ToDouble(b, dataAt + i * 8),
                "<f4" => BitConverter.ToSingle(b, dataAt + i * 4),
                "<i8" => BitConverter.ToInt64(b, dataAt + i * 8),
                "<i4" => BitConverter.ToInt32(b, dataAt + i * 4),
                "|b1" => b[dataAt + i],
                _ => throw new InvalidDataException("unsupported dtype " + descr),
            };
        return dims.Length == 0 ? values[0] : values;
    }

    /// <summary>Values may be double[], double, long/int or string.</summary>
    public static void Save(string path, IEnumerable<KeyValuePair<string, object>> values)
    {
        var tmp = path + ".tmp";
        using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            foreach (var (name, value) in values)
            {
                using var s = zip.CreateEntry(name + ".npy", CompressionLevel.Optimal).Open();
                var (descr, shape, data) = value switch
                {
                    double[] a => ("<f8", $"({a.Length},)", Bytes(a)),
                    double d => ("<f8", "()", BitConverter.GetBytes(d)),
                    int i => ("<i8", "()", BitConverter.GetBytes((long)i)),
                    long l => ("<i8", "()", BitConverter.GetBytes(l)),
                    string t => ($"<U{Math.Max(1, t.EnumerateRunes().Count())}", "()", Encoding.UTF32.GetBytes(t.Length == 0 ? "\0" : t)),
                    _ => throw new ArgumentException("unsupported value for " + name),
                };
                var header = $"{{'descr': '{descr}', 'fortran_order': False, 'shape': {shape}, }}";
                header = header.PadRight((header.Length + 11 + 63) / 64 * 64 - 11) + "\n";
                s.Write(new byte[] { 0x93, (byte)'N', (byte)'U', (byte)'M', (byte)'P', (byte)'Y', 1, 0 });
                s.Write(BitConverter.GetBytes((ushort)header.Length));
                s.Write(Encoding.Latin1.GetBytes(header));
                s.Write(data);
            }
        }
        File.Move(tmp, path, true);
    }

    private static byte[] Bytes(double[] a)
    {
        var b = new byte[a.Length * 8];
        Buffer.BlockCopy(a, 0, b, 0, b.Length);
        return b;
    }
}
