using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

/// A real-time ETW session (needs admin; the service is SYSTEM): providers enabled with optional event-id filters,
/// events delivered to one handler on a background thread. One session per process (the native callback is static).
sealed unsafe class EtwSession : IDisposable {
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern uint StartTraceW(out ulong handle, string name, byte* props);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern uint ControlTraceW(ulong handle, string name, byte* props, uint code);
    [DllImport("advapi32.dll")] static extern uint EnableTraceEx2(ulong handle, in Guid provider, uint control, byte level, ulong any, ulong all, uint timeout, IntPtr param);
    [DllImport("advapi32.dll")] static extern ulong OpenTraceW(ref LogFile logfile);
    [DllImport("advapi32.dll")] static extern uint ProcessTrace(ulong* handles, uint count, IntPtr start, IntPtr end);
    [DllImport("advapi32.dll")] static extern uint CloseTrace(ulong handle);

    /// EVENT_TRACE_LOGFILEW (x64, 448 bytes); only the fields set here.
    [StructLayout(LayoutKind.Explicit, Size = 448)]
    struct LogFile {
        [FieldOffset(8)] public IntPtr LoggerName;
        [FieldOffset(28)] public uint ProcessTraceMode;
        [FieldOffset(424)] public IntPtr EventRecordCallback;
    }

    // EVENT_RECORD offsets (x64): header ProcessId 12, ThreadId 8, ProviderId 24, EventDescriptor.Id 40,
    // UserDataLength 86, UserData 96.
    public static ushort Id(byte* rec) => *(ushort*)(rec + 40);
    public static Guid Provider(byte* rec) => *(Guid*)(rec + 24);
    public static uint HeaderPid(byte* rec) => *(uint*)(rec + 12);
    public static uint HeaderTid(byte* rec) => *(uint*)(rec + 8);
    public static int DataLength(byte* rec) => *(ushort*)(rec + 86);
    public static byte* Data(byte* rec) => *(byte**)(rec + 96);

    public delegate void Handler(byte* rec);
    static Handler _handler;

    const int PropsSize = 120, PropsTotal = PropsSize + 2 * 64;   // EVENT_TRACE_PROPERTIES + the session name
    readonly string _name;
    readonly IntPtr _nameW;
    readonly ulong _session;
    ulong _trace;
    Thread _thread;

    static void Props(byte* p) {
        new Span<byte>(p, PropsTotal).Clear();
        *(uint*)p = PropsTotal;               // Wnode.BufferSize
        *(uint*)(p + 40) = 1;                 // Wnode.ClientContext: QPC timestamps
        *(uint*)(p + 44) = 0x20000;           // Wnode.Flags: WNODE_FLAG_TRACED_GUID
        *(uint*)(p + 48) = 16;                // BufferSize, KB
        *(uint*)(p + 52) = 2;                 // MinimumBuffers
        *(uint*)(p + 56) = 16;                // MaximumBuffers
        *(uint*)(p + 64) = 0x100;             // LogFileMode: EVENT_TRACE_REAL_TIME_MODE
        *(uint*)(p + 68) = 1;                 // FlushTimer, s
        *(uint*)(p + 116) = PropsSize;        // LoggerNameOffset
    }

    public EtwSession(string name) {
        _name = name; _nameW = Marshal.StringToHGlobalUni(name);
        byte* props = stackalloc byte[PropsTotal];
        Props(props); ControlTraceW(0, name, props, 1);   // EVENT_TRACE_CONTROL_STOP: a session left by a crash
        Props(props);
        uint err = StartTraceW(out _session, name, props);
        if (err != 0) throw new IOException($"StartTrace {name}: error {err}");
    }

    /// Enables a provider; ids = only these event ids (ETW filters them before they reach this process), null = all.
    public void Enable(Guid provider, ulong keywords, byte level, ushort[] ids, string what) {
        uint err;
        if (ids == null) err = EnableTraceEx2(_session, in provider, 1, level, keywords, 0, 0, IntPtr.Zero);
        else {
            byte* filter = stackalloc byte[4 + 2 * ids.Length];                          // EVENT_FILTER_EVENT_ID
            filter[0] = 1; filter[1] = 0; *(ushort*)(filter + 2) = (ushort)ids.Length;   // FilterIn, Count
            for (int i = 0; i < ids.Length; i++) ((ushort*)(filter + 4))[i] = ids[i];
            byte* desc = stackalloc byte[16];                                            // EVENT_FILTER_DESCRIPTOR
            *(ulong*)desc = (ulong)filter; *(uint*)(desc + 8) = (uint)(4 + 2 * ids.Length); *(uint*)(desc + 12) = 0x80000200;
            byte* par = stackalloc byte[48]; new Span<byte>(par, 48).Clear();           // ENABLE_TRACE_PARAMETERS v2
            *(uint*)par = 2; *(ulong*)(par + 32) = (ulong)desc; *(uint*)(par + 40) = 1;
            err = EnableTraceEx2(_session, in provider, 1, level, keywords, 0, 0, (IntPtr)par);
        }
        if (err != 0) throw new IOException($"EnableTraceEx2 {what}: error {err}");
    }

    public void Start(Handler handler) {
        _handler = handler;
        var lf = new LogFile {
            LoggerName = _nameW,
            ProcessTraceMode = 0x100 | 0x10000000,   // PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD
            EventRecordCallback = (IntPtr)(delegate* unmanaged<byte*, void>)&OnEvent,
        };
        _trace = OpenTraceW(ref lf);
        if (_trace == ulong.MaxValue) throw new IOException($"OpenTrace {_name}: error {Marshal.GetLastWin32Error()}");
        _thread = new Thread(() => { ulong h = _trace; ProcessTrace(&h, 1, IntPtr.Zero, IntPtr.Zero); }) { IsBackground = true, Name = _name };
        _thread.Start();
    }

    [UnmanagedCallersOnly]
    static void OnEvent(byte* rec) { try { _handler?.Invoke(rec); } catch { } }

    public void Dispose() {
        byte* props = stackalloc byte[PropsTotal];
        Props(props); ControlTraceW(_session, null, props, 1);   // ends ProcessTrace
        if (_trace != 0 && _trace != ulong.MaxValue) CloseTrace(_trace);
        _thread?.Join(2000);
        _handler = null;
        Marshal.FreeHGlobal(_nameW);
    }
}
