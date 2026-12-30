using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Management.Deployment;
using Microsoft.Win32;

namespace WinomaUpdate;

/// <summary>winget through its COM API. Works the same in the normal and the admin process.</summary>
static class Winget
{
    // Lists returned by winget live in another process and support indexing only, not foreach.
    static List<T> L<T>(IReadOnlyList<T> s) { var r = new List<T>(s.Count); for (int i = 0; i < s.Count; i++) r.Add(s[i]); return r; }

    /// <summary>
    /// winget's default downloader (Delivery Optimization) can sit for its full 60 s timeout before falling back to a
    /// direct download. Choose the direct one (wininet), unless a downloader is already configured in winget settings.
    /// </summary>
    public static void PreferDirectDownloads()
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Packages\Microsoft.DesktopAppInstaller_8wekyb3d8bbwe\LocalState"), file = Path.Combine(dir, "settings.json");
            if (!Directory.Exists(dir)) return;
            var root = File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file), null, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject : null;
            root ??= new JsonObject { ["$schema"] = "https://aka.ms/winget-settings.schema.json" };
            if (root["network"] is not JsonObject net) root["network"] = net = [];
            if (net["downloader"] != null) return;
            net["downloader"] = "wininet";
            if (File.Exists(file)) File.Copy(file, file + ".bak-winoma-update", true);
            File.WriteAllText(file, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Log.Write("winget settings: network.downloader = wininet");
        }
        catch (Exception e) { Log.Write($"winget settings: {e.Message}"); }
    }

    static async Task<PackageCatalog> ConnectAsync(PackageManager pm)
    {
        var opts = new CreateCompositePackageCatalogOptions { CompositeSearchBehavior = CompositeSearchBehavior.LocalCatalogs };
        foreach (var c in L(pm.GetPackageCatalogs()))
        {
            if (c.Info.Explicit) continue;
            c.AcceptSourceAgreements = true;
            opts.Catalogs.Add(c);
        }
        var r = await pm.CreateCompositePackageCatalog(opts).ConnectAsync();
        return r.Status == ConnectResultStatus.Ok ? r.PackageCatalog : throw new Exception($"winget sources: {r.Status} {Hex(r.ExtendedErrorCode)}");
    }

    static async Task<CatalogPackage?> FindAsync(PackageManager pm, string id) => await FindAsync(await ConnectAsync(pm), id);
    static async Task<CatalogPackage?> FindAsync(PackageCatalog catalog, string id)
    {
        var o = new FindPackagesOptions();
        o.Selectors.Add(new PackageMatchFilter { Field = PackageMatchField.Id, Option = PackageFieldMatchOption.EqualsCaseInsensitive, Value = id });
        var r = await catalog.FindPackagesAsync(o);
        return L(r.Matches).Select(m => m.CatalogPackage).FirstOrDefault(p => p.IsUpdateAvailable) ?? L(r.Matches).FirstOrDefault()?.CatalogPackage;
    }

    /// <summary>Refreshes the winget source, then lists every installed package with a newer version, and Microsoft 365 when it has one.</summary>
    /// <param name="show">Ids to put in <paramref name="current"/> when they are installed and have nothing newer.</param>
    public static async Task<List<AppUpdate>> ScanAsync(bool refresh, HashSet<string>? show = null, System.Collections.Concurrent.ConcurrentBag<(string Id, string Name, string Version)>? current = null)
    {
        var office = Office.CheckAsync(); var pm = new PackageManager();
        if (refresh)
            foreach (var c in L(pm.GetPackageCatalogs()).Where(c => c.Info.Name == "winget"))
                try { await c.RefreshPackageCatalogAsync(); } catch (Exception e) { Log.Write($"source refresh: {e.Message}"); }
        var found = await (await ConnectAsync(pm)).FindPackagesAsync(new FindPackagesOptions());
        if (found.Status != FindPackagesResultStatus.Ok) throw new Exception($"winget scan: {found.Status} {Hex(found.ExtendedErrorCode)}");
        // Every question goes to winget's own process, so ask several at a time.
        var pending = new System.Collections.Concurrent.ConcurrentBag<CatalogPackage>();
        Parallel.ForEach(L(found.Matches).Select(m => m.CatalogPackage), new ParallelOptions { MaxDegreeOfParallelism = 8 }, p =>
        {
            if (p.IsUpdateAvailable) pending.Add(p);
            else if (show is { Count: > 0 } && show.Contains(p.Id) && p.InstalledVersion is { } v) current?.Add((p.Id, p.Name, v.Version));
        });
        var list = new List<AppUpdate>();
        foreach (var p in pending)
        {
            var cur = p.InstalledVersion; var next = p.DefaultInstallVersion;
            string scope = cur.GetMetadata(PackageVersionMetadataField.InstalledScope), type = cur.GetMetadata(PackageVersionMetadataField.InstallerType);
            string next1 = ""; try { next1 = next.GetApplicableInstaller(new InstallOptions())?.InstallerType.ToString() ?? ""; } catch { }
            var folders = new List<string> { cur.GetMetadata(PackageVersionMetadataField.InstalledLocation) };
            foreach (var code in L(cur.ProductCodes)) folders.AddRange(AppFolders(code));
            list.Add(new AppUpdate
            {
                Id = p.Id, Name = p.Name, From = cur.Version, To = next.Version, Source = next.PackageCatalog.Info.Name, InstallerType = type, NextType = next1,
                NeedsAdmin = scope.Equals("System", StringComparison.OrdinalIgnoreCase) || scope.Equals("Machine", StringComparison.OrdinalIgnoreCase),
                Folders = folders.Select(CleanFolder).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Families = L(cur.PackageFamilyNames),
            });
        }
        if (Office.Installed != null)
        {
            list.RemoveAll(a => a.Id.Equals("Microsoft.Office", StringComparison.OrdinalIgnoreCase));      // winget would run the full setup for it
            if (await office is { } o) list.Add(o);
        }
        return list;
    }

    /// <summary>Which of these still have an update waiting, read again after the run. Only these are looked up, not the whole PC.</summary>
    public static async Task<HashSet<string>> StillPendingAsync(List<AppUpdate> done)
    {
        var left = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in done.Where(a => a.Source == Office.Source)) if (Office.Installed < Version.Parse(o.To)) left.Add(o.Id);
        var ids = done.Where(a => a.Source != Office.Source).Select(a => a.Id).ToList();
        if (ids.Count == 0) return left;
        var catalog = await ConnectAsync(new PackageManager());
        foreach (var id in ids) if ((await FindAsync(catalog, id))?.IsUpdateAvailable == true) left.Add(id);
        return left;
    }

    /// <summary>
    /// A setup that wraps an MSI (PowerToys) registers itself without a folder; the MSI inside has it. Only the one with the app's own name:
    /// the others are shared parts such as .NET, and what runs on those is not this app.
    /// </summary>
    internal static List<string> AppFolders(string code)
    {
        var own = RegisteredFolders(code).ToList();
        if (own.Any(f => CleanFolder(f) != null) || DisplayName(code) is not { Length: >= 4 } name) return own;
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var all = hive.OpenSubKey(@"Software\Classes\Installer\Dependencies");
            foreach (var id in all?.GetSubKeyNames() ?? [])
            {
                using var part = all!.OpenSubKey(id); using var user = part?.OpenSubKey($@"Dependents\{code}");
                if (user == null || part!.GetValue("") is not string msi || msi.Equals(code, StringComparison.OrdinalIgnoreCase) || DisplayName(msi) is not { Length: >= 4 } inner) continue;
                if (name.StartsWith(inner, StringComparison.OrdinalIgnoreCase) || inner.StartsWith(name, StringComparison.OrdinalIgnoreCase)) own.AddRange(RegisteredFolders(msi));
            }
        }
        return own;
    }

    static readonly (RegistryKey Hive, string Root)[] Registered = [(Registry.CurrentUser, @"Software"), (Registry.LocalMachine, @"Software"), (Registry.LocalMachine, @"Software\WOW6432Node")];
    static string? DisplayName(string code) => Registered.Select(r => { using var k = r.Hive.OpenSubKey($@"{r.Root}\Microsoft\Windows\CurrentVersion\Uninstall\{code}"); return k?.GetValue("DisplayName") as string; }).FirstOrDefault(n => n != null);

    static IEnumerable<string> RegisteredFolders(string code)
    {
        foreach (var (hive, root) in Registered)
        {
            using var k = hive.OpenSubKey($@"{root}\Microsoft\Windows\CurrentVersion\Uninstall\{code}");
            if (k == null) continue;
            if (k.GetValue("InstallLocation") is string loc && loc.Trim() != "") yield return loc;
            foreach (var v in new[] { "DisplayIcon", "UninstallString" })
                if (k.GetValue(v) is string s && ExeFolder(s) is { } f) yield return f;
        }
    }

    public static string? ExeFolder(string s)
    {
        s = s.Trim();
        string path = s.StartsWith('"') ? s[1..].Split('"')[0] : s;
        int exe = path.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exe < 0) return null;
        path = path[..(exe + 4)];
        return Path.IsPathRooted(path) ? Path.GetDirectoryName(path) : null;    // drops a bare "MsiExec.exe"
    }

    /// <summary>Drops folders that are shared by many programs, so "belongs to this app" stays exact.</summary>
    public static string? CleanFolder(string? f)
    {
        if (string.IsNullOrWhiteSpace(f)) return null;
        try { f = Path.GetFullPath(f.Trim().Trim('"')).TrimEnd('\\'); } catch { return null; }
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (f.StartsWith(win, StringComparison.OrdinalIgnoreCase) || f.Contains(@"\Package Cache\", StringComparison.OrdinalIgnoreCase)) return null;
        string[] shared = [Env(Environment.SpecialFolder.ProgramFiles), Env(Environment.SpecialFolder.ProgramFilesX86), Env(Environment.SpecialFolder.LocalApplicationData),
            Env(Environment.SpecialFolder.ApplicationData), Env(Environment.SpecialFolder.UserProfile), Env(Environment.SpecialFolder.CommonApplicationData),
            Path.Combine(Env(Environment.SpecialFolder.LocalApplicationData), "Programs"), Path.Combine(Env(Environment.SpecialFolder.ProgramFiles), "Common Files")];
        return f.Length <= 3 || shared.Contains(f, StringComparer.OrdinalIgnoreCase) ? null : f;
        static string Env(Environment.SpecialFolder s) => Environment.GetFolderPath(s);
    }

    /// <summary>
    /// Downloads the installer now and puts it where winget looks first, so installing later needs no download.
    /// winget checks the hash again before using it; if the file is not accepted it simply downloads its own.
    /// </summary>
    public static async Task<string> DownloadAsync(AppUpdate a, Action<Prog> report, CancellationToken stop = default)
    {
        var pm = new PackageManager();
        var p = await FindAsync(pm, a.Id) ?? throw new Exception("not found");
        // A folder per process: the background download may still be cleaning up its own when a normal run starts.
        string dir = Path.Combine(Paths.Downloads, $"{a.Id}-{Environment.ProcessId}");
        foreach (var old in Directory.Exists(Paths.Downloads) ? new DirectoryInfo(Paths.Downloads).GetDirectories() : [])
            if (old.FullName.Equals(dir, StringComparison.OrdinalIgnoreCase) || old.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1)) try { old.Delete(true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Directory.CreateDirectory(dir);
        try
        {
            var op = pm.DownloadPackageAsync(p, new DownloadOptions { DownloadDirectory = dir, AcceptPackageAgreements = true, SkipDependencies = true });
            long total = 0, told = 0; double pct = -1;
            op.Progress = (_, x) => { total = (long)x.BytesRequired; told = (long)x.BytesDownloaded; pct = x.DownloadProgress > 0 ? x.DownloadProgress * 100 : -1; };
            // Which of the two moves depends on the downloader winget picks, so use whichever is further.
            var task = op.AsTask(stop);
            while (await Task.WhenAny(task, Task.Delay(400)) != task)
            {
                long done = 0; try { done = new DirectoryInfo(dir).GetFiles("*", SearchOption.AllDirectories).Sum(f => { f.Refresh(); return f.Length; }); } catch { }
                done = Math.Max(done, told);
                report(new("downloading", total > 0 ? Math.Min(100, 100.0 * done / total) : pct, done, total));
            }
            var r = await task;
            if (r.Status != DownloadResultStatus.Ok) throw new Exception($"{r.Status} {Hex(r.ExtendedErrorCode)}");
            var file = new DirectoryInfo(dir).GetFiles().Where(f => f.Extension != ".yaml").MaxBy(f => f.Length) ?? throw new Exception("no installer file");
            string hash;
            using (var s = file.OpenRead()) hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(s));
            string cache = Path.Combine(Path.GetTempPath(), "WinGet", $"{p.Id}.{p.DefaultInstallVersion.Version}");
            Directory.CreateDirectory(cache);
            string ready = Path.Combine(cache, hash);
            File.Move(file.FullName, ready, true);
            return ready;
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    /// <param name="preserve">Files the installer deletes; they are put back.</param>
    public static Task<Outcome> UpgradeAsync(string id, string name, IEnumerable<string> folders, List<string> preserve, Action<Prog> toScreen) => KeepingAsync(preserve, () => InstallAsync(id, name, folders, toScreen));

    /// <summary>Also puts the files back when the install fails halfway. One that cannot be put back is not kept quiet.</summary>
    internal static async Task<Outcome> KeepingAsync(List<string> preserve, Func<Task<Outcome>> install)
    {
        // With where it really is: put back as administrator, it must not end up somewhere else because a folder became a link meanwhile.
        var files = preserve.Where(File.Exists).Select(f => { using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); var b = new byte[s.Length]; s.ReadExactly(b); return (File: f, Bytes: b, Real: Native.RealPath(s.SafeFileHandle)); }).ToList(); string lost = "";
        static void Write(string f, byte[] bytes, string? real)
        {
            string dir = Path.GetDirectoryName(f)!; Directory.CreateDirectory(dir);
            if (!string.Equals(Native.RealPath(dir), Path.GetDirectoryName(real), StringComparison.OrdinalIgnoreCase)) throw new IOException("its folder now leads somewhere else");
            using var s = new FileStream(f, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            if (!string.Equals(Native.RealPath(s.SafeFileHandle), real, StringComparison.OrdinalIgnoreCase)) throw new IOException("its folder now leads somewhere else");
            s.Write(bytes);
        }
        void PutBack()
        {
            foreach (var (f, bytes, real) in files)
                try { if (!File.Exists(f)) { Write(f, bytes, real); Log.Write($"put back {f}"); } }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write($"put back {f}: {e.Message}"); lost = $"could not put back {f}: {e.Message}"; }
        }
        Outcome o;
        try { o = await install(); } finally { PutBack(); }
        return lost == "" ? o : o with { Ok = false, Error = o.Ok ? $"updated, but {lost}" : $"{o.Error}; {lost}" };
    }

    static async Task<Outcome> InstallAsync(string id, string name, IEnumerable<string> folders, Action<Prog> toScreen)
    {
        bool logs = Paths.LogsSafe; string log = Paths.InstallerLog(id);
        if (logs) foreach (var old in new DirectoryInfo(Paths.Logs).GetFiles(log + "*")) try { old.Delete(); } catch { }
        using var activity = new Activity(id, name, folders, toScreen);
        Action<Prog> report = activity.Progress;
        var pm = new PackageManager();
        var p = await FindAsync(pm, id);
        if (p == null) return new(false, false, false, "winget no longer finds it");
        if (!p.IsUpdateAvailable) return new(true, false, false, "");
        var how = new InstallOptions { AcceptPackageAgreements = true, PackageInstallMode = PackageInstallMode.Silent };
        if (logs) how.LogOutputPath = Path.Combine(Paths.Logs, log + ".log");
        var op = pm.UpgradePackageAsync(p, how);
        op.Progress = (_, x) => report(x.State switch
        {
            PackageInstallProgressState.Queued => new("waiting for another installer"),
            PackageInstallProgressState.Downloading => new("downloading", x.BytesRequired > 0 ? 100.0 * x.BytesDownloaded / x.BytesRequired : -1, (long)x.BytesDownloaded, (long)x.BytesRequired),
            PackageInstallProgressState.Installing => new("installing", x.InstallationProgress is > 0 and < 1 ? x.InstallationProgress * 100 : -1),
            _ => new("finishing"),
        });
        var r = await op;
        int hr = r.ExtendedErrorCode?.HResult ?? 0;
        Log.Write($"winget {id}: {r.Status} hr=0x{hr:X8} installer={r.InstallerErrorCode} reboot={r.RebootRequired}");
        if (r.Status == InstallResultStatus.Ok) return new(true, r.RebootRequired, false, "");
        return new(false, r.RebootRequired, IsInUse(hr, r.InstallerErrorCode), Explain(r.Status, hr, r.InstallerErrorCode), (uint)hr == 0x8A150102 || r.InstallerErrorCode == 1618);
    }

    /// <summary>
    /// "Close the app and try again" errors. 1603 (MSI) and small exit codes are how PowerToys and Bitwarden
    /// report it, so a failure of an app that is running counts as well; the caller checks that part.
    /// </summary>
    static bool IsInUse(int hr, uint exit) => (uint)hr is 0x8A150101 or 0x8A150066 or 0x8A15010B or 0x80073D02
        || exit is 1603 or 32 or (> 0 and <= 5);

    static string Explain(InstallResultStatus s, int hr, uint exit) => (uint)hr switch
    {
        0x8A15002B => "the installer changed type; needs an uninstall and reinstall by hand",
        0x8A150011 => "installer hash does not match (publisher re-released it); try again tomorrow",
        0x80073D02 or 0x8A150101 or 0x8A150066 => "the app is in use",
        0x8A150102 => "another installer is running",
        0x8A15010C or 0x8A150109 => "needs a restart first",
        _ => exit != 0 ? $"installer exit code {exit}" : $"{s} 0x{hr:X8}",
    };

    static string Hex(Exception? e) => e == null ? "" : $"0x{e.HResult:X8}";

    /// <summary>Which IDs are pinned with "winget pin add". The COM API does not expose pins.</summary>
    public static async Task<Predicate<string>> PinsAsync()
    {
        string file = Paths.Pins, key = "";
        try
        {
            // Starting winget for this takes over 2 seconds, so its answer is kept for as long as its database of pins stays the same.
            var db = new DirectoryInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Packages\Microsoft.DesktopAppInstaller_8wekyb3d8bbwe\LocalState"));
            if (db.Exists) key = string.Join(" ", db.GetFiles("pinning.db*").OrderBy(f => f.Name).Select(f => $"{f.Name}:{f.Length}:{f.LastWriteTimeUtc.Ticks}"));
            try { if (key != "" && File.Exists(file) && JsonSerializer.Deserialize<Pins>(File.ReadAllText(file)) is { Ids: not null } kept && kept.Key == key) return Match(kept.Ids); } catch (Exception e) { Log.Write($"pins.json: {e.Message}"); }
            var psi = new ProcessStartInfo(OwnUpdater.OnPath("winget.exe"), "pin list --disable-interactivity") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            string text = await p.StandardOutput.ReadToEndAsync();
            var ids = PinnedIds(text);
            await p.WaitForExitAsync();
            if (key != "" && p.ExitCode == 0) try { File.WriteAllText(file, JsonSerializer.Serialize(new Pins(key, ids))); } catch (IOException) { }
            return Match(ids);
        }
        catch (Exception e) { Log.Write($"pin list: {e.Message}"); return _ => false; }
        static Predicate<string> Match(HashSet<string> kept)
        {
            var words = new HashSet<string>(kept, StringComparer.OrdinalIgnoreCase);
            return i => words.Contains(i) || words.Any(w => w.Length > 6 && w.EndsWith('…') && i.StartsWith(w[..^1], StringComparison.OrdinalIgnoreCase));
        }
    }
    record Pins(string Key, HashSet<string>? Ids);

    /// <summary>
    /// The Id column of winget's table; a long id ends in "…". Not the other columns: a name cut off as "Microsoft…" would match every
    /// Microsoft app. Should winget ever print something else, every word counts: better one app skipped too many than a pinned one updated.
    /// </summary>
    internal static HashSet<string> PinnedIds(string text)
    {
        // Columns are lined up by width on the screen, where a Chinese or Japanese character takes two places.
        static int Width(char c) => c is >= '\u1100' and <= '\u115F' or >= '\u2E80' and <= '\uA4CF' or >= '\uAC00' and <= '\uD7A3' or >= '\uF900' and <= '\uFAFF' or >= '\uFE30' and <= '\uFE6F' or >= '\uFF00' and <= '\uFF60' or >= '\uFFE0' and <= '\uFFE6' ? 2 : 1;
        var lines = text.Split('\n').Select(l => l.TrimEnd()).Select(l => l[(l.LastIndexOf('\r') + 1)..]).ToList(); var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int line = lines.FindIndex(l => l.Length > 10 && l.All(c => c == '-'));
        var heads = line < 1 ? [] : System.Text.RegularExpressions.Regex.Matches(lines[line - 1], @"\S+").ToList(); int id = heads.FindIndex(h => h.Value.Equals("Id", StringComparison.OrdinalIgnoreCase));
        if (id >= 0)
        {
            int At(int head) => head < heads.Count ? lines[line - 1][..heads[head].Index].Sum(Width) : int.MaxValue; int from = At(id), to = At(id + 1);
            foreach (var l in lines.Skip(line + 1).Where(l => l != "")) { int x = 0; ids.Add(string.Concat(l.Where(c => { int at = x; x += Width(c); return at >= from && at < to; })).Trim()); }
            if (ids.Count > 0 && ids.All(i => i != "" && !i.Contains(' '))) return ids;
        }
        return text.Split((char[])[' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
