using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using static Native;

/// The strip on the taskbar: a layered child window of Shell_TrayWnd, just left of the tray. Being a child of the
/// taskbar, it hides with it (full-screen apps, auto-hide) and never floats on top of other windows. On the classic
/// taskbar (StartAllBack) the task buttons (MSTaskSwWClass) are narrowed by the strip's width, so nothing is under it.
/// A hidden top-level "host" window owns the timers and recreates the strip when Explorer restarts.
sealed unsafe class Bar {
    static Bar _it;
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    const string HostClass = "tpfanBarHost", StripClass = "tpfanBarStrip";
    const uint TimerLayout = 1, TimerData = 2, TimerProcs = 3;
    const uint WmChargeDone = 0x8001;   // WM_APP + 1: a charge-threshold call finished (posted from its pool thread)

    // Vpn = one NordVPN country flag (Code), Temp = temperature + fan, Battery = charge + rate, Charge = the charge-limit toggle
    enum Kind { Vpn, Mode, Cpu, Disk, Net, Ram, Power, Temp, Battery, Charge }
    /// Gap = space to the next item. Mode items are one per mode (a 3-way switch); Mode holds its name.
    sealed class Item { public Kind Kind; public int X, W, Gap; public string Mode, Code, Tip = ""; }
    string _modeNames = "";   // the modes the switch was laid out for
    bool _timeShown;          // whether the Battery item was laid out with its time to full / empty

    readonly Sensors _s = new Sensors();
    readonly Procs _p = new Procs();   // top processes, sampled only while the mouse is over CPU, disk, RAM or network
    readonly Modes _modes = new Modes();
    readonly Vpn _vpn = new Vpn();
    bool _blink;   // flips every second: a flag that is connecting blinks
    readonly Charge _charge;
    readonly List<Item> _items = new List<Item>();
    IntPtr _host, _strip, _tip, _taskbar, _taskList;
    uint _taskbarCreated;
    int _dpi, _scale = 1, _w, _h, _hover = -1, _posX = int.MinValue, _posY, _cores;
    bool _light, _tracking, _shrunk, _creating;
    int _taskRight;   // the task buttons' right edge as Explorer laid it out, before the strip took its room
    Canvas _canvas;
    IntPtr _memDc, _dib, _bits;

    Bar() { _charge = new Charge(() => PostMessage(_host, WmChargeDone, IntPtr.Zero, IntPtr.Zero)); }

    public static int Run() {
        _it = new Bar();
        return _it.Loop();
    }

