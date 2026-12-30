using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace WinomaUpdate;

/// <summary>What an installer is doing right now.</summary>
record Act(string Who, double Cpu, double WrittenMb, double DiskRate, int Files, int FilesExpected, double IdleSeconds, string? Blocker, List<string> Feed);

/// <summary>
/// Watches a running installer from the outside, because silent installers report nothing: its log file, the files
/// changing in the app's folder, and the CPU and disk use of the installer processes.
/// </summary>
sealed partial class Activity : IDisposable
{
    readonly Action<Prog> _report; readonly string? _logPrefix; readonly bool _windows; readonly int _expected;
    readonly DateTime _started = DateTime.UtcNow; readonly Timer _timer; readonly Lock _gate = new();
    readonly List<FileSystemWatcher> _watch = []; readonly ConcurrentDictionary<string, byte> _files = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, long> _read = []; readonly Dictionary<(int Pid, long Created), (long Cpu, long Read, long Write)> _use = [];
    readonly LinkedList<string> _feed = new(); readonly Dictionary<string, int> _holders = [];
    Prog _last = new("starting"); long _tick = Stopwatch.GetTimestamp(), _active = Stopwatch.GetTimestamp(); double _written; string? _blocker; volatile string? _file;

    readonly string[] _words; readonly bool _office; bool _msi;
    /// <param name="id">Package id, for its installer log; null for Windows Update.</param>
    public Activity(string? id, string name, IEnumerable<string> folders, Action<Prog> report)
    {
        _words = $"{id} {name}".Split((char[])['.', ' ', '-', '_'], StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 4 && w is not ("Microsoft" or "Windows")).ToArray();
        _report = report; _windows = id == null; _office = id == Office.Id; _logPrefix = id == null ? null : Paths.InstallerLog(id);
        foreach (var f in folders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!_office) _expected += Directory.EnumerateFiles(f, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Take(50000).Count();
                var w = new FileSystemWatcher(f) { IncludeSubdirectories = true, InternalBufferSize = 65536, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
                w.Created += (_, e) => Touched(e.FullPath); w.Changed += (_, e) => Touched(e.FullPath); w.Renamed += (_, e) => Touched(e.FullPath);
                w.EnableRaisingEvents = true; _watch.Add(w);
            }
            catch (Exception e) { Log.Write($"watch {f}: {e.Message}"); }
        }
        _timer = new Timer(_ => Tick(), null, 300, 500);
    }

    /// <summary>Installer progress goes through here, so it is not lost between activity updates.</summary>
    public void Progress(Prog p) { _defender = p.Items?.Any(i => i.State.EndsWith('%') && i.Title.Contains("Defender")) == true; lock (_gate) { if (_office && p.Phase != _last.Phase) Add(p.Phase); _last = p; } _report(p with { Act = _snapshot }); }
    volatile Act? _snapshot;

    void Touched(string path)
    {
        string name = Path.GetFileName(path);
        if (!name.Contains('.')) return;    // folders
        if (_files.TryAdd(path, 0)) _file = name;
        _active = Stopwatch.GetTimestamp();
    }

    void Tick()
    {
        if (!_gate.TryEnter()) return;
        try
        {
            if (_file is { } f) { _file = null; Add($"writing {f}"); }
            if (_windows) { ReadServicingLog(); if (_defender) ReadDefenderLog(); } else ReadLogs();
            double secs = Stopwatch.GetElapsedTime(_tick).TotalSeconds; _tick = Stopwatch.GetTimestamp();
            double cpu = 0, disk = 0; var who = new List<string>();
            foreach (var p in InstallerProcesses())
            {
                if (Native.Usage(p.Pid) is not { } now) continue;
                if (_use.TryGetValue((p.Pid, p.Created), out var was))
                {
                    cpu += (now.Cpu - was.Cpu) / 1e7; disk += now.Read - was.Read + now.Write - was.Write; _written += now.Write - was.Write;
                }
                _use[(p.Pid, p.Created)] = now; who.Add(p.Name);
            }
            cpu = Math.Max(0, 100 * cpu / Math.Max(secs, 0.05) / Environment.ProcessorCount); disk = Math.Max(0, disk / Math.Max(secs, 0.05) / 1048576);
            if (cpu > 0.2 || disk > 0.01) _active = Stopwatch.GetTimestamp();
            // Office pauses for a minute or more between its last steps. That is normal, so it is said and not coloured as trouble.
            double idle = Math.Round(Stopwatch.GetElapsedTime(_active).TotalSeconds); List<string> feed = _office && idle >= 20 ? [$"{_last.Phase}, quiet for {idle:0}s"] : [.. _feed];
            _snapshot = new Act(string.Join(", ", who.Distinct().Take(3)), Math.Round(cpu, 1), Math.Round(_written / 1048576), Math.Round(disk, 1), _files.Count, _expected,
                _office ? 0 : idle, _blocker, feed);
            _report(_last with { Act = _snapshot });
        }
        catch (Exception e) { Log.Write($"activity: {e.Message}"); }
        finally { _gate.Exit(); }
    }

