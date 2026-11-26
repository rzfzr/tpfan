using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

static class Program {
    public static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "tpfan");
    static string CfgPath => Path.Combine(DataDir, "config.json");

    static int Main(string[] a) {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        string cmd = a.Length > 0 ? a[0] : "status";
        try {
            switch (cmd) {
                case "service":   // started by the SCM
                    System.ServiceProcess.ServiceBase.Run(new FanService(new Controller(CfgPath, DataDir)));
                    return 0;
                case "run": {   // foreground; Ctrl+C hands the fan back to the BIOS
                    var c = new Controller(a.Length > 1 ? a[1] : CfgPath, DataDir);
                    Console.CancelKeyPress += (_, e) => { e.Cancel = true; c.Stop(); };
                    c.Run(); return 0;
                }
                case "status": Console.Write(File.ReadAllText(Path.Combine(DataDir, "status.txt"))); return 0;
                case "check": Config.Load(a.Length > 1 ? a[1] : CfgPath); Console.WriteLine("config ok"); return 0;
                case "dump": return Dump();
                case "monitor": return Monitor(a.Length > 1 ? int.Parse(a[1]) : 10);
                case "set": return Set(a[1]);
                case "probe": return Probe(a.Length > 1 ? a[1] : "probe.log");
                case "sweep": return Sweep(a.Length > 1 ? a[1] : "8,B,F,10,17,18,1F,20,27,28,2F,30,37,38,3F,41,47,48,4F,7F", a.Length > 2 ? int.Parse(a[2]) : 12);
                case "dither": return Dither(Convert.ToByte(a[1], 16), Convert.ToByte(a[2], 16), int.Parse(a[3]), a.Length > 4 ? int.Parse(a[4]) : 50, a.Length > 5 ? int.Parse(a[5]) : 30);
                case "ec-sniff": return Sniff(a.Length > 1 ? int.Parse(a[1]) : 60);
                case "sio": return Sio();
                case "io-test": {   // IoWatch alone for s seconds: its CPU time and how many events it handled
                    string tmp = Path.Combine(Path.GetTempPath(), "tpfan-io-test"); Directory.CreateDirectory(tmp);
                    int secs = a.Length > 1 ? int.Parse(a[1]) : 20;
                    var me = System.Diagnostics.Process.GetCurrentProcess();
                    var w = new IoWatch(tmp, "tpfan-io-test");
                    Thread.Sleep(1000); me.Refresh(); var cpu0 = me.TotalProcessorTime; long ev0 = w.Events;
                    Thread.Sleep(secs * 1000); me.Refresh();
                    double ms = (me.TotalProcessorTime - cpu0).TotalMilliseconds; long ev = w.Events - ev0;
                    w.Dispose();
                    Console.WriteLine($"{secs} s: {ev} events ({ev / (double)secs:F0}/s), CPU {ms:F0} ms = {ms / secs / 10:F2} % of one core, {(ev > 0 ? ms * 1000 / ev : 0):F1} µs per event; private {me.PrivateMemorySize64 / 1048576.0:F1} MB");
                    return 0;
                }
                case "etw-dump": return EtwDump(new Guid(a[1]), a.Length > 2 ? int.Parse(a[2]) : 15, a.Length > 3 ? Convert.ToUInt64(a[3], 16) : 0);
                case "duty-test": return DutyTest(Convert.ToByte(a[1], 16), a.Length > 2 ? int.Parse(a[2]) : 15);
                case "duty-hold": return DutyHold(a[1].Split(',').Select(x => Convert.ToByte(x, 16)).ToArray(), a.Length > 2 ? int.Parse(a[2]) : 30, a.Length > 3 ? int.Parse(a[3]) : 100);
                case "i2ec": return I2ec(Convert.ToUInt16(a[1], 16), a.Length > 2 ? Convert.ToInt32(a[2], 16) : 0x40, a.Length > 3 ? a[3] : null);
                case "smu": {   // limits in force, from the PM table
                    using var smu = new Smu();
                    var t = smu.Table(out ulong ver);
                    Console.WriteLine($"code name {smu.CodeName}, PM table 0x{ver:X}");
                    Console.WriteLine(Smu.Describe(t, ver));
                    return 0;
                }
                case "smu-raw": {   // the limit section of the PM table, for comparing what two tools set
                    using var smu = new Smu();
                    var t = smu.Table(out ulong ver);
                    Console.WriteLine($"PM table 0x{ver:X}");
                    foreach (int off in Enumerable.Range(0, 0x70 / 4).Select(i => i * 4).Concat(Enumerable.Range(0x900 / 4, 12).Select(i => i * 4)))
                        Console.Write($"{off:X3}={t[off / 4]:0.##} ");
                    Console.WriteLine();
                    return 0;
                }
                case "smu-set": {   // smu-set <message hex> <value>: one MP1 message, then the limits in force
                    using var smu = new Smu();
                    uint msg = Convert.ToUInt32(a[1], 16), val = uint.Parse(a[2]);
                    Console.WriteLine($"0x{msg:X2} {val} -> answer 0x{smu.Send(msg, val):X2}");
                    Thread.Sleep(300);
                    var t = smu.Table(out ulong ver);
                    Console.WriteLine(Smu.Describe(t, ver));
                    return 0;
                }
                default:
                    Console.Error.WriteLine("usage: tpfan status | run [config] | check [config] | dump | monitor [s] | set <hex|auto> | probe [log]\n"
                        + "       | sweep [hex,hex-hex,...] [s] | dither <low hex> <high hex> <period ms> [% high] [s] | ec-sniff [s] | smu | smu-raw | smu-set <hex> <value>");
                    return 2;
            }
        } catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }

    static byte[] DumpEc(Ec ec) { var b = new byte[256]; for (int i = 0; i < 256; i++) b[i] = ec.Read((byte)i); return b; }
    static string Hex(byte[] b) {
        var sb = new StringBuilder("      " + string.Join(" ", Enumerable.Range(0, 16).Select(i => $" {i:X}")) + "\n");
        for (int r = 0; r < 16; r++) sb.Append($"{r * 16:X2}:  " + string.Join(" ", b.Skip(r * 16).Take(16).Select(x => x.ToString("X2"))) + "\n");
        return sb.ToString();
    }
    static int Dump() { using var ec = new Ec(); Console.Write(Hex(DumpEc(ec))); return 0; }

    /// Which Super I/O chips answer at 0x2E and 0x4E: chip id and revision, without and with ITE's config key.
    static int Sio() {
        for (int slot = 0; slot < 2; slot++) {
            using var sio = new SuperIo(slot);
            sio.Locked(() => {
                ushort id = sio.ChipId();
                Console.WriteLine($"0x{sio.Port:X2}: chip 0x{id:X4} rev 0x{sio.Read(0x22):X2}" + (SuperIo.IsIteEc(id) ? " (ITE EC)" : ""));
                if (!SuperIo.IsIteEc(id)) {
                    sio.Enter(); id = sio.ChipId();
                    Console.WriteLine($"0x{sio.Port:X2} after the ITE key: chip 0x{id:X4} rev 0x{sio.Read(0x22):X2}" + (SuperIo.IsIteEc(id) ? " (ITE EC)" : ""));
                }
                return 0;
            });
        }
        return 0;
    }

    /// Every event a provider sends for secs: count and payload length per event id, the first payload in hex, and
    /// which header process ids they came with. For finding a provider's payload layout.
    static unsafe int EtwDump(Guid provider, int secs, ulong keywords) {
        var count = new long[65536]; var len = new int[65536]; var first = new string[65536];
        var pids = new Dictionary<(ushort, uint), long>();
        var s = new EtwSession("tpfan-etw-dump");
        s.Enable(provider, keywords, 5, null, provider.ToString());
        s.Start(rec => {
            ushort id = EtwSession.Id(rec); int n = EtwSession.DataLength(rec); byte* d = EtwSession.Data(rec);
            lock (pids) {
                count[id]++; len[id] = n;
                first[id] ??= n == 0 || d == null ? "" : Convert.ToHexString(new ReadOnlySpan<byte>(d, Math.Min(n, 64)));
                var k = (id, EtwSession.HeaderPid(rec)); pids[k] = (pids.TryGetValue(k, out long v) ? v : 0) + 1;
            }
        });
        Thread.Sleep(secs * 1000);
        s.Dispose();
        lock (pids) {
            for (int i = 0; i < count.Length; i++)
                if (count[i] > 0) Console.WriteLine($"event {i,5}: {count[i],8} events, {len[i]} bytes, first: {first[i]}");
            foreach (var ((id, pid), n) in pids.OrderByDescending(kv => kv.Value).Take(15)) Console.WriteLine($"  event {id} header pid {pid}: {n}");
        }
        return 0;
    }

    const ushort PwmDuty = 0x1804, PwmTach = 0x181E;   // ITE IT8227: fan PWM duty (of 0xFF), tach count (low, high)

    /// Writes the fan PWM duty directly while 0x2F holds level 7 (4200 rpm, duty ~0x6E), then watches whether the
    /// EC firmware keeps it or pulls it back. Writes nothing unless the I2EC address reads back as 0x1804 and the
    /// current duty looks like level 7. Ends with the fan back in BIOS auto. Stop the service first.
    static int DutyTest(byte duty, int secs) {
        if (duty < 0x60 || duty > 0xD0) { Console.Error.WriteLine("duty must be 60..D0 (hex)"); return 2; }
        using var ec = new Ec(); using var t = new AmdTemp(); using var sio = new SuperIo(1);
        if (sio.Locked(() => sio.ChipId()) != 0x8227) { Console.Error.WriteLine("no IT8227 at 0x4E"); return 1; }
        int Rpm(byte lo, byte hi) { int c = lo | hi << 8; return c == 0 ? 0 : 2_142_000 / c; }   // rpm * count ~ 2.14e6, measured
        void Sample(double s) {
            var (d, lo, hi) = sio.Locked(() => (sio.I2ecRead(PwmDuty), sio.I2ecRead(PwmTach), sio.I2ecRead(PwmTach + 1)));
            Console.WriteLine($"  {s,5:F2} s duty=0x{d:X2} tach≈{Rpm(lo, hi)} rpm tctl={t.Tctl():F1}");
        }
        try {
            WriteFanCtl(ec, 7);
            Console.WriteLine("level 7, settling 10 s");
            for (int i = 0; i < 10; i++) { Thread.Sleep(1000); if (t.Tctl() >= 101) throw new Exception("too hot"); }
            Sample(0);
            byte old = sio.Locked(() => sio.I2ecWriteChecked(PwmDuty, v => v >= 0x50 && v <= 0x90, duty));
            Console.WriteLine($"wrote duty 0x{duty:X2} (was 0x{old:X2})");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < secs * 1000L) {
                Thread.Sleep(250); Sample(sw.Elapsed.TotalSeconds);
                if (t.Tctl() >= 101) throw new Exception("too hot");
            }
            Console.WriteLine($"EC rpm reading: {TryRpm(ec)}");
        } finally {
            WriteFanCtl(ec, 0x80);
            Console.WriteLine("fan back to BIOS auto");
        }
        return 0;
    }

    /// Holds each duty for secs at level 7 by rewriting it every periodMs against the firmware's pull back to 4200 rpm,
    /// and reports the rpm it settles at and its spread. Every write is checked (address, and a current value between
    /// level 7's duty and the one being held). Ends with the fan back in BIOS auto. Stop the service first.
    static int DutyHold(byte[] duties, int secs, int periodMs) {
        if (duties.Any(d => d < 0x60 || d > 0xD0) || periodMs < 20) { Console.Error.WriteLine("duties 60..D0 (hex), period >= 20 ms"); return 2; }
        using var ec = new Ec(); using var t = new AmdTemp(); using var sio = new SuperIo(1);
        if (sio.Locked(() => sio.ChipId()) != 0x8227) { Console.Error.WriteLine("no IT8227 at 0x4E"); return 1; }
        int Rpm(byte lo, byte hi) { int c = lo | hi << 8; return c == 0 ? 0 : 2_142_000 / c; }
        var summary = new List<string>();
        try {
            WriteFanCtl(ec, 7);
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} level 7, settling 8 s");
            Thread.Sleep(8000);
            foreach (var duty in duties) {
                Console.WriteLine($"{DateTime.Now:HH:mm:ss} holding duty 0x{duty:X2} for {secs} s");
                var rpms = new List<int>(); int minOld = 0xFF, writes = 0;
                var sw = System.Diagnostics.Stopwatch.StartNew(); long nextSample = 500;
                while (sw.ElapsedMilliseconds < secs * 1000L) {
                    byte old = sio.Locked(() => sio.I2ecWriteChecked(PwmDuty, v => v >= 0x50 && v <= Math.Max(duty, (byte)0x90), duty));
                    writes++; if (sw.ElapsedMilliseconds > 3000) minOld = Math.Min(minOld, old);
                    if (sw.ElapsedMilliseconds >= nextSample) {
                        nextSample += 500;
                        var (lo, hi) = sio.Locked(() => (sio.I2ecRead(PwmTach), sio.I2ecRead(PwmTach + 1)));
                        int r = Rpm(lo, hi); double tc = t.Tctl();
                        if (sw.ElapsedMilliseconds > 5000) rpms.Add(r);
                        if (nextSample % 2000 == 500) Console.WriteLine($"  {sw.Elapsed.TotalSeconds,5:F1} s rpm≈{r} duty before rewrite 0x{old:X2} tctl={tc:F1}");
                        if (tc >= 101) throw new Exception("too hot");
                    }
                    Thread.Sleep(periodMs);
                }
                var row = $"duty 0x{duty:X2} ({duty * 100 / 255} %): {rpms.Average():F0} rpm, {rpms.Min()}..{rpms.Max()} after 5 s; firmware pulled it to 0x{minOld:X2} at most between writes; {writes} writes";
                summary.Add(row); Console.WriteLine(row);
            }
        } finally {
            WriteFanCtl(ec, 0x80);
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} fan back to BIOS auto");
            Console.WriteLine("== SUMMARY"); summary.ForEach(Console.WriteLine);
        }
        return 0;
    }

    /// Reads count bytes of the ITE EC's own address space from addr, through I2EC (read only), as hex or into a file.
    static int I2ec(ushort addr, int count, string file) {
        for (int slot = 0; slot < 2; slot++) {
            using var sio = new SuperIo(slot);
            int r = sio.Locked(() => {
                ushort id = sio.ChipId();
                if (!SuperIo.IsIteEc(id)) { sio.Enter(); id = sio.ChipId(); }
                if (!SuperIo.IsIteEc(id)) return -1;
                Console.WriteLine($"ITE EC 0x{id:X4} at 0x{sio.Port:X2}");
                if (file != null) {
                    var buf = new byte[count];
                    for (int k = 0; k < count; k++) buf[k] = sio.I2ecRead((ushort)(addr + k));
                    File.WriteAllBytes(file, buf);
                    Console.WriteLine($"{count} bytes from 0x{addr:X4} -> {file}");
                    return 0;
                }
                for (int row = 0; row < count; row += 16) {
                    var bytes = Enumerable.Range(0, Math.Min(16, count - row)).Select(k => sio.I2ecRead((ushort)(addr + row + k)).ToString("X2"));
                    Console.WriteLine($"{addr + row:X4}:  {string.Join(" ", bytes)}");
                }
                return 0;
            });
            if (r == 0) return 0;
        }
        Console.Error.WriteLine("no ITE EC found at 0x2E or 0x4E");
        return 1;
    }

    static string Line(Ec ec, AmdTemp t) {
        var temps = string.Join(",", Enumerable.Range(0x78, 8).Select(i => ec.Read((byte)i)));
        return $"{DateTime.Now:HH:mm:ss} tctl={t.Tctl(),5:F1} ec78={temps} 2F=0x{ec.Read(Tp.FanCtl):X2} rpm={Tp.Rpm(ec)}";
    }
    static int Monitor(int secs) {
        using var ec = new Ec(); using var t = new AmdTemp();
        for (int i = 0; i < secs; i++) { Console.WriteLine(Line(ec, t)); Thread.Sleep(1000); }
        return 0;
    }
    /// Watches the EC status register (stop the service first, so all traffic seen is someone else's) and groups
    /// its changes into transactions: bits 0x01 output full, 0x02 input full, 0x08 last write was a command,
    /// 0x10 burst, 0x20 SCI event pending (Windows will query it), 0x40 SMI event pending (firmware).
    static int Sniff(int secs) {
        using var ec = new Ec();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var changes = new List<(double t, byte s)>();
        byte prev = ec.Status(); long samples = 0;
        changes.Add((0, prev));
        while (sw.ElapsedMilliseconds < secs * 1000L) {
            byte s = ec.Status(); samples++;
            if (s != prev) { changes.Add((sw.Elapsed.TotalMilliseconds, s)); prev = s; }
        }
        Console.WriteLine($"{samples / (double)secs:F0} reads/s, {changes.Count - 1} changes in {secs} s");
        // a transaction = changes less than 20 ms apart
        var bursts = new List<List<(double t, byte s)>>();
        for (int i = 1; i < changes.Count; i++) {
            if (bursts.Count == 0 || changes[i].t - bursts[^1][^1].t > 20) bursts.Add(new List<(double, byte)>());
            bursts[^1].Add(changes[i]);
        }
        int sci = 0, smi = 0, other = 0;
        double lastSci = -1; var sciGaps = new List<double>();
        foreach (var b in bursts) {
            bool hasSci = b.Any(c => (c.s & 0x20) != 0), hasSmi = b.Any(c => (c.s & 0x40) != 0);
            if (hasSci) { sci++; if (lastSci >= 0) sciGaps.Add((b[0].t - lastSci) / 1000); lastSci = b[0].t; }
            else if (hasSmi) smi++; else other++;
            string kind = hasSci ? "SCI event (Windows query)" : hasSmi ? "SMI event (firmware)" : "no event flag (someone's read/write)";
            Console.WriteLine($"{b[0].t / 1000,8:F3} s  {b[^1].t - b[0].t,6:F2} ms  {kind,-38} {string.Join(">", b.Select(c => c.s.ToString("X2")))}");
        }
        Console.WriteLine($"transactions: {bursts.Count} ({sci} SCI events, {smi} SMI events, {other} without an event flag)");
        if (sciGaps.Count > 0) Console.WriteLine($"SCI events every {sciGaps.Average():F1} s on average (min {sciGaps.Min():F1}, max {sciGaps.Max():F1})");
        return 0;
    }

    static int Set(string v) {
        using var ec = new Ec();
        byte b = v == "auto" ? (byte)0x80 : Convert.ToByte(v, 16);
        ec.Write(Tp.FanCtl, b); Thread.Sleep(100);
        Console.WriteLine($"2F=0x{ec.Read(Tp.FanCtl):X2}"); return 0;
    }

    // For the diagnostics below (service stopped): under load the EC drops reads more often, sometimes twice in a
    // row, so a failed reading is skipped (-1) and a failed write is tried once more instead of ending the test.
    static int TryRpm(Ec ec) { try { return Tp.Rpm(ec); } catch (TimeoutException) { return -1; } }
    static string TryFanCtl(Ec ec) { try { return $"0x{ec.Read(Tp.FanCtl):X2}"; } catch (TimeoutException) { return "--"; } }
    static void WriteFanCtl(Ec ec, byte v) { try { ec.Write(Tp.FanCtl, v); } catch (TimeoutException) { Thread.Sleep(50); ec.Write(Tp.FanCtl, v); } }

    /// Writes each 0x2F value in the list ("8,10-17,41") for s seconds and prints the RPM it settles at (the average
    /// of the last 4 readings, and their spread), starting and ending at 0x07 for reference. For finding speeds the
    /// documented levels don't give. Hands the fan back to the BIOS at the end, or if Tctl reaches 101 °C (the SMU holds it at the mode's limit, 99 at most).
    static int Sweep(string list, int secs) {
        var values = new List<byte> { 7 };
        foreach (var part in list.Split(',', StringSplitOptions.RemoveEmptyEntries)) {
            var r = part.Split('-');
            byte lo = Convert.ToByte(r[0], 16), hi = r.Length > 1 ? Convert.ToByte(r[1], 16) : lo;
            for (int v = lo; v <= hi; v++) values.Add((byte)v);
        }
        values.Add(7);
        using var ec = new Ec(); using var t = new AmdTemp();
        var summary = new List<string>();
        try {
            foreach (var v in values) {
                WriteFanCtl(ec, v);
                var rpms = new List<int>();
                for (int s = 0; s < secs; s++) {
                    Thread.Sleep(1000);
                    double tc = t.Tctl(); int rpm = TryRpm(ec);
                    if (s >= secs - 4 && rpm >= 0) rpms.Add(rpm);
                    Console.WriteLine($"  0x{v:X2} s={s,2} tctl={tc:F1} rpm={rpm} 2F={TryFanCtl(ec)}");
                    if (tc >= 101) throw new Exception("too hot, aborting");   // above any limit the SMU holds
                }
                var row = rpms.Count == 0 ? $"0x{v:X2}: no reading" : $"0x{v:X2}: {rpms.Average(),5:F0} rpm (last 4: {rpms.Min()}..{rpms.Max()}), 2F reads {TryFanCtl(ec)}";
                summary.Add(row); Console.WriteLine(row);
            }
        } finally {
            WriteFanCtl(ec, 0x80);
            Console.WriteLine("== SUMMARY"); summary.ForEach(Console.WriteLine);
            Console.WriteLine("fan back to BIOS auto");
        }
        return 0;
    }

    /// Alternates 0x2F between two values (pct % of each period on the high one) for s seconds, reading the RPM
    /// every 250 ms: shows whether the fan averages out to a speed in between or audibly swings. Test only: it
    /// writes the EC several times a second, which the controller never does.
    static int Dither(byte low, byte high, int periodMs, int pct, int secs) {
        using var ec = new Ec();
        var rpms = new List<int>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long nextRpm = 0; bool? on = null;
        try {
            while (sw.ElapsedMilliseconds < secs * 1000L) {
                long ms = sw.ElapsedMilliseconds;
                bool want = ms % periodMs < periodMs * pct / 100;
                if (want != on) { WriteFanCtl(ec, want ? high : low); on = want; }
                if (ms >= nextRpm) {
                    nextRpm += 250;
                    int rpm = TryRpm(ec);
                    if (ms >= secs * 1000L / 3 && rpm >= 0) rpms.Add(rpm);   // skip the first third: settling
                    Console.WriteLine($"  {ms / 1000.0,6:F2} s {(want ? "high" : "low "),-4} rpm={rpm}");
                }
                Thread.Sleep(10);
            }
        } finally { WriteFanCtl(ec, 0x80); }
        if (rpms.Count == 0) { Console.WriteLine("no readings"); return 1; }
        Console.WriteLine($"dither 0x{low:X2}/0x{high:X2} {periodMs} ms {pct} % high: {rpms.Average():F0} rpm, {rpms.Min()}..{rpms.Max()} after settling; fan back to BIOS auto");
        return 0;
    }

    /// Steps through every fan level, records steady RPM and an EC dump for each, then measures
    /// BIOS auto mode under full CPU load. Stop any other fan controller first.
    static int Probe(string logPath) {
        using var ec = new Ec(); using var t = new AmdTemp();
        using var log = new StreamWriter(logPath) { AutoFlush = true };
        void L(string s) { Console.WriteLine(s); log.WriteLine(s); }
        L($"start 2F=0x{ec.Read(Tp.FanCtl):X2}");
        L("== auto baseline"); L(Hex(DumpEc(ec)));
        var levels = new byte[] { 0x40, 7, 6, 5, 4, 3, 2, 1, 2, 3, 4, 5, 6, 7, 0x40, 0 };
        var summary = new List<string>();
        try {
            foreach (var lv in levels) {
                ec.Write(Tp.FanCtl, lv);
                var rpms = new List<int>();
                int secs = lv == 0 ? 6 : 14;
                for (int s = 0; s < secs; s++) {
                    Thread.Sleep(1000);
                    double tc = t.Tctl();
                    int rpm = Tp.Rpm(ec);
                    if (s >= secs - 5) rpms.Add(rpm);
                    L($"  lv=0x{lv:X2} s={s,2} tctl={tc:F1} rpm={rpm} 2F=0x{ec.Read(Tp.FanCtl):X2}");
                    if (tc > 99) throw new Exception("too hot, aborting");
                }
                var row = $"level 0x{lv:X2}: rpm avg={rpms.Average():F0} min={rpms.Min()} max={rpms.Max()}";
                summary.Add(row); L(row);
                L($"== dump at level 0x{lv:X2}"); L(Hex(DumpEc(ec)));
            }
        } finally {
            ec.Write(Tp.FanCtl, 0x80);
            L($"restored auto, 2F=0x{ec.Read(Tp.FanCtl):X2}");
        }
        L("== SUMMARY"); foreach (var s in summary) L(s);

        L("== AUTO UNDER LOAD (180s load, then 90s idle)");
        ec.Write(Tp.FanCtl, 0x80);
        bool stop = false;
        var threads = Enumerable.Range(0, Environment.ProcessorCount).Select(_ => new Thread(() => { double x = 1; while (!Volatile.Read(ref stop)) x = Math.Sqrt(x + 1.5); }) { IsBackground = true }).ToList();
        threads.ForEach(th => th.Start());
        try {
            for (int s = 0; s < 270; s++) {
                if (s == 180) Volatile.Write(ref stop, true);
                Thread.Sleep(1000);
                double tc = t.Tctl();
                L($"  auto s={s,3} load={(s < 180 ? 1 : 0)} " + Line(ec, t));
                if (tc > 99) { Volatile.Write(ref stop, true); L("load stopped: tctl > 99"); }
            }
        } finally { Volatile.Write(ref stop, true); }
        L("== auto end dump"); L(Hex(DumpEc(ec)));
        return 0;
    }
}
