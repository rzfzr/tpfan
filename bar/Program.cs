using System.Threading;

// tpfan-bar: this laptop's readout on the taskbar, replacing HWiNFO's tray icons and XMeters. One strip, left to
// right: NordVPN flags (Italy, Brazil: click to connect there), CPU mode switch (E P M: click a letter for that mode), CPU load per core, disk activity, network send/receive, memory, CPU package
// power, CPU temperature and fan speed, battery charge and rate, charge-limit toggle (off <-> 88-94 %). Hover an item for
// details. No hardware access of its own: Tctl, fan and the mode come from tpfan's status.txt, the charge limit from the
// Lenovo PM Service, everything else from Windows. No admin needed.

static class Program {
    static int Main() {
        using var single = new Mutex(true, @"Local\tpfan-bar", out bool first);
        if (!first) return 0;
        return Bar.Run();
    }
}
