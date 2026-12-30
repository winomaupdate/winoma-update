using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WinomaUpdate;

/// <summary>Win32 calls: process list, Restart Manager (polite close), console font, stay-awake.</summary>
static partial class Native
{
    // ---- processes
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32
    {
        public uint dwSize, cntUsage, th32ProcessID; public nint th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID; public int pcPriClassBase; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }
    [DllImport("kernel32", SetLastError = true)] static extern nint CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] static extern bool Process32First(nint h, ref PROCESSENTRY32 e);
    [DllImport("kernel32", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] static extern bool Process32Next(nint h, ref PROCESSENTRY32 e);
    [DllImport("kernel32")] static extern bool CloseHandle(nint h);
    [DllImport("kernel32", SetLastError = true)] static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(nint h, uint flags, StringBuilder sb, ref uint size);
    [DllImport("kernel32")] static extern bool GetProcessTimes(nint h, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32")] static extern bool ProcessIdToSessionId(uint pid, out uint session);
    [DllImport("ntdll")] static extern int NtQueryInformationProcess(nint h, int cls, nint buf, int len, out int ret);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern int GetApplicationUserModelId(nint h, ref uint len, StringBuilder? sb);

    const uint QUERY_LIMITED = 0x1000;

    public static List<Proc> Processes()
    {
        var list = new List<Proc>();
        nint snap = CreateToolhelp32Snapshot(2, 0);
        if (snap == -1) return list;
        try
        {
            var e = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            for (bool ok = Process32First(snap, ref e); ok; ok = Process32Next(snap, ref e))
            {
                nint h = OpenProcess(QUERY_LIMITED, false, e.th32ProcessID);
                if (h == 0) continue;               // services of other accounts: never ours to touch
                try
                {
                    var sb = new StringBuilder(1024); uint n = 1024;
                    if (!QueryFullProcessImageNameW(h, 0, sb, ref n)) continue;
                    GetProcessTimes(h, out long created, out _, out _, out _);
                    ProcessIdToSessionId(e.th32ProcessID, out uint session);
                    list.Add(new Proc((int)e.th32ProcessID, (int)e.th32ParentProcessID, sb.ToString(), created, (int)session));
                }
                finally { CloseHandle(h); }
            }
        }
        finally { CloseHandle(snap); }
        return list;
    }

    [StructLayout(LayoutKind.Sequential)] struct IO_COUNTERS { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
    [DllImport("kernel32")] static extern bool GetProcessIoCounters(nint h, out IO_COUNTERS c);

    /// <summary>CPU time (100 ns units) and bytes read and written so far.</summary>
    public static (long Cpu, long Read, long Write)? Usage(int pid)
    {
        nint h = OpenProcess(QUERY_LIMITED, false, (uint)pid);
        if (h == 0) return null;
        try
        {
            if (!GetProcessTimes(h, out _, out _, out long k, out long u) || !GetProcessIoCounters(h, out var io)) return null;
            return (k + u, (long)io.ReadBytes, (long)io.WriteBytes);
        }
        finally { CloseHandle(h); }
    }

    [DllImport("kernel32")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    /// <summary>Of all processors together. Kernel time includes idle time.</summary>
    public static (long Idle, long All) ProcessorTime() => GetSystemTimes(out long i, out long k, out long u) ? (i, k + u) : default;

    [DllImport("iphlpapi")] static extern int GetExtendedTcpTable(nint table, ref int size, bool sorted, int family, int what, int reserved);
    /// <summary>Whether a process has a network connection open, or is opening one, to another machine. Windows tells this without admin rights.</summary>
    public static bool Connected(int pid)
    {
        foreach (var (family, row, state, remote, bytes, owner) in new[] { (2, 24, 0, 12, 4, 20), (23, 56, 48, 24, 16, 52) })     // IPv4 and IPv6: where things are in a row of the table
        {
            int size = 1 << 16, r; nint t = Marshal.AllocHGlobal(size);
            try
            {
                while ((r = GetExtendedTcpTable(t, ref size, false, family, 4 /* connections with their process */, 0)) == 122) t = Marshal.ReAllocHGlobal(t, size += 4096);
                if (r != 0) continue;
                for (int i = 0, n = Marshal.ReadInt32(t); i < n; i++)
                {
                    nint p = t + 4 + i * row;
                    if (Marshal.ReadInt32(p, owner) != pid || Marshal.ReadInt32(p, state) is not (3 or 5)) continue;       // opening, open
                    var a = new byte[bytes]; Marshal.Copy(p + remote, a, 0, bytes);
                    if (!System.Net.IPAddress.IsLoopback(new(a))) return true;
                }
            }
            finally { Marshal.FreeHGlobal(t); }
        }
        return false;
    }

    [DllImport("advapi32", CharSet = CharSet.Unicode)] static extern nint OpenSCManagerW(string? machine, string? db, uint access);
    [DllImport("advapi32", CharSet = CharSet.Unicode)] static extern nint OpenServiceW(nint scm, string name, uint access);
    [DllImport("advapi32")] static extern bool QueryServiceStatusEx(nint s, int level, [Out] int[] status, int size, out int needed);
    [DllImport("advapi32")] static extern bool CloseServiceHandle(nint h);
    /// <summary>Process id of a running service, 0 when it is stopped.</summary>
    public static int ServicePid(string name)
    {
        nint scm = OpenSCManagerW(null, null, 1), s = scm == 0 ? 0 : OpenServiceW(scm, name, 4);
        try { var st = new int[9]; return s != 0 && QueryServiceStatusEx(s, 0, st, 36, out _) ? st[7] : 0; }
        finally { if (s != 0) CloseServiceHandle(s); if (scm != 0) CloseServiceHandle(scm); }
    }

    [DllImport("advapi32")] static extern bool OpenProcessToken(nint p, uint access, out nint token);
    [DllImport("advapi32")] static extern bool GetTokenInformation(nint t, int cls, out int v, int len, out int ret);
    /// <summary>A process whose token cannot be read is not one of ours at this level, so it counts as elevated.</summary>
    public static bool IsElevated(int pid)
    {
        nint h = OpenProcess(QUERY_LIMITED, false, (uint)pid);
        if (h == 0) return true;
        try { if (!OpenProcessToken(h, 8, out nint t)) return true; try { return !GetTokenInformation(t, 20, out int v, 4, out _) || v != 0; } finally { CloseHandle(t); } }
        finally { CloseHandle(h); }
    }

    /// <summary>Started "as administrator" by someone whose normal programs are not. False where everything runs as admin anyway (UAC off): there is no other way there.</summary>
    public static bool RunAsAdministrator
    {
        get
        {
            if (!OpenProcessToken(-1 /* this process */, 8, out nint t)) return false;
            try { return GetTokenInformation(t, 18 /* TokenElevationType */, out int v, 4, out _) && v == 2 /* full */; } finally { CloseHandle(t); }
        }
    }

    public static string? CommandLine(int pid)
    {
        nint h = OpenProcess(QUERY_LIMITED, false, (uint)pid);
        if (h == 0) return null;
        try
        {
            NtQueryInformationProcess(h, 60, 0, 0, out int len);
            if (len <= 0) return null;
            nint buf = Marshal.AllocHGlobal(len);
            try
            {
                if (NtQueryInformationProcess(h, 60, buf, len, out _) != 0) return null;
                int bytes = (ushort)Marshal.ReadInt16(buf);
                return Marshal.PtrToStringUni(Marshal.ReadIntPtr(buf, nint.Size), bytes / 2);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { CloseHandle(h); }
    }

    /// <summary>The app identity of a packaged (MSIX) process, used to start it again.</summary>
    public static string? AppUserModelId(int pid)
    {
        nint h = OpenProcess(QUERY_LIMITED, false, (uint)pid);
        if (h == 0) return null;
        try
        {
            uint n = 0;
            GetApplicationUserModelId(h, ref n, null);
            if (n == 0) return null;
            var sb = new StringBuilder((int)n);
            return GetApplicationUserModelId(h, ref n, sb) == 0 ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    // ---- files, by handle: a path in the user's own folders can be pointed somewhere else between a check and its use
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint how, uint flags, nint template);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, StringBuilder path, uint size, uint flags);
    [DllImport("advapi32")] static extern uint GetSecurityInfo(SafeFileHandle h, int type, uint what, out nint owner, nint group, nint dacl, nint sacl, out nint descriptor);
    [DllImport("advapi32")] static extern uint SetSecurityInfo(SafeFileHandle h, int type, uint what, byte[] owner, nint group, nint dacl, nint sacl);
    [DllImport("kernel32")] static extern nint LocalFree(nint p);

    /// <summary>Where an open file really is, with every link on the way followed. Null when Windows cannot tell.</summary>
    public static string? RealPath(SafeFileHandle h)
    {
        var sb = new StringBuilder(32768); uint n = GetFinalPathNameByHandleW(h, sb, 32768, 0);
        return n is 0 or >= 32768 ? null : sb.ToString();
    }
    public static string? RealPath(string path)
    {
        using var h = CreateFileW(path, 0, 7 /* share all */, 0, 3 /* existing */, 0x02000000 /* folders too */, 0);
        return h.IsInvalid ? null : RealPath(h);
    }
    static bool Inside(string? real) => real != null && RealPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) is { } home && real.StartsWith(home + "\\", StringComparison.OrdinalIgnoreCase);
    /// <summary>False when a link leads out of the user's profile.</summary>
    public static bool InProfile(string path) => Inside(RealPath(path));

    /// <summary>Changes the owner of a file or folder that belongs to <paramref name="from"/> and really is in the user's profile.</summary>
    public static bool ChangeOwner(string path, SecurityIdentifier from, SecurityIdentifier to)
    {
        using var h = CreateFileW(path, 0x20000 | 0x80000 /* read control, write owner */, 7, 0, 3, 0x02000000 | 0x00200000 /* folders too; a link itself, not what it leads to */, 0);
        if (h.IsInvalid || !Inside(RealPath(h)) || GetSecurityInfo(h, 1 /* file */, 1 /* owner */, out nint owner, 0, 0, 0, out nint sd) != 0) return false;
        try { if (owner == 0 || !from.Equals(new SecurityIdentifier(owner))) return false; } finally { LocalFree(sd); }
        var sid = new byte[to.BinaryLength]; to.GetBinaryForm(sid, 0);
        return SetSecurityInfo(h, 1, 1, sid, 0, 0, 0) == 0;
    }

    /// <summary>Windows' own programs by full path: for a bare name Windows looks in our folder and the current one first.</summary>
    public static string System32(string exe) => Path.Combine(Environment.SystemDirectory, exe);
    public static readonly string Explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    // ---- Restart Manager: asks apps to close (WM_QUERYENDSESSION), never forces them
    [StructLayout(LayoutKind.Sequential)] struct RM_UNIQUE_PROCESS { public int pid; public int low; public int high; }
    [DllImport("rstrtmgr", CharSet = CharSet.Unicode)] static extern int RmStartSession(out uint h, int flags, StringBuilder key);
    [DllImport("rstrtmgr", CharSet = CharSet.Unicode)] static extern int RmRegisterResources(uint h, uint nFiles, string[]? files, uint nApps, RM_UNIQUE_PROCESS[] apps, uint nSvc, string[]? svc);
    [DllImport("rstrtmgr")] static extern int RmShutdown(uint h, uint flags, nint cb);
    [DllImport("rstrtmgr")] static extern int RmEndSession(uint h);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ServiceName;
        public int Type; public uint Status, Session; public int Restartable;
    }
    [DllImport("rstrtmgr")] static extern int RmGetList(uint h, out uint needed, ref uint count, [In, Out] RM_PROCESS_INFO[]? info, out uint reasons);

    static int WithSession(List<Proc> procs, Func<uint, int> use)
    {
        int rc = RmStartSession(out uint h, 0, new StringBuilder(64));
        if (rc != 0) return rc;
        try
        {
            var apps = procs.Select(p => new RM_UNIQUE_PROCESS { pid = p.Pid, low = (int)(p.Created & 0xFFFFFFFF), high = (int)(p.Created >> 32) }).ToArray();
            rc = RmRegisterResources(h, 0, null, (uint)apps.Length, apps, 0, null);
            return rc != 0 ? rc : use(h);
        }
        finally { RmEndSession(h); }
    }

    /// <summary>
    /// The processes that have a window (visible or hidden) and so can be asked to close. The others are helpers:
    /// one of those in the request makes Restart Manager refuse the whole of it (error 350).
    /// </summary>
    public static List<Proc> Askable(List<Proc> procs)
    {
        if (procs.Count == 0) return [];
        var pids = new HashSet<int>();
        WithSession(procs, h =>
        {
            uint n = 0; int rc = RmGetList(h, out uint need, ref n, null, out _);
            if (rc != 234 /* more data */) return rc;
            var info = new RM_PROCESS_INFO[need + 8]; n = (uint)info.Length;
            rc = RmGetList(h, out _, ref n, info, out _);
            for (int i = 0; rc == 0 && i < n; i++) if (info[i].Type is 1 or 2) pids.Add(info[i].Process.pid);   // main window, other window
            return rc;
        });
        return procs.Where(p => pids.Contains(p.Pid)).ToList();
    }

    /// <summary>Asks the processes to close. Returns 0, or the Restart Manager error if any refused.</summary>
    public static int AskToClose(List<Proc> procs) =>
        procs.Count == 0 ? 0 : WithSession(procs, h => RmShutdown(h, 0 /* no RmForceShutdown */, 0));

    delegate bool EnumProc(nint h, nint l);
    [DllImport("user32")] static extern bool EnumWindows(EnumProc cb, nint l);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint h, out int pid);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool PostMessageW(nint h, uint msg, nint w, nint l);

    /// <summary>Which of these have a top-level window, hidden ones included. Crash handlers and other helpers have none.</summary>
    public static List<Proc> WithWindow(List<Proc> procs)
    {
        var owners = new HashSet<int>();
        EnumWindows((h, _) => { GetWindowThreadProcessId(h, out int pid); owners.Add(pid); return true; }, 0);
        return procs.Where(p => owners.Contains(p.Pid)).ToList();
    }

    /// <summary>Something to wait on until the process ends, or null when it may not be watched.</summary>
    public static WaitHandle? ExitOf(int pid)
    {
        nint h = OpenProcess(0x100000 /* SYNCHRONIZE */, false, (uint)pid);
        return h == 0 ? null : new ManualResetEvent(false) { SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(h, true) };
    }

    /// <summary>Sends an ordinary "close" to the top-level windows, hidden ones included. For tray apps Restart Manager cannot ask.</summary>
    public static int PostClose(List<Proc> procs)
    {
        var pids = procs.Select(p => p.Pid).ToHashSet(); int sent = 0;
        EnumWindows((h, _) => { GetWindowThreadProcessId(h, out int pid); if (pids.Contains(pid) && PostMessageW(h, 0x10 /* WM_CLOSE */, 0, 0)) sent++; return true; }, 0);
        return sent;
    }

    // ---- console window
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct CONSOLE_FONT_INFOEX
    {
        public uint cbSize, nFont; public short x, y; public int family, weight;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string face;
    }
    [DllImport("kernel32")] static extern nint GetStdHandle(int n);
    [DllImport("kernel32")] static extern nint GetConsoleWindow();
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool SetCurrentConsoleFontEx(nint h, bool max, ref CONSOLE_FONT_INFOEX f);
    [DllImport("kernel32")] static extern bool GetConsoleMode(nint h, out uint mode);
    [DllImport("kernel32")] static extern bool SetConsoleMode(nint h, uint mode);
    [DllImport("shell32", CharSet = CharSet.Unicode)] static extern uint ExtractIconExW(string file, int index, out nint large, out nint small, uint count);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern nint SendMessageW(nint h, uint msg, nint w, nint l);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Size = 32 /* the union's other arm is larger */)] struct REASON_CONTEXT { public uint Version, Flags; [MarshalAs(UnmanagedType.LPWStr)] public string Reason; }
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern nint PowerCreateRequest(ref REASON_CONTEXT c);
    [DllImport("kernel32")] static extern bool PowerSetRequest(nint h, int type);
    [DllImport("kernel32")] static extern bool PowerClearRequest(nint h, int type);
    [DllImport("kernel32")] public static extern uint GetNamedPipeClientProcessId(nint pipe, out uint pid);
    [DllImport("kernel32")] public static extern uint GetNamedPipeServerProcessId(nint pipe, out uint pid);
    /// <summary>The window size when launched in its own window. Windows decides where it opens.</summary>
    public const int Columns = 115, Lines = 29;
    static nint _iconLarge, _iconSmall;

    /// <summary>Prepares the console for the TUI and returns a handle that restores the caller's terminal on exit.</summary>
    public static IDisposable SetupConsole(bool hosted)
    {
        nint o = GetStdHandle(-11), i = GetStdHandle(-10);
        bool hasOut = GetConsoleMode(o, out uint origOut), hasIn = GetConsoleMode(i, out uint origIn);
        if (hasOut) SetConsoleMode(o, origOut | 0x4);
        if (hasIn) SetConsoleMode(i, (origIn & ~0x40u) | 0x80);   // no QuickEdit: a stray click would freeze the page during a run
        if (hosted)
        {
            var f = new CONSOLE_FONT_INFOEX { cbSize = (uint)Marshal.SizeOf<CONSOLE_FONT_INFOEX>(), face = "Cascadia Mono", y = 17 /* conhost scales it for the display itself */, family = 54, weight = 400 };
            SetCurrentConsoleFontEx(o, false, ref f);
            if (GetConsoleWindow() is not 0 and var hwnd && Environment.ProcessPath is { } exe && ExtractIconExW(exe, 0, out _iconLarge, out _iconSmall, 1) > 0)
            {
                if (_iconLarge != 0) SendMessageW(hwnd, 0x80 /* WM_SETICON */, 1 /* ICON_BIG */, _iconLarge);
                if (_iconSmall != 0) SendMessageW(hwnd, 0x80 /* WM_SETICON */, 0 /* ICON_SMALL */, _iconSmall);
            }
            try { Console.SetWindowSize(Math.Min(Columns, Console.LargestWindowWidth), Math.Min(Lines, Console.LargestWindowHeight)); Console.BufferWidth = Console.WindowWidth; } catch { }
            Console.Title = $"Winoma Update {Ver.Short}";
        }
        try { Console.CursorVisible = false; } catch { }
        return new ConsoleRestore(o, i, hasOut, origOut, hasIn, origIn);
    }

    /// <summary>Selecting text with the mouse. On once the run is over: until then a click would stop the page from being updated.</summary>
    public static void MouseSelect(bool on)
    {
        nint i = GetStdHandle(-10);
        if (GetConsoleMode(i, out uint mode)) SetConsoleMode(i, (on ? mode | 0x40 : mode & ~0x40u) | 0x80);
    }

    sealed class ConsoleRestore(nint o, nint i, bool hasOut, uint origOut, bool hasIn, uint origIn) : IDisposable
    {
        bool _done;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            try { Console.CursorVisible = true; } catch { }
            if (hasIn) SetConsoleMode(i, origIn);
            if (hasOut) SetConsoleMode(o, origOut);
        }
    }

    static nint _awake; static bool _isAwake; static readonly Lock AwakeGate = new();
    /// <summary>No sleep while installing. A request on a handle: SetThreadExecutionState belongs to one thread, and await moves between them.</summary>
    public static void StayAwake(bool on)
    {
        lock (AwakeGate)
        {
            if (on == _isAwake) return;
            if (_awake == 0) { var c = new REASON_CONTEXT { Flags = 1, Reason = "Installing updates" }; _awake = PowerCreateRequest(ref c); }
            bool ok = on ? PowerSetRequest(_awake, 1 /* system */) : PowerClearRequest(_awake, 1);
            _isAwake = on; Log.Write($"keep awake {(on ? "on" : "off")}{(ok ? "" : " failed")}");
        }
    }
}

record Proc(int Pid, int Parent, string Path, long Created, int Session)
{
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
}
