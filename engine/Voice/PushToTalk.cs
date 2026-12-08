using System.Runtime.InteropServices;
using Vortice.DirectInput;

namespace RaceEngineer.Engine.Voice;

/// <summary>
/// Buttons on a wheel, button box or gamepad, for push to talk. DirectInput reads every game controller
/// Windows knows, with all of its buttons, and keeps reading while the sim has the focus.
/// </summary>
public static class Controllers
{
    /// <summary>The window DirectInput attaches to. The app sets its own; a console or the desktop works too.</summary>
    public static IntPtr Window { get; set; }

    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();

    internal static IntPtr Handle => Window != IntPtr.Zero ? Window
        : GetConsoleWindow() is var c && c != IntPtr.Zero ? c : GetDesktopWindow();

    internal sealed class Stick : IDisposable
    {
        public readonly string Guid, Name;
        private readonly IDirectInputDevice8 _device;

        public Stick(IDirectInput8 di, DeviceInstance info)
        {
            (Guid, Name) = (info.InstanceGuid.ToString(), info.InstanceName.TrimEnd('\0'));
            _device = di.CreateDevice(info.InstanceGuid);
            _device.SetCooperativeLevel(Handle, CooperativeLevel.Background | CooperativeLevel.NonExclusive);
            _device.SetDataFormat<RawJoystickState>();
            _device.Acquire();
        }

        /// <summary>Which buttons are down now; null when the device has gone.</summary>
        public bool[]? Buttons()
        {
            try
            {
                _device.Poll();
                return _device.GetCurrentJoystickState().Buttons;
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            try { _device.Unacquire(); } catch { }
            _device.Dispose();
        }
    }

    internal static List<Stick> Open(IDirectInput8 di)
    {
        var sticks = new List<Stick>();
        foreach (var info in di.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly))
        {
            try { sticks.Add(new Stick(di, info)); }
            catch (Exception e) { Log.Debug($"controller {info.InstanceName} not usable: {e.Message}"); }
        }
        return sticks;
    }

    /// <summary>Wait for the next button press on any device; null on timeout.</summary>
    public static (string Device, string Guid, int Button)? Capture(double timeoutSeconds = 20.0)
    {
        using var di = DInput.DirectInput8Create();
        var sticks = Open(di);
        try
        {
            HashSet<(string, int)>? held = null;                    // buttons already down when we started do not count
            var end = Clock.Now + timeoutSeconds;
            var rescan = Clock.Now + 2.0;
            while (Clock.Now < end)
            {
                if (sticks.Count == 0 && Clock.Now > rescan)        // the wheel was plugged in after the click
                {
                    sticks = Open(di);
                    rescan = Clock.Now + 2.0;
                }
                var down = new Dictionary<(string, int), Stick>();
                foreach (var s in sticks)
                {
                    if (s.Buttons() is not { } b) continue;
                    for (var i = 0; i < b.Length; i++)
                        if (b[i]) down[(s.Guid, i)] = s;
                }
                held ??= down.Keys.ToHashSet();
                foreach (var (key, s) in down)
                    if (!held.Contains(key)) return (s.Name, s.Guid, key.Item2);
                held.IntersectWith(down.Keys);
                Thread.Sleep(20);
            }
            return null;
        }
        finally
        {
            foreach (var s in sticks) s.Dispose();
        }
    }
}

/// <summary>Follows one button on one device. Open is true while it is held and for a moment after.</summary>
public sealed class PushToTalk : IDisposable
{
    private const double Tail = 0.4;                                // seconds of microphone kept after the release
    private readonly string _guid;
    private readonly int _button;
    private volatile bool _held, _stop;
    private double _released;
    public string Device { get; }
    public bool Connected { get; private set; }

    public PushToTalk(string guid, string device, int button)
    {
        (_guid, Device, _button) = (guid, device, button);
        new Thread(Run) { IsBackground = true, Name = "push-to-talk" }.Start();
    }

    public bool Open => _held || Clock.Now - _released < Tail;

    private void Run()
    {
        try
        {
            using var di = DInput.DirectInput8Create();
            Controllers.Stick? stick = null;
            var rescan = 0.0;
            while (!_stop)
            {
                if (stick is null && Clock.Now > rescan)
                {
                    var all = Controllers.Open(di);
                    stick = all.FirstOrDefault(s => string.Equals(s.Guid, _guid, StringComparison.OrdinalIgnoreCase))
                            ?? all.FirstOrDefault(s => s.Name == Device);
                    foreach (var other in all.Where(s => s != stick)) other.Dispose();
                    rescan = Clock.Now + 3.0;
                    if ((stick is not null) != Connected)
                    {
                        Connected = stick is not null;
                        Log.Info($"push to talk: {Device} {(Connected ? "connected" : "not connected")}");
                    }
                }
                var down = false;
                if (stick is not null)
                {
                    if (stick.Buttons() is { } b) down = _button < b.Length && b[_button];
                    else                                            // unplugged between two polls
                    {
                        stick.Dispose();
                        stick = null;
                        Connected = false;
                        Log.Info($"push to talk: {Device} not connected");
                    }
                }
                if (_held && !down) _released = Clock.Now;
                _held = down;
                Thread.Sleep(20);
            }
            stick?.Dispose();
        }
        catch (Exception e)
        {
            Log.Error("push to talk stopped", e);
        }
    }

    public void Dispose() => _stop = true;
}
