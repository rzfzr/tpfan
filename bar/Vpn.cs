using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using static Native;

/// NordVPN: which country it is connected to, and connecting to the fastest server in a country (or disconnecting).
/// The app has no status command, so the state comes from two places:
/// - the tunnel: a NordVPN adapter that is up (NordLynx, or OpenVPN's "...for NordVPN" / TAP-NordVPN), from Sensors;
/// - the server: the app's own log (%LOCALAPPDATA%\NordVPN\logs\app-YYYYMMDD[_NNN].log), which writes
///   "VpnConnectionState change: Connected - Italy #454 (it454.nordvpn.com)" on every change, whatever the protocol.
///   The host name starts with the country code. The log is tailed: only the new bytes are read each second.
/// Connecting and disconnecting go through the app's command line (NordVPN.exe -c -g "Italy", NordVPN.exe -d),
/// which hands the request to the running app (or starts it).
sealed class Vpn {
    public static readonly (string Code, string Name)[] Countries = { ("it", "Italy"), ("br", "Brazil") };
    static readonly string Exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NordVPN", "NordVPN.exe");
    static readonly string LogDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NordVPN", "logs");
    // "Connected - Italy #454 (it454.nordvpn.com).", "FindingServer - null.", "Disconnected -  ()."
    static readonly Regex StateRx = new Regex(@"VpnConnectionState change: (\w+) - (.*?)(?: \(([^()]*)\))?\. Notify");
    const string Marker = "VpnConnectionState change: ";
    const int PendingSec = 40;   // a click's "connecting…" gives up after this long without a connection

    public static bool Installed => File.Exists(Exe);

    /// The last state the app logged ("Connected", "Connecting", "FindingServer", "Disconnected", ...), its server
    /// ("Italy #454") and that server's country code ("it"); null / "" until a line is found.
    public string LogState, Server = "", Code = "";
    public bool Tunnel;          // a NordVPN adapter is up
    /// The flag clicked, until its connection or disconnection is done (a logged "Connected" anywhere, or for a
    /// disconnect the tunnel going down / a logged "Disconnected") or PendingSec passes.
    public string Pending;
    public bool Disconnecting;   // Pending is a disconnect
    DateTime _pendingAt;
    int _connects, _disconnects; // state lines seen; a click remembers the counts, so a later line ends it
    int _pendingConnects, _pendingDisconnects;
    string _file; long _pos;     // the log being tailed and how far it has been read

    /// Connected, per the tunnel and the log: the country code, or "" when the tunnel is up and no log line was found.
    /// Null while the log says anything but Connected (connecting, disconnecting), even if the tunnel is still up.
    public string Connected => !Tunnel ? null : LogState == "Connected" ? Code : LogState == null ? "" : null;
    /// Connected, but to neither flag's country (or to a server the log doesn't name).
    public bool Elsewhere => Connected is string c && !Countries.Any(k => k.Code == c);
    /// Between a connect (a click, or the app's own) and the connection.
    public bool Connecting => (Pending != null && !Disconnecting) || LogState is "Connecting" or "FindingServer" or "Reconnecting";

    /// A flag is lit when connected to its country, and both are when connected anywhere else.
    public bool Lit(string code) => Pending == null && !Connecting && (Connected == code || Elsewhere);
    /// A flag blinks while its click is in progress (connect or disconnect); without a click, while the app connects
    /// to its country, and both while it connects anywhere else.
    public bool Blinks(string code) => Pending != null ? Pending == code
        : Connecting && Code.Length > 0 && (Code == code || !Countries.Any(k => k.Code == Code));

    public void Refresh(bool tunnel) {
        Tunnel = tunnel;
        try { Tail(); } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        if (Pending == null) return;
        // a connect ends with the next connection, wherever it went (the app may have been switched meanwhile)
        bool done = Disconnecting ? !Tunnel || _disconnects > _pendingDisconnects || _connects > _pendingConnects
                                  : _connects > _pendingConnects;
        if (done || (DateTime.UtcNow - _pendingAt).TotalSeconds > PendingSec) { Pending = null; Disconnecting = false; }
    }

    /// Connects to the fastest server in that country, or disconnects if already connected there.
    public void Click(string code) {
        if (!Installed || Pending == code) return;
        bool disconnect = Connected == code && !Connecting;
        Pending = code; Disconnecting = disconnect;
        _pendingAt = DateTime.UtcNow; _pendingConnects = _connects; _pendingDisconnects = _disconnects;
        ShellExecute(IntPtr.Zero, "open", Exe, disconnect ? "-d" : $"-c -g \"{NameOf(code)}\"", null, 0);
    }

    /// The newest log first. By name, not by the directory's size and time: those lag while the app holds the file
    /// open and appends to it. Names sort in order: app-20261217.log, app-20261217_001.log, ..., app-20261218.log.
    static string[] Logs() => Directory.GetFiles(LogDir, "app-2*.log").OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal).ToArray();

    void Tail() {
        var logs = Logs();
        if (logs.Length == 0) return;
        if (_file == null) {
            // first run: the newest state line, going back through older logs (each is at most ~10 MB)
            _file = logs[0]; _pos = 0;
            foreach (var f in logs.Take(6)) if (Scan(f, 0)) break;
            return;
        }
        if (logs[0] != _file) { _file = logs[0]; _pos = 0; }   // a new day or a rotated log
        Scan(_file, _pos);
    }

    /// Reads the file from pos (up to its last whole line) and keeps the last state line's values; for the tailed file,
    /// moves _pos past what was read. True if a state line was found.
    bool Scan(string path, long pos) {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long len = fs.Length;   // the real length (the open handle's), not the directory's
        if (path == _file && len < pos) pos = _pos = 0;   // truncated or replaced
        if (len <= pos) return false;
        var buf = new byte[len - pos];
        fs.Seek(pos, SeekOrigin.Begin);
        int n = 0, r;
        while (n < buf.Length && (r = fs.Read(buf, n, buf.Length - n)) > 0) n += r;
        int end = Array.LastIndexOf(buf, (byte)'\n', n - 1);
        if (end < 0) return false;
        if (path == _file) _pos = pos + end + 1;
        string text = Encoding.UTF8.GetString(buf, 0, end + 1);
        int at = text.LastIndexOf(Marker, StringComparison.Ordinal);
        if (at < 0) return false;
        int eol = text.IndexOf('\n', at);
        var m = StateRx.Match(text.Substring(at, (eol < 0 ? text.Length : eol) - at));
        if (!m.Success) return false;
        LogState = m.Groups[1].Value;
        if (LogState == "Connected") _connects++;
        else if (LogState == "Disconnected") _disconnects++;
        Server = m.Groups[2].Value == "null" ? "" : m.Groups[2].Value.Trim();
        string host = m.Groups[3].Value;
        int letters = 0;
        while (letters < host.Length && char.IsAsciiLetterLower(host[letters])) letters++;
        Code = letters > 0 && letters < host.Length && char.IsAsciiDigit(host[letters]) ? host[..letters] : "";
        return true;
    }

    public static string NameOf(string code) => Countries.FirstOrDefault(k => k.Code == code).Name ?? code.ToUpperInvariant();
}
