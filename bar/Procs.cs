using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

/// Top processes for the CPU, RAM, disk and network tooltips. Processes are grouped by image name ("Code.exe (14)"), as
/// Task Manager groups an app's processes. Only sampled while one of those tooltips can show (the mouse is over the
/// item), so it costs nothing otherwise.
sealed unsafe partial class Procs {
    [LibraryImport("ntdll.dll")] private static partial int NtQuerySystemInformation(int cls, void* buf, int len, out int ret);
    const int SystemProcessInformation = 5, StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    public readonly struct Row {
        public readonly string Name; public readonly int Count; public readonly double Value, Send, Recv;   // net: send/receive bits/s; disk: read/write bytes/s
        public Row(string n, int c, double v, double send = 0, double recv = 0) { Name = n; Count = c; Value = v; Send = send; Recv = recv; }
    }

    byte[] _buf = new byte[512 * 1024];
    Dictionary<long, (long cpu, string name)> _prev;   // pid -> 100 ns of CPU time, image name
    long _prevAt;
    public Dictionary<long, string> Names = new();      // pid -> image name, from the last snapshot
    public Row[] TopCpu = Array.Empty<Row>(), TopRam = Array.Empty<Row>(), TopNet = Array.Empty<Row>(), TopDisk = Array.Empty<Row>();
    public bool CpuReady;                                // TopCpu has a full interval behind it

    static readonly string IoFile = Path.Combine(Sensors.TpfanDir, "io.txt");

    /// One snapshot of every process: CPU time (top CPU = change since the previous snapshot) and private working set.
    public void Sample() {
        int ret;
        while (true) {
            fixed (byte* p = _buf) {
                int st = NtQuerySystemInformation(SystemProcessInformation, p, _buf.Length, out ret);
                if (st == StatusInfoLengthMismatch) { _buf = new byte[Math.Max(ret, _buf.Length) * 2]; continue; }
                if (st < 0) return;
                break;
            }
        }
        long now = Environment.TickCount64;
        var cur = new Dictionary<long, (long cpu, string name)>(400);
        var ram = new Dictionary<string, (int n, double bytes)>();
        fixed (byte* b = _buf) {
            int off = 0;
            while (true) {
                byte* e = b + off;
                long pid = *(long*)(e + 0x50);
                if (pid != 0) {   // 0 = System Idle Process
                    ushort len = *(ushort*)(e + 0x38); char* s = *(char**)(e + 0x40);
                    string name = len == 0 || s == null ? "System" : new string(s, 0, len / 2);
                    long cpu = *(long*)(e + 0x28) + *(long*)(e + 0x30);    // user + kernel, 100 ns
                    long priv = *(long*)(e + 0x08);                        // private working set, bytes
                    cur[pid] = (cpu, name);
                    ram[name] = ram.TryGetValue(name, out var r) ? (r.n + 1, r.bytes + priv) : (1, priv);
                }
                uint next = *(uint*)e; if (next == 0) break; off += (int)next;
            }
        }
        Names = cur.ToDictionary(k => k.Key, v => v.Value.name);
        TopRam = ram.OrderByDescending(kv => kv.Value.bytes).Take(6).Select(kv => new Row(kv.Key, kv.Value.n, kv.Value.bytes)).ToArray();

        if (_prev != null && now - _prevAt >= 300) {
            double wall = (now - _prevAt) * 10_000.0 * Environment.ProcessorCount;   // 100 ns of all threads
            var cpu = new Dictionary<string, (int n, double pct)>();
            foreach (var (pid, (t, name)) in cur) {
                long d = _prev.TryGetValue(pid, out var pv) && pv.name == name ? t - pv.cpu : 0;
                double pct = Math.Max(0, d) * 100 / wall;
                cpu[name] = cpu.TryGetValue(name, out var c) ? (c.n + 1, c.pct + pct) : (1, pct);
            }
            TopCpu = cpu.Where(kv => kv.Value.pct >= 0.05).OrderByDescending(kv => kv.Value.pct).Take(6)
                        .Select(kv => new Row(kv.Key, kv.Value.n, kv.Value.pct)).ToArray();
            CpuReady = true;
        }
        _prev = cur; _prevAt = now;
        ReadIo();
    }

    /// Per-process network and disk from tpfan's io.txt (the service counts them with ETW; see IoWatch there),
    /// rewritten every second: "n <pid> <send B/s> <recv B/s> <name>" and "d <pid> <read B/s> <write B/s> <name>".
    void ReadIo() {
        try {
            if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(IoFile)).TotalSeconds > 5) { TopNet = TopDisk = null; return; }
            var lines = File.ReadAllLines(IoFile);
            TopNet = Top(lines, 'n', 8);    // network in bits/s
            TopDisk = Top(lines, 'd', 1);   // disk in bytes/s
        } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    Row[] Top(string[] lines, char kind, double scale) {
        var map = new Dictionary<string, (int n, double a, double b)>();
        foreach (var line in lines) {
            var f = line.Split(' ');
            if (f.Length < 4 || f[0][0] != kind || !long.TryParse(f[1], out long pid)) continue;
            double a = double.Parse(f[2], CultureInfo.InvariantCulture) * scale, b = double.Parse(f[3], CultureInfo.InvariantCulture) * scale;
            string svc = f.Length > 4 ? string.Join(' ', f, 4, f.Length - 4) : "?";   // names can contain spaces
            string name = Names.TryGetValue(pid, out var nm) ? nm : svc != "?" ? svc : $"pid {pid}";
            map[name] = map.TryGetValue(name, out var x) ? (x.n + 1, x.a + a, x.b + b) : (1, a, b);
        }
        return map.Where(kv => kv.Value.a + kv.Value.b > 0).OrderByDescending(kv => kv.Value.a + kv.Value.b).Take(6)
                  .Select(kv => new Row(kv.Key, kv.Value.n, kv.Value.a + kv.Value.b, kv.Value.a, kv.Value.b)).ToArray();
    }

    /// Forget the CPU baseline (the mouse left), so the next hover measures a fresh interval.
    public void Reset() { _prev = null; CpuReady = false; }

    public static string Label(Row r) {
        string n = r.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? r.Name[..^4] : r.Name;
        if (n.Length > 28) n = n[..27] + "…";
        return r.Count > 1 ? $"{n} ({r.Count})" : n;
    }
}
