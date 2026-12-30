using System.Diagnostics;

namespace WinomaUpdate;

/// <summary>
/// Decides which processes belong to a package, closes them politely, reopens what was open,
/// and closes what only the update opened.
/// </summary>
static class Apps
{
    static readonly int MySession = Process.GetCurrentProcess().SessionId;
    static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase) { "pwsh", "powershell", "cmd", "bash", "sh", "wsl", "wslhost", "conhost", "OpenConsole", "WindowsTerminal", "nu" };

    static readonly HashSet<string> Launchers = new(StringComparer.OrdinalIgnoreCase) { "explorer", "Flow.Launcher", "PowerToys.PowerLauncher", "Microsoft.CmdPal.UI", "sihost" };

    /// <summary>Something that was open before the update and how to open it again.</summary>
    /// <param name="Program">The file it was started from. Root.Path can be another one: it follows the file when an update moves it aside.</param>
    public record Running(Proc Root, string? AppId, string Arguments, string Program);

    static bool Under(string path, string folder) => path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);

    public static bool Belongs(AppUpdate a, Proc p)
    {
        if (p.Session != MySession || p.Session == 0) return false;     // services are not apps
        if (a.Rule.Processes.Contains(p.Name, StringComparer.OrdinalIgnoreCase) || a.Processes.Contains(p.Name, StringComparer.OrdinalIgnoreCase)) return true;
        if (a.Folders.Any(f => Under(p.Path, f))) return true;
        // Packaged apps: the folder name carries the version, so compare name and publisher instead.
        return a.Families.Any(f =>
        {
            int cut = f.LastIndexOf('_'); if (cut < 0) return false;
            int at = p.Path.IndexOf(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase); if (at < 0) return false;
            string dir = p.Path[(at + 13)..].Split('\\')[0];
            return dir.StartsWith(f[..cut] + "_", StringComparison.OrdinalIgnoreCase) && dir.EndsWith(f[cut..], StringComparison.OrdinalIgnoreCase);
        });
    }

    public static List<Proc> Of(AppUpdate a, List<Proc>? all = null) => (all ?? Native.Processes()).Where(p => Belongs(a, p)).ToList();

    /// <summary>Console programs (gh, deno, pwsh) hold somebody's work and cannot ask to save it.</summary>
    static bool IsConsole(Proc p)
    {
        try
        {
            using var r = new BinaryReader(File.Open(p.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            r.BaseStream.Position = 0x3C; r.BaseStream.Position = r.ReadInt32() + 0x5C;
            return r.ReadUInt16() == 3;
        }
        catch { return false; }
    }

    static HashSet<int> Ancestors(List<Proc> all)
    {
        var set = new HashSet<int>(); int pid = Environment.ProcessId;
        while (pid != 0 && set.Add(pid)) pid = all.FirstOrDefault(p => p.Pid == pid)?.Parent ?? 0;
        return set;
    }

    /// <summary>Why the app must not be closed now, or null.</summary>
    public static string? BusyReason(AppUpdate a)
    {
        var all = Native.Processes();
        if (a.Rule.SkipWhile.Count > 0 && all.FirstOrDefault(p => a.Rule.SkipWhile.Contains(p.Name, StringComparer.OrdinalIgnoreCase)) is { } w)
            return $"{w.Name} is running";
        if (a.Rule.Busy.Count == 0) return null;
        var mine = Of(a, all).Select(p => p.Pid).ToHashSet();
        if (mine.Count == 0) return null;
        var tree = new HashSet<int>(mine);
        for (bool grew = true; grew;) { grew = false; foreach (var p in all) if (tree.Contains(p.Parent) && tree.Add(p.Pid)) grew = true; }
        var me = Ancestors(all);
        foreach (var p in all)
        {
            if (!tree.Contains(p.Pid) || mine.Contains(p.Pid) || me.Contains(p.Pid)) continue;
            if (a.Rule.Busy.Contains(p.Name, StringComparer.OrdinalIgnoreCase) || (a.Rule.Busy.Contains("*") && !Shells.Contains(p.Name)))
                return $"{p.Name} is working in it";
        }
        return null;
    }

    /// <summary>The open windows-type apps of this package: one entry per app, not per helper process.</summary>
    public static List<Running> Snapshot(AppUpdate a)
    {
        var mine = Of(a); var pids = mine.Select(p => p.Pid).ToHashSet();
        // Without any window it is a leftover helper: nobody has it open, and it must not be "reopened".
        // Child modules spawned de-elevated by an elevated host (such as PowerToys Run) have Explorer as their OS parent, so check arguments too.
        return Native.WithWindow(mine.Where(p => !pids.Contains(p.Parent) && !IsConsole(p)).ToList())
            .Select(p => (Proc: p, Cmd: Native.CommandLine(p.Pid)))
            .Where(x => !IsSubprocess(x.Cmd))
            .Select(x => new Running(x.Proc, Native.AppUserModelId(x.Proc.Pid), ArgumentsOf(x.Cmd), ProgramOf(x.Cmd, x.Proc.Path))).ToList();
    }

    public static bool IsSubprocess(string? cmd) => cmd != null && (
        cmd.Contains("--started-from-runner", StringComparison.OrdinalIgnoreCase) ||
        cmd.Contains("-powerToysPid ", StringComparison.OrdinalIgnoreCase) ||
        cmd.Contains("--type=", StringComparison.OrdinalIgnoreCase) ||
        cmd.Contains("--utility-sub-type=", StringComparison.OrdinalIgnoreCase) ||
        cmd.Contains("--crashpad-handler", StringComparison.OrdinalIgnoreCase));

    /// <summary>True when this process is unelevated and at least one GUI process of the app is running elevated (UIPI blocks WM_CLOSE across elevation).</summary>
    public static bool HasElevated(AppUpdate a) => !Environment.IsPrivilegedProcess && Of(a).Any(p => !IsConsole(p) && Native.IsElevated(p.Pid));

    static string ProgramOf(string? cmd, string running)
    {
        cmd = cmd?.Trim() ?? ""; int exe = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        string first = cmd.StartsWith('"') ? cmd[1..].Split('"')[0] : exe < 0 ? "" : cmd[..(exe + 4)];
        return Path.IsPathFullyQualified(first) && Path.GetFileName(first).Equals(Path.GetFileName(running), StringComparison.OrdinalIgnoreCase) && File.Exists(first) ? first : running;
    }

    public static string ArgumentsOf(string? cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return "";
        cmd = cmd.Trim();
        if (cmd[0] == '"') { int q = cmd.IndexOf('"', 1); return q < 0 ? "" : cmd[(q + 1)..].Trim(); }
        int exe = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        int cut = exe >= 0 ? exe + 4 : cmd.IndexOf(' ');
        return cut < 0 || cut >= cmd.Length ? "" : cmd[cut..].Trim();
    }

    /// <summary>Asks the app to close, as Windows does at sign-out. Never forces. True when it is gone.</summary>
    public static async Task<bool> CloseAsync(AppUpdate a, Worker.Client? admin = null)
    {
        var targets = Of(a).Where(p => !IsConsole(p)).ToList();
        if (targets.Count == 0) return true;
        if (!Environment.IsPrivilegedProcess && targets.Any(p => Native.IsElevated(p.Pid)))
        {
            if (admin == null) { Log.Write($"close {a.Id}: running as administrator, and no admin half is available"); return false; }
            var allProcs = a.Processes.Concat(a.Rule.Processes).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return await admin.CallAsync<bool>("close", new Worker.CloseArg(a.Id, a.Folders, a.Families, allProcs));
        }
        var pids = targets.Select(p => p.Pid).ToHashSet();
        var ask = await Task.Run(() => Native.Askable(targets));
        // The app itself: main processes that own a window. Not the ones Restart Manager can ask, because that leaves out tray apps such as
        // PowerToys, whose main process was once ended as a "helper". A main process without any window is a stray helper and blocks nothing.
        var roots = Native.WithWindow(targets.Where(p => !pids.Contains(p.Parent)).ToList());
        if (roots.Count == 0 && ask.Count == 0) return true;
        int rc = await Task.Run(() => Native.AskToClose(ask));
        for (int i = 0; i < 12 && Alive(roots).Count > 0; i++) await Task.Delay(250);
        int sent = 0;
        if (Alive(roots).Where(p => !ask.Contains(p)).ToList() is { Count: > 0 } silent)
        {
            sent = Native.PostClose(silent);
            for (int i = 0; i < 32 && Alive(roots).Count > 0; i++) await Task.Delay(250);
        }
        var left = Alive([.. roots, .. ask]);
        Log.Write($"close {a.Id}: asked {ask.Count} of {targets.Count} process(es), rc={rc}, close messages={sent}, still open: {string.Join(", ", left.Select(p => p.Name))}");
        if (left.Count > 0) return false;
        // The app itself has closed. Its helpers normally follow; only those that stayed behind are ended.
        for (int i = 0; i < 20 && Alive(targets).Count > 0; i++) await Task.Delay(250);
        foreach (var p in Alive(targets))
            try { using var x = Process.GetProcessById(p.Pid); x.Kill(); Log.Write($"ended leftover helper {p.Name}"); } catch (Exception e) { Log.Write($"leftover {p.Name}: {e.Message}"); }
        return true;
    }

    /// <summary>True when these folders hold programs and every one is a command-line tool.</summary>
    public static bool OnlyConsole(List<string> folders)
    {
        var o = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true };
        var exes = folders.Where(Directory.Exists).SelectMany(f => Directory.EnumerateFiles(f, "*.exe", o)).Where(f => !Path.GetFileName(f).StartsWith("unins", StringComparison.OrdinalIgnoreCase)).Take(200).ToList();
        return exes.Count > 0 && exes.All(f => IsConsole(new Proc(0, 0, f, 0, 0)));
    }

    /// <summary>The longest-running process that keeps this app from being updated, or null when it is free.</summary>
    public static Proc? Blocker(AppUpdate a)
    {
        var all = Native.Processes();
        return all.Where(p => Belongs(a, p) || a.Rule.SkipWhile.Contains(p.Name, StringComparer.OrdinalIgnoreCase)).MinBy(p => p.Created);
    }

    /// <summary>What tells one build of a program file from another.</summary>
    public record Build(long Size, DateTime Time, string File, string Product)
    {
        public static Build Of(string exe)
        {
            try { var f = new FileInfo(exe); if (f.Exists) { var v = FileVersionInfo.GetVersionInfo(exe); return new(f.Length, f.LastWriteTimeUtc, v.FileVersion ?? "", v.ProductVersion ?? ""); } }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return new(0, default, "", "");
        }
        public bool Is(string version) => Plain(version) is { Length: > 0 } v && (v == Plain(File) || v == Plain(Product));
        /// <summary>"1, 2, 3, 0" and "1.2.3" are the same version.</summary>
        static string Plain(string v) { v = v.Replace(" ", "").Replace(',', '.'); while (v.EndsWith(".0")) v = v[..^2]; return v; }
    }

    /// <summary>
    /// Which of the programs that stayed open during the update still run an old version. Not all of them have to: AutoHotkey v1 scripts run a
    /// program of their own, which an update of v2 leaves alone. A browser puts the new program next to the old one until it is restarted, so
    /// an unchanged file counts as well when it is the version that was updated.
    /// </summary>
    /// <param name="was">The builds they were running, from before the update.</param>
    public static List<Running> Outdated(AppUpdate a, List<Running> open, List<Build> was)
    {
        var alive = Alive(open.Select(o => o.Root).ToList());
        return open.Zip(was).Where(x => alive.Contains(x.First.Root) && (a.IsMsix || Build.Of(x.First.Program) != x.Second || x.Second.Is(a.From))).Select(x => x.First).ToList();
    }

    /// <summary>Not the terminal this runs in, and nothing that runs as administrator: Explorer would open it again without those rights.</summary>
    public static List<Running> Restartable(List<Running> old)
    {
        var me = Ancestors(Native.Processes()); bool allAdmin = !Native.RunAsAdministrator && Native.IsElevated(Environment.ProcessId);     // UAC off: then Explorer does too
        return old.Where(o => !me.Contains(o.Root.Pid) && (allAdmin || !Native.IsElevated(o.Root.Pid))).ToList();
    }

    /// <summary>Closes each program politely and opens it again. One that refuses does not hold up the others. Returns those that stayed open, and whether one closed but could not be opened again.</summary>
    public static async Task<(List<Running> Left, bool Lost)> RestartAsync(AppUpdate a, List<Running> old)
    {
        var lost = await Task.WhenAll(StillOpen(old).Select(async o => { if (!await CloseOneAsync(o.Root)) return false; await Task.Delay(500); return !Open(a, o, o.Program); }));
        return (StillOpen(old), lost.Contains(true));
    }

    public static List<Running> StillOpen(List<Running> old) { var alive = Alive(old.Select(o => o.Root).ToList()); return old.Where(o => alive.Contains(o.Root)).ToList(); }

    /// <summary>Just this process. What it started is left alone: helpers follow by themselves, and another script is somebody's work.</summary>
    public static async Task<bool> CloseOneAsync(Proc p)
    {
        var ask = await Task.Run(() => Native.Askable([p])); int rc = await Task.Run(() => Native.AskToClose(ask));
        for (int i = 0; i < 12 && Alive([p]).Count > 0; i++) await Task.Delay(250);
        if (ask.Count == 0 && Alive([p]).Count > 0) { Native.PostClose([p]); for (int i = 0; i < 32 && Alive([p]).Count > 0; i++) await Task.Delay(250); }
        bool gone = Alive([p]).Count == 0; Log.Write($"close {p.Name} ({p.Pid}) to restart it: rc={rc}, {(gone ? "closed" : "still open")}"); return gone;
    }

    static List<Proc> Alive(List<Proc> procs)
    {
        var now = Native.Processes().Select(p => (p.Pid, p.Created)).ToHashSet();
        return procs.Where(p => now.Contains((p.Pid, p.Created))).ToList();
    }

    /// <summary>Opens again whatever was open before and is not any more. Returns what it opened.</summary>
    public static async Task<List<string>> ReopenAsync(AppUpdate a, List<Running> before, int settleMs)
    {
        if (before.Count == 0) return [];
        await Task.Delay(settleMs);     // many installers restart the app themselves
        var opened = new List<string>(); var now = Of(a);
        foreach (var r in before.DistinctBy(r => (r.Root.Name.ToLowerInvariant(), r.Arguments)))
        {
            if (now.Any(p => p.Name.Equals(r.Root.Name, StringComparison.OrdinalIgnoreCase))) continue;
            if (Open(a, r, r.Root.Path)) opened.Add(r.Root.Name);
        }
        return opened;
    }

    static bool Open(AppUpdate a, Running r, string program)
    {
        try
        {
            if (r.AppId != null) Process.Start(new ProcessStartInfo(Native.Explorer, $@"shell:AppsFolder\{r.AppId}"));
            else
            {
                string? exe = File.Exists(program) ? program : FindMoved(a, program);
                if (exe == null) { Log.Write($"reopen {a.Id}: {program} is gone"); return false; }
                OpenFromDesktop(exe, r.Arguments);
            }
            Log.Write($"reopened {r.Root.Name} {r.Arguments}"); return true;
        }
        catch (Exception e) { Log.Write($"reopen {program}: {e.Message}"); return false; }
    }

    /// <summary>
    /// Has Explorer start the app, as a click on its shortcut would. Started directly, an Electron app attaches to our
    /// console: the update window then stays open after we exit, and closing it kills the app.
    /// </summary>
    public static void OpenFromDesktop(string exe, string arguments)
    {
        // A shortcut silently cuts its arguments off at 1023 characters. Better none than half of them.
        if (arguments.Length > 1023) { Log.Write($"{Path.GetFileName(exe)}: {arguments.Length} characters of arguments do not fit in a shortcut, opened without"); arguments = ""; }
        string lnk = Path.Combine(Paths.Cache, $"reopen-{Guid.NewGuid():N}.lnk");
        dynamic s = ((dynamic)Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!).CreateShortcut(lnk);
        s.TargetPath = exe; s.Arguments = arguments; s.WorkingDirectory = Path.GetDirectoryName(exe)!; s.Save();
        Process.Start(new ProcessStartInfo(Native.Explorer, $"\"{lnk}\"") { UseShellExecute = false });
        _ = Task.Delay(15000).ContinueWith(_ => { try { File.Delete(lnk); } catch { } });
    }

    /// <summary>Apps that install into a folder named after the version.</summary>
    static string? FindMoved(AppUpdate a, string path)
    {
        string name = Path.GetFileName(path);
        foreach (var root in a.Folders.Append(Path.GetDirectoryName(Path.GetDirectoryName(path)) is { } up && Winget.CleanFolder(up) is { } ok ? ok : "").Where(Directory.Exists))
        {
            var hit = Directory.EnumerateFiles(root, name, new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true })
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            if (hit != null) return hit;
        }
        return null;
    }

    /// <summary>
    /// Processes of this package that appeared since the update started, from programs that were not running before.
    /// Once the installer has been gone for a few seconds, an app started from the desktop or a launcher is yours.
    /// </summary>
    public static List<Proc> OpenedByUpdate(AppUpdate a, List<Proc> before, DateTime finished)
    {
        var all = Native.Processes(); long late = finished.AddSeconds(3).ToFileTimeUtc();
        bool ByUser(Proc p) => p.Created > late && (all.FirstOrDefault(x => x.Pid == p.Parent) is { } parent
            ? Launchers.Contains(parent.Name) : a.IsMsix);
        var had = before.Where(p => Belongs(a, p)).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var old = before.Select(p => (p.Pid, p.Created)).ToHashSet();
        return Of(a, all).Where(p => !old.Contains((p.Pid, p.Created)) && !had.Contains(p.Name) && !IsConsole(p) && !ByUser(p)).ToList();
    }

    /// <summary>Closes apps the update itself opened. These hold nobody's work, so a refusal is ended after a wait.</summary>
    public static async Task<List<string>> CloseOpenedAsync(AppUpdate a, List<Proc> before, DateTime finished, Worker.Client? admin)
    {
        var closed = new List<string>();
        for (int quiet = 0; quiet < 8; quiet++)
        {
            var found = OpenedByUpdate(a, before, finished);
            if (found.Count > 0)
            {
                quiet = 0;
                closed.AddRange(found.Select(p => p.Name));
                await Task.Run(() => Native.AskToClose(Native.Askable(found)));
                await Task.Delay(1500);
                foreach (var p in Alive(found))
                {
                    try { using var x = Process.GetProcessById(p.Pid); x.Kill(); }
                    catch { if (admin != null) await admin.CallAsync<bool>("kill", p); }
                }
                Log.Write($"closed what {a.Id} opened: {string.Join(", ", found.Select(p => p.Name).Distinct())}");
                if (closed.Count > 60) break;
            }
            await Task.Delay(1000);
        }
        return closed.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
