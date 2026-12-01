using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Input;
using System.Windows.Threading;

namespace Spread;

/// <summary>
/// Opens the overview when the mouse rests on a screen edge/corner. Polling only (no hooks), on its own thread
/// driven by a high-resolution waitable timer so the trigger is not tied to the UI thread or the 15 ms clock tick.
/// </summary>
internal sealed class HotEdge
{
    const int NearPx = 60;   // pointer "approaching": warm up the window list

    readonly Config _cfg;
    readonly Action<long> _fire;       // gets the Stopwatch timestamp of the detection (for latency logging)
    readonly Action _prewarm;
    readonly Func<bool> _overlayVisible;
    readonly Stopwatch _dwell = new();
    volatile bool _run;
    bool _armed = true, _wasNear;
    EdgeKind _kind;                // parsed once in Start
    readonly RawInputGate _gate = new();
    volatile bool _rawFailed;      // raw input could not be registered: pressure is ignored then
    volatile bool _monDirty;       // display settings changed: re-enumerate the monitors on the hot edge thread
    RECT[] _mons = Array.Empty<RECT>();   // only ever replaced as a whole, by the hot edge thread
    long _monsAt;
    int _pushX, _pushY;            // raw movement since the pointer reached the zone (written on the UI thread)
    long _lastPush;
    System.Windows.Interop.HwndSource? _raw;

