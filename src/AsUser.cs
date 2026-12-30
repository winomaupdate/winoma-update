using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace WinomaUpdate;

/// <summary>
/// For a run started from an administrator terminal. Per-user apps and tools must not be installed as administrator: some installers refuse,
/// others start the app as administrator or leave files that belong to Administrators. A copy running as the normal user does that part.
/// </summary>
static class AsUser
{
    static readonly Lazy<Task<Worker.Client?>> Half = new(async () =>
    {
        try { var c = await Worker.Client.StartNormalAsync(); Log.Write(c == null ? "no normal half: per-user installs run as administrator" : "running as administrator; the normal half does the per-user installs"); return c; }
        catch (Exception e) { Log.Write($"no normal half: {e.Message}"); return null; }
    });

    /// <summary>The copy running as the normal user. Null when this process is one already, or when none can be started: then do it here.</summary>
    public static Task<Worker.Client?> HalfAsync() => Needed ? Half.Value : Task.FromResult<Worker.Client?>(null);
    public static void Close() { if (Half.IsValueCreated && Half.Value is { IsCompletedSuccessfully: true, Result: { } c }) c.Dispose(); }

#if DEBUG
    /// <summary>Lets the two halves be tested without an administrator terminal.</summary>
    static readonly bool Pretend = Environment.GetEnvironmentVariable("WU_PRETEND_ADMIN") is not null && !Environment.GetCommandLineArgs().Contains("--worker");
    static readonly bool RealStart = Environment.GetEnvironmentVariable("WU_PRETEND_ADMIN") == "2";      // the real way to start it, which Windows refuses to a normal user (error 1314): tests the fallback
#else
    const bool Pretend = false, RealStart = false;
#endif
    static bool Needed => Pretend || Native.RunAsAdministrator;

    /// <summary>Starts a program without a window as the user of the desktop, with that user's normal rights. Null when that is not possible.</summary>
    public static int? Start(string commandLine)
    {
        if (!RealStart && (Pretend || !Native.RunAsAdministrator))
        {
            int cut = commandLine.IndexOf("\" ", StringComparison.Ordinal);
            using var p = Process.Start(new ProcessStartInfo(commandLine[1..cut], commandLine[(cut + 2)..]) { UseShellExecute = false, CreateNoWindow = true });
            return p?.Id;
        }
        GetWindowThreadProcessId(GetShellWindow(), out uint shell);
        if (shell == 0 || Native.IsElevated((int)shell)) { Log.Write("no desktop with normal rights to start from"); return null; }
        nint proc = OpenProcess(0x1000 /* query limited */, false, shell), token = 0, copy = 0;
        try
        {
            if (proc == 0 || !OpenProcessToken(proc, 2 | 8 /* duplicate, query */, out token)) { Log.Write($"desktop token: error {Marshal.GetLastWin32Error()}"); return null; }
            using (var who = new WindowsIdentity(token)) using (var me = WindowsIdentity.GetCurrent())
                if (who.User != me.User) { Log.Write("the desktop belongs to another user"); return null; }
            if (!DuplicateTokenEx(token, 0x1 | 0x2 | 0x8 | 0x80 | 0x100 /* assign, duplicate, query, adjust default and session */, 0, 2, 1 /* primary */, out copy)) { Log.Write($"copy of the desktop token: error {Marshal.GetLastWin32Error()}"); return null; }
            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), dwFlags = 1 /* use wShowWindow */, wShowWindow = 0 };
            if (!CreateProcessWithTokenW(copy, 0, null, new StringBuilder(commandLine), 0x08000000 /* no window */, 0, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ref si, out var pi)) { Log.Write($"start with normal rights: error {Marshal.GetLastWin32Error()}"); return null; }
            CloseHandle(pi.hThread); CloseHandle(pi.hProcess); return pi.dwProcessId;
        }
        finally { foreach (var h in new[] { copy, token, proc }) if (h != 0) CloseHandle(h); }
    }

    /// <summary>What an administrator creates belongs to the group Administrators. Gives our own files, and the per-user folders named here, back to the user.</summary>
    public static void TakeBack(IEnumerable<string> folders)
    {
        if (!Native.RunAsAdministrator) return;
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "\\";
        using var me = WindowsIdentity.GetCurrent(); var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null); int n = 0;
        void One(FileSystemInfo f) { if (Native.ChangeOwner(f.FullName, admins, me.User!)) n++; }
        foreach (var dir in folders.Where(f => f.StartsWith(profile, StringComparison.OrdinalIgnoreCase)).Concat([Paths.Data, Path.Combine(Path.GetTempPath(), "WinGet"), Path.Combine(local, @"Packages\Microsoft.DesktopAppInstaller_8wekyb3d8bbwe\LocalState")]).Distinct(StringComparer.OrdinalIgnoreCase))
            try
            {
                var top = new DirectoryInfo(dir); if (!top.Exists || top.LinkTarget != null) continue;
                One(top); foreach (var f in top.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })) One(f);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write($"owner of {dir}: {e.Message}"); }
        if (n > 0) Log.Write($"{n} files and folders given back to {me.Name}");
    }

    /// <summary>A mutex that the normal copies can use as well when an administrator run made it. By default only administrators could.</summary>
    public static Mutex SharedMutex(bool own, string name, out bool created)
    {
        using var me = WindowsIdentity.GetCurrent(); var s = new MutexSecurity();
        s.AddAccessRule(new MutexAccessRule(me.User!, MutexRights.FullControl, AccessControlType.Allow));
        return MutexAcl.Create(own, name, out created, s);
    }

    /// <summary>The same for an event.</summary>
    public static EventWaitHandle SharedEvent(string name)
    {
        using var me = WindowsIdentity.GetCurrent(); var s = new EventWaitHandleSecurity();
        s.AddAccessRule(new EventWaitHandleAccessRule(me.User!, EventWaitHandleRights.FullControl, AccessControlType.Allow));
        return EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, name, out _, s);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO { public int cb; public string? lpReserved, lpDesktop, lpTitle; public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags; public short wShowWindow, cbReserved2; public nint lpReserved2, hStdInput, hStdOutput, hStdError; }
    [StructLayout(LayoutKind.Sequential)] struct PROCESS_INFORMATION { public nint hProcess, hThread; public int dwProcessId, dwThreadId; }
    [DllImport("user32")] static extern nint GetShellWindow();
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(nint w, out uint pid);
    [DllImport("kernel32", SetLastError = true)] static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32")] static extern bool CloseHandle(nint h);
    [DllImport("advapi32", SetLastError = true)] static extern bool OpenProcessToken(nint p, uint access, out nint token);
    [DllImport("advapi32", SetLastError = true)] static extern bool DuplicateTokenEx(nint t, uint access, nint attributes, int level, int type, out nint copy);
    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool CreateProcessWithTokenW(nint token, int logon, string? app, StringBuilder commandLine, uint flags, nint env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
}
