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
sealed unsafe class Charge {
    public const int Start = 88, Stop = 94;   // what the toggle sets: charge when below 88 %, stop at 94 %
    const int Slot = 1;                       // the battery (the service counts from 1; this laptop has one)
    const int ReadEverySec = 60;              // re-read now and then, in case Vantage changed it

    public enum State { Unknown, Off, On, Busy, Error }
    public volatile State Now = State.Unknown;
    public volatile int CurStart, CurStop;    // the EC's values while On
    public volatile string Error = "";

    readonly Action _done;
    readonly object _lock = new object();
    DateTime _readAt = DateTime.MinValue;
    bool _ready;
    delegate* unmanaged[Cdecl]<int> _init;
    delegate* unmanaged[Cdecl]<int, byte*, byte*, int*, int*, int> _get;   // slot, capable, enabled, start, stop
    delegate* unmanaged[Cdecl]<int, int, int, int> _set;                    // slot, start, stop

    public Charge(Action done) { _done = done; }

    /// Reads the threshold if it hasn't been read for a minute (or now, with force).
    public void Refresh(bool force = false) {
        if (Now == State.Busy || (!force && (DateTime.UtcNow - _readAt).TotalSeconds < ReadEverySec)) return;
        _readAt = DateTime.UtcNow;
        ThreadPool.QueueUserWorkItem(_ => Run(null));
    }

    /// Off -> 88-94 %, on (any values) -> off; after an error, read again.
    public void Click() {
        var s = Now;
        if (s is State.Unknown or State.Error) { Refresh(true); return; }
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