    [StructLayout(LayoutKind.Sequential)] struct RAWINPUTDEVICE { public ushort UsagePage, Usage; public uint Flags; public IntPtr Target; }
    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] d, uint n, uint size);
    [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr h, uint cmd, byte[]? data, ref uint size, uint headerSize);
    const int WM_INPUT = 0x00FF;

    const uint RIDEV_REMOVE = 0x1;

    /// <summary>Receives raw mouse movement (also while the pointer is stuck at the screen edge) on the UI thread. Idempotent.</summary>
    void StartRaw()
    {
        if (_raw != null || !_run) return;
        try
        {
            _pushX = 0; _pushY = 0; _lastPush = 0;
            var p = new System.Windows.Interop.HwndSourceParameters("SpreadRawMouse") { ParentWindow = new IntPtr(-3) /*HWND_MESSAGE*/, Width = 0, Height = 0 };
            _raw = new System.Windows.Interop.HwndSource(p);
            _raw.AddHook(RawHook);
            var d = new[] { new RAWINPUTDEVICE { UsagePage = 1, Usage = 2, Flags = 0x100 /*RIDEV_INPUTSINK*/, Target = _raw.Handle } };
            bool ok = RegisterRawInputDevices(d, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            if (!ok && !_rawFailed) Log.Write("hot edge: raw mouse input not available, pressure ignored");   // once per failure streak
            _rawFailed = HotEdgeGeometry.RawFailedAfter(ok, _rawFailed);
            if (!ok) StopRaw();
        }
        catch (Exception e) { _rawFailed = true; Log.Write("hot edge: raw input failed: " + e.GetType().Name); }
    }

    /// <summary>Stops raw mouse input again (UI thread), so the UI thread does not see every mouse movement. Idempotent.</summary>
    void StopRaw()
    {
        var src = _raw;
        if (src == null) return;
        _raw = null;
        try { RegisterRawInputDevices(new[] { new RAWINPUTDEVICE { UsagePage = 1, Usage = 2, Flags = RIDEV_REMOVE, Target = IntPtr.Zero } }, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()); } catch { }
        try { src.RemoveHook(RawHook); src.Dispose(); } catch { }
    }

    static void OnUi(Action a)
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d == null) return;
        if (d.CheckAccess()) a(); else d.BeginInvoke(a);
    }

    IntPtr RawHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_INPUT) return IntPtr.Zero;
        try
        {
            uint size = 0;
            GetRawInputData(lParam, 0x10000003 /*RID_INPUT*/, null, ref size, 24);
            if (size < 48 || size > 128) return IntPtr.Zero;
            var buf = new byte[size];
            if (GetRawInputData(lParam, 0x10000003, buf, ref size, 24) == uint.MaxValue) return IntPtr.Zero;
            if (BitConverter.ToUInt32(buf, 0) != 0 /*RIM_TYPEMOUSE*/) return IntPtr.Zero;
            if ((BitConverter.ToUInt16(buf, 24) & 1) != 0) return IntPtr.Zero;   // absolute device (pen, touch screen): no push to measure
            int dx = BitConverter.ToInt32(buf, 36), dy = BitConverter.ToInt32(buf, 40);
            if (dx == 0 && dy == 0) return IntPtr.Zero;
            long now = Environment.TickCount64;
            if (now - _lastPush > 600) { _pushX = 0; _pushY = 0; }
            _lastPush = now;
            _pushX += dx; _pushY += dy;
        }
        catch { }
        return IntPtr.Zero;
    }

    /// <summary>Movement towards the configured edge/corner since the pointer came to rest on it.</summary>
    int Pushed()
    {
        if (Environment.TickCount64 - _lastPush > 600) return 0;
        return HotEdgeGeometry.Pushed(_kind, _pushX, _pushY);
    }

    public HotEdge(Config cfg, Action<long> fire, Action prewarm, Func<bool> overlayVisible)
    {
        _cfg = cfg; _fire = fire; _prewarm = prewarm; _overlayVisible = overlayVisible;
    }

    public void Start()
    {
        _kind = HotEdgeGeometry.ParseEdge(_cfg.HotEdge);
        if (_kind == EdgeKind.None) return;
        _run = true;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        new Thread(Loop) { IsBackground = true, Name = "Spread hot edge", Priority = ThreadPriority.AboveNormal }.Start();
    }

    public void Stop()
    {
        _run = false;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        OnUi(StopRaw);
    }

    void OnDisplayChanged(object? s, EventArgs e) => _monDirty = true;

    delegate bool MonitorEnumProc(IntPtr hMon, IntPtr hdc, IntPtr rc, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    /// <summary>Re-reads the monitor rectangles (hot edge thread only); the array is swapped in whole, never edited.</summary>
    void RefreshMonitors()
    {
        _monDirty = false; _monsAt = Environment.TickCount64;
        var list = new System.Collections.Generic.List<RECT>();
        MonitorEnumProc cb = (h, _, _, _) =>
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (Native.GetMonitorInfo(h, ref mi)) list.Add(mi.rcMonitor);
            return true;
        };
        try { EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero); } catch { }
        GC.KeepAlive(cb);
        if (list.Count > 0) _mons = list.ToArray();
    }

    /// <summary>The cached monitor rectangle holding the pointer, else the nearest one; false when nothing is cached.</summary>
    bool MonitorAt(POINT p, out RECT m)
    {
        var mons = _mons;
        m = default;
        if (mons.Length == 0) return false;
        long best = long.MaxValue;
        foreach (var r in mons)
        {
            long dx = p.X < r.Left ? r.Left - p.X : p.X >= r.Right ? p.X - r.Right + 1 : 0;
            long dy = p.Y < r.Top ? r.Top - p.Y : p.Y >= r.Bottom ? p.Y - r.Bottom + 1 : 0;
            long d = dx * dx + dy * dy;
            if (d < best) { best = d; m = r; if (d == 0) break; }
        }
        return true;
    }

    void Loop()
    {
        // CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x2, TIMER_ALL_ACCESS = 0x1F0003; one-shot, re-armed each round
        IntPtr timer = Native.CreateWaitableTimerEx(IntPtr.Zero, null, 0x2, 0x1F0003);
        RefreshMonitors();
        int ms = 10;
        while (_run)
        {
            if (timer != IntPtr.Zero)
            {
                long due = -(long)ms * 10000;   // relative
                if (Native.SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false)) Native.WaitForSingleObject(timer, 200);
                else Thread.Sleep(ms);
            }
            else Thread.Sleep(ms);
            try
            {
                if (_monDirty || Environment.TickCount64 - _monsAt > 5000) RefreshMonitors();
                ms = Tick();
            }
            catch (Exception e) { Log.Write("hot edge tick: " + e.Message); Thread.Sleep(100); ms = 10; }
        }
        if (timer != IntPtr.Zero) Native.CloseHandle(timer);
    }

    /// <summary>One look at the pointer; returns how many ms to wait before the next one.</summary>
    int Tick()
    {
        if (!Native.GetCursorPos(out var p)) return 10;
        RECT m;
        if (!MonitorAt(p, out m))
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!Native.GetMonitorInfo(Native.MonitorFromPoint(p, 2), ref mi)) return 10;
            m = mi.rcMonitor;
        }

        int dist = HotEdgeGeometry.Distance(_kind, p, m);
        bool inZone = HotEdgeGeometry.InZone(_kind, p, m, 1), near = HotEdgeGeometry.InZone(_kind, p, m, NearPx);
        int next = HotEdgeGeometry.NextPollMs(dist, NearPx);
        if (_cfg.HotEdgePressure > 0)
        {
            _gate.Update(HotEdgeGeometry.RawWanted(dist, NearPx), Environment.TickCount64, out var change);
            if (change is { } on) OnUi(on ? StartRaw : StopRaw);
        }
        if (near && !_wasNear && !_overlayVisible())
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(_prewarm, DispatcherPriority.Background);
        _wasNear = near;

        if (!inZone) { _pushX = 0; _pushY = 0; }   // only movement made while sitting on the edge counts
        if (!near) { _armed = true; _dwell.Reset(); return next; }
        if (_overlayVisible()) { _armed = false; _dwell.Reset(); return next; }   // re-arms only after the pointer has left the edge
        if (!inZone || !_armed) { _dwell.Reset(); return next; }
        if ((Native.GetAsyncKeyState(0x01) & 0x8000) != 0) { _dwell.Reset(); return next; }   // dragging/resizing
        if (_cfg.HotEdgeIgnoreFullscreen && ForegroundIsFullscreen(m)) { _dwell.Reset(); return next; }

        if (!_dwell.IsRunning) _dwell.Restart();
        if (_dwell.ElapsedMilliseconds >= _cfg.HotEdgeDwellMs && (_cfg.HotEdgePressure <= 0 || _rawFailed || Pushed() >= _cfg.HotEdgePressure))
        {
            _armed = false; _dwell.Reset();
            long ts = Stopwatch.GetTimestamp();
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => _fire(ts)));
        }
        return next;
    }

    internal static bool ForegroundIsFullscreen(RECT m)
    {
        var fg = Native.GetForegroundWindow();
        if (fg == IntPtr.Zero || !Native.GetWindowRect(fg, out var r)) return false;
        var cls = new System.Text.StringBuilder(64);
        Native.GetClassName(fg, cls, cls.Capacity);
        string c = cls.ToString();
        if (c is "Progman" or "WorkerW" or "Shell_TrayWnd") return false;
        return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom
               && (Native.GetWindowLongPtr(fg, -16).ToInt64() & 0x00C00000) == 0;   // no caption = borderless fullscreen
    }
}