    int Loop() {
        var icc = new INITCOMMONCONTROLSEX { dwSize = (uint)sizeof(INITCOMMONCONTROLSEX), dwICC = 0x8 /* ICC_TAB_CLASSES: tooltips */ };
        InitCommonControlsEx(icc);
        IntPtr inst = GetModuleHandle(null);
        Register(HostClass, inst, (IntPtr)(delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&HostProc);
        Register(StripClass, inst, (IntPtr)(delegate* unmanaged<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&StripProc);
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        _host = CreateWindowEx(WS_EX_TOOLWINDOW, HostClass, "tpfan-bar", WS_POPUP, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
        SetTimer(_host, (UIntPtr)TimerLayout, 250, IntPtr.Zero);
        SetTimer(_host, (UIntPtr)TimerData, 1000, IntPtr.Zero);
        EnsureStrip();
        Data();
        while (GetMessage(out var m, IntPtr.Zero, 0, 0) > 0) { TranslateMessage(m); DispatchMessage(m); }
        RestoreTaskList();
        return 0;
    }

    static void Register(string name, IntPtr inst, IntPtr proc) {
        fixed (char* n = name) {
            var wc = new WNDCLASSEXW {
                cbSize = (uint)sizeof(WNDCLASSEXW), lpfnWndProc = proc, hInstance = inst,
                hCursor = LoadCursor(IntPtr.Zero, 32512 /* IDC_ARROW */), lpszClassName = (IntPtr)n,
            };
            RegisterClassEx(wc);
        }
    }

    // ---- window procedures --------------------------------------------------------------------------------

    [UnmanagedCallersOnly]
    static IntPtr HostProc(IntPtr h, uint msg, IntPtr w, IntPtr l) {
        try {
            if (msg == WM_TIMER) {
                if ((uint)w == TimerLayout) _it.Layout();
                else if ((uint)w == TimerProcs) { KillTimer(h, (UIntPtr)TimerProcs); _it.SampleProcs(); }
                else _it.Data();
                return IntPtr.Zero;
            }
            if (msg == WmChargeDone) { _it.Tooltips(); _it.Draw(); return IntPtr.Zero; }
            if (msg == _it?._taskbarCreated && msg != 0) { _it.Recreate(); return IntPtr.Zero; }
            if (msg == WM_DESTROY) { PostQuitMessage(0); return IntPtr.Zero; }
        } catch (Exception e) { Log(e); }
        return DefWindowProc(h, msg, w, l);
    }

    [UnmanagedCallersOnly]
    static IntPtr StripProc(IntPtr h, uint msg, IntPtr w, IntPtr l) {
        try {
            switch (msg) {
                case WM_MOUSEACTIVATE: return (IntPtr)MA_NOACTIVATE;
                case WM_MOUSEMOVE: _it.Hover(_it.Hit(LoWord(l))); return IntPtr.Zero;
                case WM_MOUSELEAVE: _it._tracking = false; _it.Hover(-1); return IntPtr.Zero;
                case WM_LBUTTONUP: _it.Click(_it.Hit(LoWord(l))); return IntPtr.Zero;
                case WM_RBUTTONUP: _it.Menu(); return IntPtr.Zero;
                case WM_DESTROY: if (_it._strip == h) _it._strip = IntPtr.Zero; break;
            }
        } catch (Exception e) { Log(e); }
        return DefWindowProc(h, msg, w, l);
    }

    // ---- strip lifetime and position -----------------------------------------------------------------------

    void EnsureStrip() {
        IntPtr tb = FindWindow("Shell_TrayWnd", null);
        if (tb == IntPtr.Zero) return;
        if (_strip != IntPtr.Zero && IsWindow(_strip) && GetParent(_strip) == tb) return;
        Recreate();
    }

    /// Creating or destroying a child of Explorer's window waits on Explorer, and messages sent to us meanwhile
    /// (TaskbarCreated after a resolution or scaling change) are handled during that wait. A nested call would create
    /// a second strip that nobody tracks, so it is ignored; Layout() catches up if the taskbar changed meanwhile.
    void Recreate() {
        if (_creating) return;
        _creating = true;
        try { CreateStrip(); } finally { _creating = false; }
    }

    /// Destroys any strip on the taskbar other than the current one: a leftover would stay there, frozen.
    void DestroyStrays() {
        IntPtr next = FindWindowEx(_taskbar, IntPtr.Zero, StripClass, null);
        while (next != IntPtr.Zero) {
            IntPtr h = next;
            next = FindWindowEx(_taskbar, h, StripClass, null);
            if (h != _strip) DestroyWindow(h);
        }
    }

    void CreateStrip() {
        if (_strip != IntPtr.Zero && IsWindow(_strip)) DestroyWindow(_strip);
        if (_tip != IntPtr.Zero) { DestroyWindow(_tip); _tip = IntPtr.Zero; }
        _strip = IntPtr.Zero; _posX = int.MinValue; _dpi = 0; _shrunk = false;
        _taskbar = FindWindow("Shell_TrayWnd", null);
        if (_taskbar == IntPtr.Zero) return;
        _strip = CreateWindowEx(WS_EX_LAYERED, StripClass, "tpfan-bar", WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS,
                                0, 0, 1, 1, _taskbar, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        if (_strip == IntPtr.Zero) { Log(new Exception($"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}")); return; }
        _tip = CreateWindowEx(WS_EX_TOPMOST, "tooltips_class32", null, WS_POPUP | TTS_ALWAYSTIP | TTS_NOPREFIX,
                              0, 0, 0, 0, _host, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        SendMessage(_tip, TTM_SETMAXTIPWIDTH, IntPtr.Zero, (IntPtr)600);
        Layout();
        Draw();
    }

    /// Every 250 ms: keep the strip left of the tray, sized to the taskbar, and the task buttons out of its way.
    void Layout() {
        EnsureStrip();
        if (_strip == IntPtr.Zero) return;
        if (!_creating) DestroyStrays();
        IntPtr tray = FindWindowEx(_taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        if (tray == IntPtr.Zero || !GetWindowRect(_taskbar, out var tb) || !GetWindowRect(tray, out var tr)) return;
        if (tb.Height > tb.Width) return;   // vertical taskbar: not supported

        int dpi = (int)GetDpiForWindow(_taskbar); if (dpi == 0) dpi = 96;
        if (dpi != _dpi || tr.Height != _h || _s.CoreLoad.Length != _cores) { _dpi = dpi; _h = tr.Height; Measure(); Draw(); }

        int gap = 2 * _scale, x = tr.Left - _w - gap;
        var p = new POINT { X = x, Y = tr.Top };
        ScreenToClient(_taskbar, ref p);
        if (p.X != _posX || p.Y != _posY) {
            SetWindowPos(_strip, HWND_TOP, p.X, p.Y, _w, _h, SWP_NOACTIVATE);
            _posX = p.X; _posY = p.Y;
        }
        ShrinkTaskList(x - gap);
    }

    void ShrinkTaskList(int limit) {
        IntPtr rebar = FindWindowEx(_taskbar, IntPtr.Zero, "ReBarWindow32", null);
        IntPtr task = rebar == IntPtr.Zero ? IntPtr.Zero : FindWindowEx(rebar, IntPtr.Zero, "MSTaskSwWClass", null);
        if (task == IntPtr.Zero || !GetWindowRect(task, out var ts) || limit <= ts.Left) return;
        if (ts.Right < limit) {
            // the strip got narrower (the battery time went away): give back what we took, up to Explorer's own edge.
            // If this run didn't take it (an earlier bar was killed, or the strip was recreated), Explorer's edge is
            // unknown: then up to the next band in the rebar, or the rebar's end if there is none.
            if (!_shrunk || task != _taskList) _taskRight = FreeEdge(rebar, task, ts.Right);
            limit = Math.Min(limit, _taskRight);
            if (ts.Right >= limit) return;
        } else if (ts.Right == limit) return;
        else _taskRight = ts.Right;   // Explorer's width, before we shrink it
        var q = new POINT { X = ts.Left, Y = ts.Top };
        ScreenToClient(rebar, ref q);
        MoveWindow(task, q.X, q.Y, limit - ts.Left, ts.Height, true);
        _taskList = task; _shrunk = true;
    }

    /// Where the task buttons could end: the left edge of the first other visible band in the rebar to their right,
    /// or the rebar's right edge.
    static int FreeEdge(IntPtr rebar, IntPtr task, int from) {
        int edge = GetWindowRect(rebar, out var rb) ? rb.Right : from;
        for (IntPtr h = FindWindowEx(rebar, IntPtr.Zero, null, null); h != IntPtr.Zero; h = FindWindowEx(rebar, h, null, null))
            if (h != task && IsWindowVisible(h) && GetWindowRect(h, out var r) && r.Left >= from && r.Left < edge) edge = r.Left;
        return edge;
    }

    /// On exit: give the task buttons their full width back (Explorer would also do it at its next layout).
    void RestoreTaskList() {
        if (!_shrunk || !IsWindow(_taskList)) return;
        IntPtr rebar = GetParent(_taskList);
        if (!GetWindowRect(rebar, out var rb) || !GetWindowRect(_taskList, out var ts)) return;
        var q = new POINT { X = ts.Left, Y = ts.Top };
        ScreenToClient(rebar, ref q);
        MoveWindow(_taskList, q.X, q.Y, rb.Right - ts.Left, ts.Height, true);
    }

    // ---- layout of the items ---------------------------------------------------------------------------------

    int S(int v) => v * _scale;
    int BigY => (_h - S(PixelFont.Big.Height)) / 2;
    int Dia => Math.Min(S(18), _h - S(6));
    int NumBox(string widest) => S(PixelFont.Big.Width(widest));
    int NetNum => S(Math.Max(PixelFont.Net.Width("99.9"), PixelFont.Net.Width("999")));
    int NetUnitW => S(new[] { "Kb", "Mb", "Gb" }.Max(u => PixelFont.NetUnit.Width(u)));
    int NetArrowW => S(PixelFont.NetUnit.Width("^"));
    int NetShift => NetNum + S(2);   // a diagonal: the receive line's number starts where the send line's unit does

    void Measure() {
        _scale = Math.Max(1, (int)Math.Round(_dpi / 96.0));
        _cores = Math.Max(1, _s.CoreLoad.Length == 0 ? 6 : _s.CoreLoad.Length);
        int unitGap = S(2);
        _timeShown = TimeShown;
        var widths = new (Kind, int)[] {
            (Kind.Cpu, _cores * S(3) + (_cores - 1) * S(1)),
            (Kind.Disk, Dia),
            (Kind.Net, NetShift + NetArrowW + S(3) + NetNum + S(2) + NetUnitW),
            (Kind.Ram, Dia),
            (Kind.Power, NumBox("88") + unitGap + UnitW("W")),
            (Kind.Temp, TempW + S(8) + NumBox("8888") + unitGap + UnitW("rpm")),   // temperature + fan
            (Kind.Battery, PctW + (_timeShown ? S(6) + TimeW : 0)),   // charge, then the time to full / empty if any
            (Kind.Charge, ChargeW),   // charge-limit toggle, coloured by the battery rate
        };
        _items.Clear();
        int x = S(2);   // left margin: the strip already keeps a gap from the task buttons (Layout)
        // NordVPN: one flag per country, when the app is installed.
        if (Vpn.Installed)
            for (int i = 0; i < Vpn.Countries.Length; i++) {
                int gap = i == Vpn.Countries.Length - 1 ? S(10) : S(5);
                _items.Add(new Item { Kind = Kind.Vpn, Code = Vpn.Countries[i].Code, X = x, W = FlagW, Gap = gap });
                x += FlagW + gap;
            }
        // The mode switch: one letter per mode in tpfan's config, close together.
        var names = _modes.All.Count > 0 ? _modes.All.Select(m => m.Name).ToList() : new List<string> { null };
        _modeNames = string.Join(",", names);
        for (int i = 0; i < names.Count; i++) {
            int w = S(PixelFont.Big.Width(Letter(names[i])));
            int gap = i == names.Count - 1 ? S(10) : S(6);
            _items.Add(new Item { Kind = Kind.Mode, Mode = names[i], X = x, W = w, Gap = gap });
            x += w + gap;
        }
        foreach (var (k, w) in widths) { _items.Add(new Item { Kind = k, X = x, W = w, Gap = S(10) }); x += w + S(10); }
        _w = x - S(10) + S(6);
        if (_canvas == null || _canvas.W != _w || _canvas.H != _h) {
            _canvas = new Canvas(_w, _h);
            if (_memDc != IntPtr.Zero) { DeleteObject(_dib); DeleteDC(_memDc); }
            _memDc = CreateCompatibleDC(IntPtr.Zero);
            var bmi = new BITMAPINFOHEADER { biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = _w, biHeight = -_h, biPlanes = 1, biBitCount = 32 };
            _dib = CreateDIBSection(_memDc, bmi, 0, out _bits, IntPtr.Zero, 0);
            SelectObject(_memDc, _dib);
        }
        SyncTools(true);
    }

    /// An item's mouse area: half the gap on each side (the strip's margin at the ends), so neighbours never overlap.
    (int Left, int Right) Area(int i) {
        var it = _items[i];
        int left = i == 0 ? 0 : it.X - _items[i - 1].Gap / 2;
        int right = i == _items.Count - 1 ? _w : it.X + it.W + (it.Gap + 1) / 2;
        return (left, right);
    }

    int Hit(int x) {
        for (int i = 0; i < _items.Count; i++) { var (a, b) = Area(i); if (x >= a && x < b) return i; }
        return -1;
    }

    static string Letter(string mode) =>
        mode != null && mode.Length > 0 && PixelFont.Big.Has(char.ToUpperInvariant(mode[0])) && char.IsLetter(mode[0]) ? char.ToUpperInvariant(mode[0]).ToString() : "?";

    // ---- data and drawing ------------------------------------------------------------------------------------

    bool ProcsWanted => _hover >= 0 && _hover < _items.Count && _items[_hover].Kind is Kind.Cpu or Kind.Ram or Kind.Net or Kind.Disk;

    /// A process snapshot for the hovered tooltip, then the tooltip text again.
    void SampleProcs() { if (!ProcsWanted) return; _p.Sample(); Tooltips(); }

    void Data() {
        if (ProcsWanted) _p.Sample();
        _s.Read();
        _modes.Refresh();
        _vpn.Refresh(_s.NordTunnel);
        _blink = !_blink;
        _charge.Refresh(_s.Ac);   // once a minute and after a plug or unplug (it goes through the EC)
        _light = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) is int v && v == 1;
        if (_strip == IntPtr.Zero) return;
        string names = _modes.All.Count > 0 ? string.Join(",", _modes.All.Select(m => m.Name)) : "";
        if ((_s.CoreLoad.Length != 0 && _s.CoreLoad.Length != _cores) || names != _modeNames || TimeShown != _timeShown) {
            Measure();
            Layout();   // move the strip to its new width now, not at the next 250 ms tick
        }
        Tooltips();
        Draw();
    }

    void Draw() {
        if (_strip == IntPtr.Zero || _canvas == null) return;
        var c = _canvas; bool l = _light;
        c.Clear();
        if (_hover >= 0 && _hover < _items.Count) {
            var hi = _items[_hover];
            int pad = Math.Min(S(4), hi.Gap / 2);
            c.Fill(hi.X - pad, S(2), hi.W + 2 * pad, _h - S(4), Palette.Hover(l));
        }
        foreach (var it in _items) {
            int x = it.X;
            switch (it.Kind) {
                case Kind.Vpn: {
                    // lit: connected there (both: connected elsewhere); blinking: connecting or disconnecting; dim: not connected
                    c.Flag(x, BigY, FlagW, S(PixelFont.Big.Height), _vpn.Lit(it.Code) || (_vpn.Blinks(it.Code) && _blink) ? 1 : 0.35, Canvas.FlagOf(it.Code));
                    break;
                }
                case Kind.Mode: {
                    // lit: the mode tpfan has applied; grey: the one asked for, still being applied; dim: the others
                    string applied = _s.ModeApplied, requested = _modes.Requested;
                    var color = it.Mode != null && it.Mode == applied && applied == requested ? Palette.Mode(it.Mode, l)
                              : it.Mode != null && it.Mode == requested ? Palette.Grey(l)
                              : Palette.Dim(l);
                    c.Text(PixelFont.Big, Letter(it.Mode), x, BigY, _scale, color);
                    break;
                }
                case Kind.Cpu: {
                    int bh = Math.Min(S(18), _h - S(6));
                    var loads = _s.CoreLoad.Length == _cores ? _s.CoreLoad : new double[_cores];
                    c.Bars(loads, x, (_h - bh) / 2, S(3), S(1), bh, Palette.CpuBars(l), Palette.Track(l));
                    break;
                }
                case Kind.Disk: c.Pie(_s.DiskActive, x, (_h - Dia) / 2, Dia, S(1), Palette.Disk(l), Palette.Disk(l)); break;
                case Kind.Ram: c.Pie(_s.RamPercent, x, (_h - Dia) / 2, Dia, S(1), Palette.Ram(l), Palette.Ram(l)); break;
                case Kind.Net: {
                    // send top left, receive bottom right (their numbers share no columns)
                    int lh = S(PixelFont.Net.Height);
                    int gap = Math.Clamp(_h - 2 * lh, S(1), S(4)), top = Math.Max(0, (_h - 2 * lh - gap) / 2);
                    NetLine(x, top, _s.SendBps, "^", Palette.Send(l));
                    NetLine(x + NetShift, top + lh + gap, _s.RecvBps, "v", Palette.Recv(l));
                    break;
                }
                case Kind.Power: Number(x, NumBox("88"), double.IsNaN(_s.CpuW) ? "--" : Num(_s.CpuW), "W", Palette.Cpu(l)); break;
                case Kind.Temp:
                    // temperature, then fan speed, as one item (one hover area and tooltip)
                    Number(x, NumBox("100"), double.IsNaN(_s.Tctl) ? "--" : Math.Round(_s.Tctl).ToString("0", Inv), "o",
                           double.IsNaN(_s.Tctl) ? Palette.Grey(l) : _s.Tctl >= 95 ? Palette.Red(l) : _s.Tctl >= 85 ? Palette.Yellow(l) : Palette.Text(l));
                    // fan: white = BIOS curve, yellow = tpfan holds a step above it, red = the long-load boost,
                    // grey = the reading is over 15 s old (tpfan paused longer than an error back-off)
                    Number(x + TempW + S(8), NumBox("8888"), _s.Rpm < 0 ? "--" : _s.Rpm.ToString(Inv), "rpm",
                           _s.RpmStale ? Palette.Grey(l) : _s.FanBoost ? Palette.Red(l) : _s.FanForced ? Palette.Yellow(l) : Palette.Text(l));
                    break;
                case Kind.Battery: {
                    // charge, then the time to full or empty, as one item (one hover area and tooltip)
                    int p = _s.Percent;
                    var color = p < 0 ? Palette.Grey(l) : p <= 15 && !_s.Ac ? Palette.Red(l) : p <= 30 && !_s.Ac ? Palette.Amber(l) : Palette.Text(l);
                    Number(x, NumBox("100"), p < 0 ? "--" : p.ToString(Inv), "%", color);
                    // left-aligned; nothing when plugged in and idle, a grey -:-- until there is a rate
                    if (_timeShown) {
                        double h = BatteryHours;
                        c.Text(PixelFont.Big, double.IsNaN(h) ? "-:--" : Clock(h), x + PctW + S(6), BigY, _scale, double.IsNaN(h) ? Palette.Grey(l) : color);
                    }
                    break;
                }
                case Kind.Charge: ChargeIcon(x); break;
            }
        }
        Present();
    }

    int FlagW => S(21);   // 3:2, as tall as the digits
    int ChargeW => S(13);   // a 9-wide battery, with the limit line 2 wider on each side

    /// The charge limit: a small upright battery, its colour the battery rate (see RateColor). Its shape is the
    /// limit: off = dim fill to the top (charges to 100 %); on = filled up to a bar that sticks out on both sides
    /// (the stop level; placed for legibility, not to scale); empty while reading or setting, or when it can't be
    /// read or set (the tooltip says why).
    void ChargeIcon(int x) {
        var c = _canvas; bool l = _light;
        var st = _charge.Now;
        int t = _scale, h = Math.Min(S(20), _h - S(4)), y = (_h - h) / 2;
        int bw = S(9), nubW = S(3), nubH = S(2), bx = x + S(2), by = y + nubH, bh = h - nubH;
        var color = RateColor();
        c.Fill(bx + (bw - nubW) / 2, y, nubW, nubH, color);
        c.Fill(bx, by, bw, t, color); c.Fill(bx, by + bh - t, bw, t, color);
        c.Fill(bx, by, t, bh, color); c.Fill(bx + bw - t, by, t, bh, color);
        int ix = bx + 2 * t, iw = bw - 4 * t, iy = by + 2 * t, ib = by + bh - 2 * t;   // inside, 1 px from the outline
        if (st == Charge.State.Off) c.Fill(ix, iy, iw, ib - iy, Palette.Dim(l));
        else if (st == Charge.State.On) {
            int ly = by + bh / 3;
            c.Fill(x, ly, ChargeW, 2 * t, color);
            c.Fill(ix, ly + 3 * t, iw, ib - (ly + 3 * t), color);
        }
    }

    /// One network line: arrow (centred on the digits), number (7x13, right-aligned), unit (9 high, on the number's baseline).
    void NetLine(int x, int y, double bps, string arrow, Rgba color) {
        var (num, unit) = NetParts(bps);
        int nx = x + NetArrowW + S(3), h = PixelFont.Net.Height;
        _canvas.Text(PixelFont.NetUnit, arrow, x, y + S((h - 4) / 2), _scale, color);
        _canvas.Text(PixelFont.Net, num, nx + NetNum - S(PixelFont.Net.Width(num)), y, _scale, color);
        unit = unit[..^2];   // "Kbps" -> "Kb": the tooltip has the full unit
        _canvas.Text(PixelFont.NetUnit, unit, nx + NetNum + S(2), y + S(h - 1 - PixelFont.NetUnitBaseline), _scale, color);
    }

    int PctW => NumBox("100") + S(2) + UnitW("%");   // the charge part of the Battery item
    int TimeW => NumBox("88:88");                    // its time to full / empty
    /// The time to full or empty is shown only while charging or discharging; otherwise the Battery item narrows to
    /// the charge alone (re-measured when this changes).
    bool TimeShown => _s.Percent >= 0 && (_s.Charging || _s.Discharging);

    /// Where charging ends: the charge limit's stop level while it is on, else 100 %.
    int ChargeTarget => _charge.Now == Charge.State.On && _charge.CurStop is > 0 and < 100 ? _charge.CurStop : 100;
    /// Hours to the charge target while charging, to empty while discharging; NaN if unknown or idle.
    double BatteryHours => _s.Charging ? _s.HoursTo(ChargeTarget) : _s.Discharging ? _s.HoursLeft : double.NaN;
    /// "h:mm", at most 99:59.
    static string Clock(double h) { int m = Math.Min((int)Math.Round(h * 60), 99 * 60 + 59); return $"{m / 60}:{m % 60:00}"; }
    int TempW => NumBox("100") + S(2) + UnitW("o");   // the temperature part of the Temp item

    /// The battery rate as a colour, for the charge-limit icon. Discharging runs warm: yellow (light use) -> orange
    /// (18 W) -> red (35 W and more). Charging runs green -> cyan (45 W). White when plugged in and idle, grey with
    /// no battery.
    Rgba RateColor() {
        bool l = _light;
        double w = Math.Abs(_s.RateW);
        if (_s.Percent < 0) return Palette.Grey(l);
        bool idle = double.IsNaN(w) || w < 0.05 || (!_s.Charging && !_s.Discharging);
        if (idle) return Palette.Text(l);
        return _s.Charging
            ? (l ? Rgba.Scale(w, (5, 0x107C10), (45, 0x006E8C)) : Rgba.Scale(w, (5, 0x74E27E), (45, 0x4FD8FF)))
            : (l ? Rgba.Scale(w, (5, 0x8A6A00), (18, 0xB35C00), (35, 0xC42B1C)) : Rgba.Scale(w, (5, 0xFFE066), (18, 0xFF9A3C), (35, 0xFF4A3D)));
    }

    /// A big number right-aligned in its box, then a small unit on the same baseline.
    /// Units are in the Unit font, on the digits' baseline; the degree sign sits at the digits' top.
    void Number(int x, int box, string text, string unit, Rgba color) {
        int w = S(PixelFont.Big.Width(text));
        _canvas.Text(PixelFont.Big, text, x + box - w, BigY, _scale, color);
        if (unit == "o") _canvas.Text(PixelFont.Unit, unit, x + box + S(2), BigY, _scale, color);
        else _canvas.Text(PixelFont.Unit, unit, x + box + S(2), BigY + S(PixelFont.Big.Height - 1 - PixelFont.UnitBaseline), _scale, color);
    }

    int UnitW(string unit) => S(PixelFont.Unit.Width(unit));

    void Present() {
        fixed (uint* src = _canvas.Px) Buffer.MemoryCopy(src, (void*)_bits, (long)_w * _h * 4, (long)_w * _h * 4);
        var size = new SIZE { cx = _w, cy = _h };
        var zero = new POINT();
        var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 /* AC_SRC_ALPHA */ };
        UpdateLayeredWindow(_strip, IntPtr.Zero, IntPtr.Zero, size, _memDc, zero, 0, blend, ULW_ALPHA);
    }

    // ---- mouse ---------------------------------------------------------------------------------------------

    void Hover(int i) {
        if (!_tracking && i >= 0) {
            var t = new TRACKMOUSEEVENT { cbSize = (uint)sizeof(TRACKMOUSEEVENT), dwFlags = TME_LEAVE, hwndTrack = _strip };
            _tracking = TrackMouseEvent(ref t);
        }
        if (i == _hover) return;
        bool was = ProcsWanted;
        _hover = i;
        if (ProcsWanted && !was) {   // a baseline now, CPU shares 0.5 s later, then every second with Data()
            _p.Reset(); _p.Sample(); Tooltips();
            SetTimer(_host, (UIntPtr)TimerProcs, 500, IntPtr.Zero);
        } else if (!ProcsWanted && was) _p.Reset();
        Draw();
    }

    void Click(int i) {
        if (i < 0) return;
        if (_items[i].Kind == Kind.Vpn) {
            _vpn.Click(_items[i].Code); Tooltips(); Draw();
        } else if (_items[i].Kind == Kind.Mode) {
            _modes.Refresh();
            string mode = _items[i].Mode;
            if (mode != null && mode != _modes.Requested && _modes.Request(mode)) { Tooltips(); Draw(); }
        } else if (_items[i].Kind is Kind.Cpu or Kind.Disk or Kind.Net or Kind.Ram) {
            ShellExecute(IntPtr.Zero, "open", "taskmgr.exe", null, null, 1);
        } else if (_items[i].Kind == Kind.Temp) {
            ShellExecute(IntPtr.Zero, "open", Path.Combine(Sensors.TpfanDir, "tpfan.log"), null, null, 1);
        } else if (_items[i].Kind == Kind.Charge) {
            _charge.Click(); Tooltips(); Draw();
        }
    }

    void Menu() {
        IntPtr m = CreatePopupMenu();
        AppendMenu(m, MF_STRING, (UIntPtr)1, "Task Manager");
        AppendMenu(m, MF_STRING, (UIntPtr)2, "tpfan log");
        AppendMenu(m, MF_SEPARATOR, UIntPtr.Zero, null);
        AppendMenu(m, MF_STRING, (UIntPtr)3, "Exit");
        GetCursorPos(out var p);
        SetForegroundWindow(_host);
        int cmd = TrackPopupMenu(m, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN, p.X, p.Y, 0, _host, IntPtr.Zero);
        DestroyMenu(m);
        if (cmd == 1) ShellExecute(IntPtr.Zero, "open", "taskmgr.exe", null, null, 1);
        else if (cmd == 2) ShellExecute(IntPtr.Zero, "open", Path.Combine(Sensors.TpfanDir, "tpfan.log"), null, null, 1);
        else if (cmd == 3) { RestoreTaskList(); if (_strip != IntPtr.Zero) DestroyWindow(_strip); DestroyWindow(_host); }
    }

    // ---- tooltips ------------------------------------------------------------------------------------------

    void Tooltips() {
        foreach (var it in _items) it.Tip = TipFor(it);
        SyncTools(false);
    }

    /// Adds the tools (one per item) when the layout changes, else only updates their text.
    void SyncTools(bool rects) {
        if (_tip == IntPtr.Zero || _strip == IntPtr.Zero) return;
        for (int i = 0; i < _items.Count; i++) {
            var it = _items[i];
            IntPtr text = Marshal.StringToHGlobalUni(it.Tip.Length == 0 ? " " : it.Tip);
            try {
                var ti = new TOOLINFOW {
                    cbSize = (uint)sizeof(TOOLINFOW), uFlags = TTF_SUBCLASS, hwnd = _strip, uId = (IntPtr)(i + 1),
                    rect = new RECT { Left = Area(i).Left, Top = 0, Right = Area(i).Right, Bottom = _h }, lpszText = text,
                };
                if (rects) { SendMessage(_tip, TTM_DELTOOLW, IntPtr.Zero, (IntPtr)(&ti)); SendMessage(_tip, TTM_ADDTOOLW, IntPtr.Zero, (IntPtr)(&ti)); }
                else SendMessage(_tip, TTM_UPDATETIPTEXTW, IntPtr.Zero, (IntPtr)(&ti));
            } finally { Marshal.FreeHGlobal(text); }
        }
    }

    string TipFor(Item item) {
        switch (item.Kind) {
            case Kind.Vpn: return VpnTip(item.Code);
            case Kind.Mode: {
                if (item.Mode == null) return "No CPU modes in tpfan's config";
                string applied = _s.ModeApplied, requested = _modes.Requested;
                var summary = _modes.All.Find(m => m.Name == item.Mode).Summary;
                string state = item.Mode == applied && applied == requested ? "active"
                             : item.Mode == requested ? (applied == null ? "selected, but tpfan is not applying it" : "switching…")
                             : "click to switch";
                return $"{item.Mode} ({state})" + (summary != null ? "\n" + summary : "")
                       + (item.Mode == applied && _s.SmuError ? "\nSMU error: see the tpfan log" : "");
            }
            case Kind.Cpu:
                return $"CPU {Pct(_s.CpuTotal)}" + (_s.CoreLoad.Length == 0 ? "" : "\nCores " + string.Join(" ", _s.CoreLoad.Select(c => c.ToString("0", Inv))) + " %")
                       + (!ProcsWanted ? "" : "\n\nTop processes (CPU)" + (!_p.CpuReady ? Rows(Array.Empty<Procs.Row>(), null, "measuring…") : Rows(_p.TopCpu, r => r.Value.ToString("0.0", Inv) + " %")))
                       + "\nClick: Task Manager";
            case Kind.Disk: return $"Disk active {Pct(_s.DiskActive)}\nRead {Bytes(_s.DiskRead)}, write {Bytes(_s.DiskWrite)}"
                       + (!ProcsWanted ? "" : "\n\nTop processes (read / write; cached writes count as System)"
                          + (_p.TopDisk == null ? Rows(Array.Empty<Procs.Row>(), null, "n/a: tpfan's io.txt is missing or old") : Rows(_p.TopDisk, r => $"{Bytes(r.Send)} / {Bytes(r.Recv)}")));
            case Kind.Net: return $"Network{(_s.NetNames.Length > 0 ? $" ({_s.NetNames})" : "")}\nSend {NetLong(_s.SendBps)}\nReceive {NetLong(_s.RecvBps)}"
                       + (!ProcsWanted ? "" : "\n\nTop processes (▲ send ▼ receive)"
                          + (_p.TopNet == null ? Rows(Array.Empty<Procs.Row>(), null, "n/a: tpfan's io.txt is missing or old") : Rows(_p.TopNet, r => $"▲{NetLong(r.Send)} ▼{NetLong(r.Recv)}")));
            case Kind.Ram: return $"Memory {Pct(_s.RamPercent)} in use\n{Gb(_s.RamUsed)} of {Gb(_s.RamTotal)} GB\nCommitted {Gb(_s.CommitUsed)} of {Gb(_s.CommitLimit)} GB"
                       + (!ProcsWanted ? "" : "\n\nTop processes (private memory)" + Rows(_p.TopRam, r => r.Value >= 1L << 30 ? Gb(r.Value) + " GB" : (r.Value / (1 << 20)).ToString("0", Inv) + " MB"));
            case Kind.Power: return (double.IsNaN(_s.CpuW) ? "CPU power n/a" : $"CPU package power {_s.CpuW.ToString("0.0", Inv)} W")
                       + "\n" + (double.IsNaN(_s.ClockMHz) ? "Clock n/a"
                                 : $"Clock {Ghz(_s.ClockMHz)} average" + (double.IsNaN(_s.ClockMaxMHz) ? "" : $", fastest thread {Ghz(_s.ClockMaxMHz)}"))
                       + "\n" + _s.Fan;
            case Kind.Temp:
                return (double.IsNaN(_s.Tctl) ? "CPU temperature n/a" : $"CPU temperature (Tctl) {_s.Tctl.ToString("0.0", Inv)} °C")
                       + "\n" + _s.Fan + (_s.FanPaused && _s.Rpm >= 0 ? $", last reading {_s.Rpm} rpm" : "")
                       + (_s.RpmStale || _s.FanBoost ? "" : _s.FanForced ? "\ntpfan holds it above the BIOS curve" : "\nBIOS fan curve")
                       + (_s.RpmStale || _s.BoostTip == "" ? "" : "\n" + _s.BoostTip)
                       + "\nClick: tpfan log";
            case Kind.Battery: return BatteryTip();
            case Kind.Charge: return RateTip() + _charge.Now switch {
                Charge.State.On => $"Charge limit on: charges when below {_charge.CurStart} %, stops at {_charge.CurStop} %\nClick: no limit (charge to 100 %)",
                Charge.State.Off => $"Charge limit off: charges to 100 %\nClick: keep it between {Charge.Start} and {Charge.Stop} %",
                Charge.State.Busy => "Charge limit: setting…",
                Charge.State.Error => $"Charge limit n/a: {_charge.Error}\nClick: try again",
                _ => "Charge limit: reading…",
            };
        }
        return "";
    }

    /// The flag's tooltip: what NordVPN is doing (with the server's name), then what a click does.
    string VpnTip(string code) {
        string name = Vpn.NameOf(code), server = _vpn.Server.Length > 0 ? _vpn.Server : "a server the log doesn't name";
        string click = $"\nClick: the fastest server in {name}";
        if (_vpn.Pending == code)
            return _vpn.Disconnecting ? "NordVPN: disconnecting…"
                 : $"NordVPN: connecting to {(_vpn.Code == code && _vpn.Server.Length > 0 ? _vpn.Server : "the fastest server in " + name)}…";
        if (_vpn.Pending != null && _vpn.Disconnecting) return "NordVPN: disconnecting…" + click;
        if (_vpn.Connecting) return $"NordVPN: connecting{(_vpn.Server.Length > 0 ? " to " + _vpn.Server : "")}…" + click;
        if (_vpn.Connected == code) return $"NordVPN: connected to {server}\nClick: disconnect";
        if (_vpn.Connected != null) return $"NordVPN: connected to {server}" + click;
        return "NordVPN: not connected" + click;
    }

    /// The rate line that heads the charge-limit tooltip (the icon's colour), with its newline; "" with no battery.
    string RateTip() {
        if (_s.Percent < 0) return "";
        double w = Math.Abs(_s.RateW);
        if (_s.Charging && !double.IsNaN(w)) return $"Charging {w.ToString("0.0", Inv)} W\n";
        if (_s.Discharging && !double.IsNaN(w)) return $"Using {w.ToString("0.0", Inv)} W\n";
        return _s.Ac ? "Plugged in, not charging\n" : "";
    }

    string BatteryTip() {
        if (_s.Percent < 0) return "No battery";
        string t = $"Battery {_s.Percent} %";
        double w = Math.Abs(_s.RateW);
        double h = BatteryHours;
        int target = ChargeTarget;
        if (_s.Charging && !double.IsNaN(w)) t += $"\nCharging {w.ToString("0.0", Inv)} W"
            + (double.IsNaN(h) ? "" : target < 100 ? $", {target} % (charge limit) in {Dur(h)}" : $", full in {Dur(h)}");
        else if (_s.Discharging && !double.IsNaN(w)) t += $"\nUsing {w.ToString("0.0", Inv)} W" + (double.IsNaN(h) ? "" : $", {Dur(h)} left");
        else t += _s.Ac ? "\nPlugged in, not charging" : "";
        if (_s.Ac && _charge.AdapterW > 0) t += $"\nCharger {_charge.AdapterW} W";
        return t;
    }

    // ---- formatting ----------------------------------------------------------------------------------------

    /// Whole watts, capped at 99: "4", "28".
    static string Num(double v) => Math.Min(Math.Round(v, MidpointRounding.AwayFromZero), 99).ToString("0", Inv);
    /// One line per process: value, then name (and how many processes share it). Always 6 lines (blank ones after
    /// the last process, or after a note such as "none"), so the tooltip keeps its height as the list changes.
    static string Rows(Procs.Row[] rows, Func<Procs.Row, string> value, string empty = "none") {
        var lines = rows.Length == 0 ? new List<string> { "  " + empty } : rows.Select(r => $"  {value(r)}   {Procs.Label(r)}").ToList();
        while (lines.Count < 6) lines.Add(" ");
        return string.Concat(lines.Select(l => "\n" + l));
    }

    static string Ghz(double mhz) => (mhz / 1000).ToString("0.00", Inv) + " GHz";
    static string Pct(double v) => double.IsNaN(v) ? "n/a" : v.ToString("0", Inv) + " %";
    static string Gb(double bytes) => (bytes / (1L << 30)).ToString("0.0", Inv);
    static string Bytes(double b) =>
        double.IsNaN(b) ? "n/a" : b < 1024 * 1024 ? $"{(b / 1024).ToString("0", Inv)} KB/s" : $"{(b / 1024 / 1024).ToString("0.0", Inv)} MB/s";

    /// Task Manager's network units: bits per second, decimal.
    static (double, string) NetUnit(double bps) => bps >= 999.5e6 ? (bps / 1e9, "Gbps") : bps >= 999.5e3 ? (bps / 1e6, "Mbps") : (bps / 1e3, "Kbps");
    /// Number and unit: whole Kbps; Mbps and Gbps with one decimal below 100.
    static (string, string) NetParts(double bps) {
        if (double.IsNaN(bps)) return ("--", "Kbps");
        var (v, u) = NetUnit(bps);
        return (u == "Kbps" ? Math.Round(v).ToString("0", Inv) : v.ToString(v < 100 ? "0.0" : "0", Inv), u);
    }
    static string NetLong(double bps) { if (double.IsNaN(bps)) return "n/a"; var (n, u) = NetParts(bps); return $"{n} {u}"; }

    static string Dur(double h) { int m = (int)Math.Round(h * 60); return m >= 60 ? $"{m / 60} h {m % 60:00} min" : $"{m} min"; }

    internal static void Log(Exception e) {
        try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "tpfan-bar.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {e}\n"); } catch { }
    }
}