    void Add(string line)
    {
        if (_feed.Last?.Value == line) return;
        _feed.AddLast(line); if (_feed.Count > 4) _feed.RemoveFirst();
    }

    static readonly string[] WindowsNames = ["TiWorker", "TrustedInstaller", "MRT", "wusa", "MpSigStub", "drvinst"];
    List<Proc> InstallerProcesses()
    {
        var all = Native.Processes();
        if (_windows) return all.Where(p => (_defender && p.Name is "MsMpEng" or "MpCmdRun") || WindowsNames.Contains(p.Name, StringComparer.OrdinalIgnoreCase) || p.Path.Contains(@"\SoftwareDistribution\", StringComparison.OrdinalIgnoreCase)).ToList();
        if (_office) return all.Where(p => p.Name is "OfficeClickToRun" or "OfficeC2RClient" or "integrator").ToList();
        // Everything winget's service started, plus the Windows Installer service.
        var tree = all.Where(p => p.Name.Equals("WindowsPackageManagerServer", StringComparison.OrdinalIgnoreCase) && Native.IsElevated(p.Pid) == Environment.IsPrivilegedProcess).Select(p => p.Pid).ToHashSet(); var servers = tree.ToHashSet();
        for (bool grew = true; grew;) { grew = false; foreach (var p in all) if (tree.Contains(p.Parent) && tree.Add(p.Pid)) grew = true; }
        // The Windows Installer service is shared by both lanes; count it only when this install uses it.
        bool msi = _msi || all.Any(p => tree.Contains(p.Pid) && p.Name.Equals("msiexec", StringComparison.OrdinalIgnoreCase));
        return all.Where(p => (tree.Contains(p.Pid) && !servers.Contains(p.Pid) && p.Name != "conhost") || (msi && p.Session == 0 && p.Name.Equals("msiexec", StringComparison.OrdinalIgnoreCase))).ToList();
    }

    // ---- installer logs
    void ReadLogs()
    {
        // The folder lists a log that is still being written as empty. Only asking for the file itself gives its real size.
        var logs = new DirectoryInfo(Paths.Logs).GetFiles(_logPrefix + "*").Where(f => { f.Refresh(); return f.Exists; }).Where(f => f.LastWriteTimeUtc >= _started && f.Length > 200).ToList();
        if (logs.Count == 0)
        {
            // Setups that ignore the requested log path (Windows SDK) write to a folder of their own under TEMP. Only files that carry the
            // app's name: the other lane and other programs write there too.
            var o = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 1, IgnoreInaccessible = true };
            try { logs = new DirectoryInfo(Path.GetTempPath()).EnumerateFiles("*.log", o).Where(f => f.CreationTimeUtc >= _started && _words.Any(w => f.FullName.Contains(w, StringComparison.OrdinalIgnoreCase))).OrderBy(f => f.LastWriteTimeUtc).TakeLast(3).ToList(); } catch (IOException) { }
        }
        foreach (var f in logs)
            try { ReadLog(f); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }      // locked or gone: the CPU and disk figures still count
    }

    /// <summary>Where the last complete line ends. Counted in the file's own bytes: decoded text is longer when the log is not UTF-8.</summary>
    public static int LinesEnd(ReadOnlySpan<byte> b, bool wide)
    {
        if (!wide) return b.LastIndexOf((byte)'\n') + 1;
        for (int i = (b.Length & ~1) - 2; i >= 0; i -= 2) if (b[i] == '\n' && b[i + 1] == 0) return i + 2;
        return 0;
    }

    void ReadLog(FileInfo f)
    {
        using var s = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        bool wide = s.ReadByte() == 0xFF && s.ReadByte() == 0xFE;
        long at = _read.GetValueOrDefault(f.FullName);
        if (s.Length <= at) return;
        if (s.Length - at > 1 << 20) at = (s.Length - (1 << 18)) & ~1L;     // far behind: only the end matters
        s.Position = at;
        var buf = new byte[s.Length - at]; int end = LinesEnd(buf.AsSpan(0, s.Read(buf)), wide); if (end == 0) return;      // keep half a line for the next round
        string text = (wide ? Encoding.Unicode : Encoding.UTF8).GetString(buf, 0, end);
        _read[f.FullName] = at + end;
        _active = Stopwatch.GetTimestamp();
        foreach (var line in text.Split('\n'))
        {
            string? held = null; _msi |= line.Contains("MSI (") || line.StartsWith("Action start");
            if (Translate(line.Trim(), ref held) is { } t) Add(t);
            // Shared runtime files are "held" by many programs; the real one shows up most often.
            if (held != null) { _holders[held] = _holders.GetValueOrDefault(held) + 1; _blocker = _holders.MaxBy(h => h.Value).Key; }
        }
    }

    static readonly string Cbs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Logs\CBS\CBS.log");
    long _cbs = -1;

    /// <summary>Windows' own servicing log: names every component a cumulative update works on.</summary>
    void ReadServicingLog()
    {
        try
        {
            using var s = new FileStream(Cbs, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (_cbs < 0 || s.Length < _cbs) { _cbs = s.Length; return; }      // start at the end; the log is replaced when full
            if (s.Length == _cbs) return;
            s.Position = Math.Max(_cbs, s.Length - 65536); _cbs = s.Length;
            var buf = new byte[s.Length - s.Position]; int n = s.Read(buf);
            _active = Stopwatch.GetTimestamp();
            if (CbsPackage().Matches(Encoding.UTF8.GetString(buf, 0, n)) is { Count: > 0 } m) Add(TranslateServicing(m[^1]));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // Defender updates bypass the servicing log and Windows gives them no percentage; their own installer keeps this one.
    static readonly string Stub = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Temp\MpSigStub.log");
    volatile bool _defender; long _stub = -1;
    void ReadDefenderLog()
    {
        try
        {
            using var s = new FileStream(Stub, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bool wide = s.ReadByte() == 0xFF && s.ReadByte() == 0xFE;
            if (_stub < 0 || s.Length < _stub) { _stub = s.Length; return; }
            if (s.Length == _stub) return;
            s.Position = Math.Max(_stub, (s.Length - 65536) & ~1L); _stub = s.Length;
            var buf = new byte[s.Length - s.Position]; int n = s.Read(buf);
            _active = Stopwatch.GetTimestamp();
            foreach (var l in (wide ? Encoding.Unicode : Encoding.UTF8).GetString(buf, 0, n).Split('\n').Select(l => l.Trim().Trim('-', '=', '*').Trim()).Where(l => l.Length > 5)) { Log.Write("defender: " + l); Add(l); }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [GeneratedRegex(@"CBS\s+(Appl|Plan|Exec|Stage): [^\r\n]*?[Pp]ackage:? (?:Microsoft-)?([A-Za-z][\w.-]+?)(?:-Package)?~")] public static partial Regex CbsPackage();
    public static string TranslateServicing(Match m) => (m.Groups[1].Value switch { "Appl" => "checking ", "Plan" => "planning ", "Stage" => "staging ", _ => "installing " }) + m.Groups[2].Value;

    [GeneratedRegex(@"Executing op: FileCopy\(SourceName=(?:[^,|]*\|)?([^,]+)")] private static partial Regex MsiCopy();
    [GeneratedRegex(@"Executing op: FileRemove\(,FileName=([^,]+),")] private static partial Regex MsiRemove();
    [GeneratedRegex(@"Action start [\d:]+: (\w+)")] private static partial Regex MsiAction();
    [GeneratedRegex(@"file (\S+?) is being held in use by the following process: Name: ([^,]+)|file (.+?) is being held in use by the following process: Name: ([^,]+)")] private static partial Regex MsiHeld();
    [GeneratedRegex(@"Applying execute package: ([^,]+)")] private static partial Regex BurnApply();
    [GeneratedRegex(@"Dest filename: (.+)$")] private static partial Regex InnoFile();
    [GeneratedRegex(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}\s+(\S.{5,})$")] private static partial Regex InnoLine();
    [GeneratedRegex(@"^(-- |Time stamp|Existing file|Version of|Installing the file|Successfully|Uninstaller|Dest |Non-|Same |Incrementing|Creating directory|Setting |Desired|Compression|Windows version|64-bit|Processor|User privileges|Admin|Setup version|Original Setup|Setup command|Will |Filename:|Parameters:|Process exit code|Log opened|Found |Stripped|Updating|Key:|Name:|Value:|Deleting|Skipping)")] private static partial Regex InnoNoise();
    [GeneratedRegex("(?<=[a-z])(?=[A-Z])")] private static partial Regex Words();

    static readonly Dictionary<string, string> Steps = new()
    {
        ["InstallValidate"] = "checking for files in use", ["CostFinalize"] = "working out disk space", ["RemoveExistingProducts"] = "removing the old version",
        ["InstallInitialize"] = "preparing", ["ProcessComponents"] = "registering components", ["RemoveFiles"] = "removing old files", ["InstallFiles"] = "copying files",
        ["WriteRegistryValues"] = "writing registry values", ["CreateShortcuts"] = "creating shortcuts", ["StartServices"] = "starting services", ["StopServices"] = "stopping services",
        ["InstallServices"] = "installing services", ["RegisterProduct"] = "registering the product", ["InstallFinalize"] = "applying the changes",
        ["UninstallPackageIdentityMSIX"] = "removing old Windows 11 context-menu package", ["InstallPackageIdentityMSIX"] = "registering Windows 11 context-menu package",
        ["RestoreBuiltInNewContextMenu"] = "updating Explorer context menus", ["Wix4CloseApplications_X64"] = "checking running apps", ["Wix4CloseApplicationsDeferred_X64"] = "closing running apps",
    };

    /// <summary>One installer log line as something readable, or null when it says nothing useful.</summary>
    public static string? Translate(string line, ref string? blocker)
    {
        if (MsiCopy().Match(line) is { Success: true } c) return $"writing {c.Groups[1].Value}";
        if (MsiRemove().Match(line) is { Success: true } r) return $"removing old {r.Groups[1].Value}";
        if (MsiHeld().Match(line) is { Success: true } h)
        {
            string file = h.Groups[1].Success ? h.Groups[1].Value : h.Groups[3].Value;
            blocker = (h.Groups[2].Success ? h.Groups[2] : h.Groups[4]).Value.Trim();
            return $"{Path.GetFileName(file)} is held open by {blocker}";
        }
        if (MsiAction().Match(line) is { Success: true } a && a.Groups[1].Value is not "INSTALL") return Steps.TryGetValue(a.Groups[1].Value, out var s) ? s : Words().Replace(a.Groups[1].Value, " ").ToLowerInvariant();
        if (BurnApply().Match(line) is { Success: true } b) return $"installing part {b.Groups[1].Value}";
        if (InnoFile().Match(line) is { Success: true } i) return $"writing {Path.GetFileName(i.Groups[1].Value)}";
        // Inno setups log their own steps in plain words, between a lot of per-file bookkeeping.
        if (InnoLine().Match(line) is { Success: true } m && !InnoNoise().IsMatch(m.Groups[1].Value)) return m.Groups[1].Value;
        return null;
    }

    public void Dispose() { _timer.Dispose(); foreach (var w in _watch) w.Dispose(); }
}