internal enum EdgeKind { None, Top, Bottom, Left, Right, TopLeft, TopRight, BottomLeft, BottomRight }

/// <summary>Pure hot-edge maths (no strings, no API calls), so it can be tested and costs nothing per tick.</summary>
internal static class HotEdgeGeometry
{
    public static EdgeKind ParseEdge(string? s) => s?.ToLowerInvariant() switch
    {
        "bottom" => EdgeKind.Bottom, "top" => EdgeKind.Top, "left" => EdgeKind.Left, "right" => EdgeKind.Right,
        "top-left" => EdgeKind.TopLeft, "top-right" => EdgeKind.TopRight,
        "bottom-left" => EdgeKind.BottomLeft, "bottom-right" => EdgeKind.BottomRight,
        _ => EdgeKind.None
    };

    static bool IsTop(EdgeKind k) => k is EdgeKind.Top or EdgeKind.TopLeft or EdgeKind.TopRight;
    static bool IsBottom(EdgeKind k) => k is EdgeKind.Bottom or EdgeKind.BottomLeft or EdgeKind.BottomRight;
    static bool IsLeft(EdgeKind k) => k is EdgeKind.Left or EdgeKind.TopLeft or EdgeKind.BottomLeft;
    static bool IsRight(EdgeKind k) => k is EdgeKind.Right or EdgeKind.TopRight or EdgeKind.BottomRight;

    /// <summary>Is the pointer within t pixels of the configured edge/corner (t = 1: on the edge itself)?</summary>
    public static bool InZone(EdgeKind k, POINT p, RECT m, int t)
    {
        if (k == EdgeKind.None) return false;
        if (IsTop(k) && !(p.Y < m.Top + t)) return false;
        if (IsBottom(k) && !(p.Y >= m.Bottom - t)) return false;
        if (IsLeft(k) && !(p.X < m.Left + t)) return false;
        if (IsRight(k) && !(p.X >= m.Right - t)) return false;
        return true;
    }

    /// <summary>Pixels from the pointer to the zone's edge (0 = on it); for a corner the larger of the two axes.</summary>
    public static int Distance(EdgeKind k, POINT p, RECT m)
    {
        if (k == EdgeKind.None) return int.MaxValue;
        int d = 0;
        if (IsTop(k)) d = Math.Max(d, p.Y - m.Top);
        if (IsBottom(k)) d = Math.Max(d, m.Bottom - 1 - p.Y);
        if (IsLeft(k)) d = Math.Max(d, p.X - m.Left);
        if (IsRight(k)) d = Math.Max(d, m.Right - 1 - p.X);
        return d;
    }

