using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

/// The battery charge threshold (ThinkPad charge limit), set the way Lenovo Vantage sets it: through the Lenovo PM
/// Service (IBMPMSVC, part of the ThinkPad power-management driver, not of Vantage) over RPC, with Lenovo's own
/// PowerRpcClient.dll. The service hands it to the EC, which keeps it across reboots: nothing has to stay running.
/// Off is (0, 0), as Vantage does it: the EC keeps the last start/stop but no longer applies them.
/// The calls go through the service to the EC, so they run on a pool thread, one at a time; `done` runs after each.
/// The same service also reports the charger's rating (AdapterW), read with the threshold.
sealed unsafe class Charge {
    public const int Start = 88, Stop = 94;   // what the toggle sets: charge when below 88 %, stop at 94 %
    const int Slot = 1;                       // the battery (the service counts from 1; this laptop has one)
    const int ReadEverySec = 60;              // re-read now and then, in case Vantage changed it

    public enum State { Unknown, Off, On, Busy, Error }
    public volatile State Now = State.Unknown;
    public volatile int CurStart, CurStop;    // the EC's values while On
    public volatile string Error = "";
    /// The connected charger's rating in W, as the EC reports it (90 for this laptop's 90 W charger); 0 = unknown.
    /// The EC may keep the last charger's value after unplugging, so it only means something while on AC.
    public volatile int AdapterW;

    readonly Action _done;
    readonly object _lock = new object();
    DateTime _readAt = DateTime.MinValue;
    bool? _ac;                    // AC state at the last Refresh, to catch a plug or unplug
    int _again; DateTime _againAt;  // extra reads after a plug or unplug
    bool _ready;
    delegate* unmanaged[Cdecl]<int> _init;
    delegate* unmanaged[Cdecl]<int, byte*, byte*, int*, int*, int> _get;   // slot, capable, enabled, start, stop
    delegate* unmanaged[Cdecl]<int, int, int, int> _set;                    // slot, start, stop
    delegate* unmanaged[Cdecl]<int, int*, byte*, int> _watts;              // slot, watts, capable (null: older DLL)

    public Charge(Action done) { _done = done; }

    /// Reads the threshold and the charger's rating if they haven't been read for a minute, and 1 s and 5 s after
    /// the charger is plugged in or out (`ac`, from Windows), as the EC may take a moment to learn the new rating.
    public void Refresh(bool ac) {
        var now = DateTime.UtcNow;
        if (_ac is bool was && was != ac) { _again = 2; _againAt = now.AddSeconds(1); }
        _ac = ac;
        bool plugged = _again > 0 && now >= _againAt;
        if (Now == State.Busy || (!plugged && (now - _readAt).TotalSeconds < ReadEverySec)) return;
        if (plugged) { _again--; _againAt = now.AddSeconds(4); }
        Queue();
    }

    void Queue() {
        _readAt = DateTime.UtcNow;
        ThreadPool.QueueUserWorkItem(_ => Run(null));
    }

    /// Off -> 88-94 %, on (any values) -> off; after an error, read again.
    public void Click() {
        var s = Now;
        if (s is State.Unknown or State.Error) { Queue(); return; }
        if (s == State.Busy) return;
        bool on = s == State.Off;
        Now = State.Busy;
        ThreadPool.QueueUserWorkItem(_ => Run(on));
    }

    void Run(bool? turnOn) {
        lock (_lock) {
            try {
                if (Load()) {
                    if (turnOn is bool on) {
                        int rc = on ? _set(Slot, Start, Stop) : _set(Slot, 0, 0);
                        if (rc != 0) throw new Exception($"setting it failed: the Lenovo PM Service answered {rc}");
                    }
                    Read();
                    if (turnOn is bool want && Now != (want ? State.On : State.Off)) { Error = "the EC didn't take the change"; Now = State.Error; }
                }
            } catch (Exception e) { Error = e.Message; Now = State.Error; Bar.Log(e); }
        }
        _done();
    }

    void Read() {
        if (_watts != null) {
            int w; byte can;
            AdapterW = _watts(Slot, &w, &can) == 0 && can != 0 && w > 0 ? w : 0;
        }
        byte capable, enabled; int start, stop;
        int rc = _get(Slot, &capable, &enabled, &start, &stop);
        if (rc != 0) throw new Exception($"the Lenovo PM Service answered {rc} (is the IBMPMSVC service running?)");
        if (capable == 0) { Error = "the EC reports no charge threshold for this battery"; Now = State.Error; return; }
        CurStart = start; CurStop = stop;
        Now = enabled != 0 ? State.On : State.Off;
    }

    bool Load() {
        if (_ready) return true;
        string path = FindDll();
        if (path == null) { Error = "PowerRpcClient.dll not found (it comes from Lenovo Vantage's add-ins; run bar\\install.ps1 again)"; Now = State.Error; return false; }
        IntPtr lib = NativeLibrary.Load(path);
        _init = (delegate* unmanaged[Cdecl]<int>)NativeLibrary.GetExport(lib, "ClientInitialize");
        _get = (delegate* unmanaged[Cdecl]<int, byte*, byte*, int*, int*, int>)NativeLibrary.GetExport(lib, "ClientGetChargeThreshold");
        _set = (delegate* unmanaged[Cdecl]<int, int, int, int>)NativeLibrary.GetExport(lib, "ClientSetChargeThreshold");
        if (NativeLibrary.TryGetExport(lib, "ClientGetAcAdapterWattage", out IntPtr watts))
            _watts = (delegate* unmanaged[Cdecl]<int, int*, byte*, int>)watts;
        int rc = _init();   // binds to the service; without it every call fails with 1775 (null RPC binding)
        if (rc != 0) { Error = $"can't reach the Lenovo PM Service (error {rc})"; Now = State.Error; return false; }
        _ready = true;
        return true;
    }

    /// The copy install.ps1 puts next to the exe, else the newest one in Vantage's add-ins.
    static string FindDll() {
        string local = Path.Combine(AppContext.BaseDirectory, "PowerRpcClient.dll");
        if (File.Exists(local)) return local;
        try {
            string addins = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Lenovo", "Vantage", "Addins");
            return Directory.EnumerateFiles(addins, "PowerRpcClient.dll", SearchOption.AllDirectories)
                .Where(p => Path.GetFileName(Path.GetDirectoryName(p)) == "x64")
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        } catch (IOException) { return null; } catch (UnauthorizedAccessException) { return null; }
    }
}
