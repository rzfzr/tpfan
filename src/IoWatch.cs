using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

/// Per-process network and disk traffic for tpfan-bar's tooltips. Windows has no per-process counters for either;
/// Task Manager and Resource Monitor count kernel ETW events, which needs admin, so the service (SYSTEM) runs one
/// real-time session, "tpfan-io", with two providers, each filtered by ETW to the events used:
/// - Microsoft-Windows-Kernel-Network: TCP send 10 (IPv4) / 26 (IPv6), receive 11 / 27; UDP send 42 / 58, receive
///   43 / 59. Payload: process id (uint32), size (uint32), ... The header's process id is often not the owner, so the
///   payload's is used. (Event 18, "copied on behalf of", would be ~10 times the receive events: filtered out.)
/// - Microsoft-Windows-Kernel-Disk: read 10, write 11. Payload (48 bytes here): disk, IRP flags, size (uint32 at 8),
///   offset, ... No thread id in this Windows build, so the header's process id is used: reads land on the process
///   that issued them; writes from the file cache land on System (pid 4), as in Task Manager.
/// Every second the top processes of each go to io.txt: "n <pid> <send B/s> <receive B/s> <name>" and
/// "d <pid> <read B/s> <write B/s> <name>". Idle network and disk = no events = no work.
sealed unsafe class IoWatch : IDisposable {
    static readonly Guid KernelNetwork = new Guid("7DD42A49-5329-4832-8DFD-43D979153A88");
    static readonly Guid KernelDisk = new Guid("C7BDE69A-E1E0-4177-B6EF-283AD1525271");

    readonly EtwSession _etw;
    readonly string _file;
    readonly Timer _timer;
    readonly object _lock = new object();
    Dictionary<uint, (long a, long b)> _net = new(), _disk = new();
    long _since = Environment.TickCount64;
    public long Events;

    public IoWatch(string dir, string session = "tpfan-io") {
        _file = Path.Combine(dir, "io.txt");
        _etw = new EtwSession(session);
        try {
            _etw.Enable(KernelNetwork, 0x10 | 0x20, 4, new ushort[] { 10, 11, 26, 27, 42, 43, 58, 59 }, "Kernel-Network");   // keywords IPv4 | IPv6
            _etw.Enable(KernelDisk, 0, 5, new ushort[] { 10, 11 }, "Kernel-Disk");
            _etw.Start(OnEvent);
        } catch { _etw.Dispose(); throw; }
        _timer = new Timer(_ => Write(), null, 1000, 1000);
    }

    void OnEvent(byte* rec) {
        ushort id = EtwSession.Id(rec);
        byte* d = EtwSession.Data(rec); int n = EtwSession.DataLength(rec);
        if (d == null) return;
        Guid p = EtwSession.Provider(rec);
        if (p == KernelNetwork) {
            if (n < 8) return;
            bool send = id is 10 or 26 or 42 or 58;
            Add(true, *(uint*)d, *(uint*)(d + 4), send);
        } else if (p == KernelDisk) {
            if (n < 12) return;
            Add(false, EtwSession.HeaderPid(rec), *(uint*)(d + 8), id == 10);
        }
    }

    void Add(bool net, uint pid, uint size, bool first) {
        lock (_lock) {
            Events++;
            var m = net ? _net : _disk;   // read under the lock: Write swaps them
            m.TryGetValue(pid, out var v);
            m[pid] = first ? (v.a + size, v.b) : (v.a, v.b + size);
        }
    }

    void Write() {
        Dictionary<uint, (long a, long b)> net, disk;
        long now = Environment.TickCount64, ms;
        lock (_lock) { net = _net; disk = _disk; _net = new(); _disk = new(); ms = Math.Max(1, now - _since); _since = now; }
        if (now - _namesAt > 60_000) { _names.Clear(); _namesAt = now; }   // ids get reused
        var sb = new StringBuilder();
        void Lines(char kind, Dictionary<uint, (long a, long b)> map) {
            foreach (var (pid, (a, b)) in map.OrderByDescending(kv => kv.Value.a + kv.Value.b).Take(12))
                sb.Append(kind).Append(' ').Append(pid).Append(' ').Append(a * 1000 / ms).Append(' ').Append(b * 1000 / ms)
                  .Append(' ').Append(Name(pid)).Append('\n');
        }
        Lines('n', net); Lines('d', disk);
        try { string tmp = _file + ".tmp"; File.WriteAllText(tmp, sb.ToString()); File.Move(tmp, _file, true); } catch { }
    }

    // The name now, while the process may still exist: a short download (curl) can end before the bar looks it up.
    readonly Dictionary<uint, string> _names = new();
    long _namesAt = Environment.TickCount64;
    string Name(uint pid) {
        if (pid == 4) return "System";
        if (pid == 0) return "Idle";
        if (_names.TryGetValue(pid, out var n)) return n;
        try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); n = p.ProcessName + ".exe"; } catch { n = "?"; }
        return _names[pid] = n;
    }

    public void Dispose() {
        _timer?.Dispose();
        _etw.Dispose();
        try { File.Delete(_file); } catch { }
    }
}