    /// <summary>How long to sleep before looking at the pointer again: rarely when far away, fast when close.</summary>
    public static int NextPollMs(int distance, int nearPx) => distance <= 0 ? 4 : distance <= nearPx ? 8 : distance <= 3 * nearPx ? 16 : 50;

    /// <summary>Raw mouse input is on already in the mid band, so the overshoot of a fast flick counts towards the pressure.</summary>
    public static bool RawWanted(int distance, int nearPx) => distance <= 3 * nearPx;

    /// <summary>A good registration clears an earlier failure (later attempts may work), a bad one sets it.</summary>
    public static bool RawFailedAfter(bool registered, bool wasFailed) => !registered;

    /// <summary>Raw movement (x, y) counted towards the configured edge/corner.</summary>
    public static int Pushed(EdgeKind k, int x, int y)
    {
        int px = IsLeft(k) ? Math.Max(0, -x) : IsRight(k) ? Math.Max(0, x) : 0;
        int py = IsTop(k) ? Math.Max(0, -y) : IsBottom(k) ? Math.Max(0, y) : 0;
        return px + py;
    }
}

/// <summary>Decides when raw mouse input is on: at once when the pointer gets near, off after it has been away for a while.</summary>
internal sealed class RawInputGate
{
    public const int OffAfterMs = 500;
    bool _on;
    long _awaySince = -1;

    /// <summary>Returns whether raw input should be on now; change is set (true/false) only on the call where that flips.</summary>
    public bool Update(bool near, long nowMs, out bool? change)
    {
        change = null;
        if (near)
        {
            _awaySince = -1;
            if (!_on) { _on = true; change = true; }
        }
        else if (_on)
        {
            if (_awaySince < 0) _awaySince = nowMs;
            else if (nowMs - _awaySince >= OffAfterMs) { _on = false; _awaySince = -1; change = false; }
        }
        return _on;
    }
}

/// <summary>Optional: tap of the Windows key. Uses a low-level keyboard hook, so it is disabled unless configured.</summary>
internal sealed class WinKeyHook : IDisposable
{
    readonly Action _onTap;
    readonly Native.HookProc _proc;
    IntPtr _hook;
    bool _winDown, _otherKey;

    public WinKeyHook(Action onTap)
    {
        _onTap = onTap;
        _proc = Callback;
        _hook = Native.SetWindowsHookEx(13 /*WH_KEYBOARD_LL*/, _proc, Native.GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) Log.Write("keyboard hook failed");
    }

    IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if ((k.flags & 0x10) == 0)   // ignore injected keys
            {
                int msg = wParam.ToInt32();
                bool down = msg == 0x100 || msg == 0x104, up = msg == 0x101 || msg == 0x105;
                bool isWin = k.vkCode == 0x5B || k.vkCode == 0x5C;
                if (isWin)
                {
                    if (down && !_winDown) { _winDown = true; _otherKey = false; }
                    else if (up)
                    {
                        if (_winDown && !_otherKey)
                        {
                            // Press an unassigned key so Windows does not open the Start menu on release.
                            Native.keybd_event(0xE8, 0, 0, UIntPtr.Zero);
                            Native.keybd_event(0xE8, 0, 2, UIntPtr.Zero);
                            System.Windows.Application.Current.Dispatcher.BeginInvoke(_onTap);
                        }
                        _winDown = false;
                    }
                }
                else if (down && _winDown) _otherKey = true;
            }
        }
        return Native.CallNextHookEx(_hook, code, wParam, lParam);
    }

    public void Dispose() { if (_hook != IntPtr.Zero) { Native.UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; } }
}

internal static class HotkeyParser
{
    public static bool TryParse(string s, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        if (string.IsNullOrWhiteSpace(s)) return false;
        foreach (var part in s.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "alt": mods |= 1; break;
                case "ctrl": case "control": mods |= 2; break;
                case "shift": mods |= 4; break;
                case "win": mods |= 8; break;
                default:
                    Key key;
                    if (part.Length == 1 && part[0] >= '0' && part[0] <= '9') key = Key.D0 + (part[0] - '0');   // "1" would parse as the number 1 = Key.Cancel
                    else if (part.All(char.IsAsciiDigit) || !Enum.TryParse(part, true, out key)) return false;
                    vk = (uint)KeyInterop.VirtualKeyFromKey(key);
                    break;
            }
        }
        return vk != 0;
    }
}
