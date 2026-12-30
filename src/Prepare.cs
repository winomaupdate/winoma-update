using System.Runtime.InteropServices;
using System.Text.Json;
using Windows.Networking.Connectivity;

namespace WinomaUpdate;

record PreparedApp(string Id, string Version, string File);
record PreparedState
{
    public DateTime Searched { get; init; }             // when Microsoft was last asked, local time
    public DateTime SearchStarted { get; init; }        // of the background search that is running or ran last
    public List<string> WuIds { get; init; } = [];
    public int Pending { get; init; } = -1;             // Windows updates still to install, Defender's included; -1 = not known
    public List<WuUpdate> Listed { get; init; } = [];   // the ones that are only listed
    public string RulesUsed { get; init; } = "";        // the choices "to install" and "only listed" were made with
    public List<PreparedApp> Apps { get; init; } = [];
    public bool Fresh => DateTime.Now - Searched < TimeSpan.FromHours(6) && Searched <= DateTime.Now;
}

/// <summary>What was found and downloaded before the window was opened.</summary>
static class Prepared
{
    static readonly Mutex Gate = AsUser.SharedMutex(false, @"Local\winoma-update-prepared", out _);
    /// <summary>One at a time across processes: the background search and a window both read and write this file, and a clash would lose a result.</summary>
    static T Alone<T>(Func<T> f)
    {
        bool mine = false;
        try { try { mine = Gate.WaitOne(5000); } catch (AbandonedMutexException) { mine = true; } return f(); }
        finally { if (mine) Gate.ReleaseMutex(); }
    }
    public static PreparedState Load() => Alone(() => { try { return JsonSerializer.Deserialize<PreparedState>(File.ReadAllText(Paths.Prepared)) ?? new(); } catch { return new(); } });
    static void Change(Func<PreparedState, PreparedState> f)
    {
        Alone(() => { try { Directory.CreateDirectory(Paths.Cache); File.WriteAllText(Paths.Prepared, JsonSerializer.Serialize(f(Load()))); } catch (Exception e) { Log.Write($"prepared.json: {e.Message}"); } return true; });
    }
    /// <summary>Without Defender signatures: Windows installs or replaces those by itself several times a day, which says nothing about the rest.</summary>
    public static void SaveSearch(List<WuUpdate> found, HostRule rules, DateTime? searchedAt = null)
    {
        var l = found.Where(u => !WindowsUpdate.IsSignature(u.Title)).Select(u => u.Id).ToList(); Change(s => s with { Searched = searchedAt ?? DateTime.Now, WuIds = l, Pending = found.Count(u => !u.Left), Listed = found.Where(u => u.Left).ToList(), RulesUsed = Used(rules) });
    }
    public static void SearchStarts() => Change(s => s with { SearchStarted = DateTime.Now });
    static string Used(HostRule r) => $"drivers={r.Drivers} optional={r.Optional}";
    /// <summary>
    /// True when the last search left nothing to install and Windows has found nothing since. Then there is no need to have Windows go
    /// through this PC again, which takes 5 to 40 seconds and finds the same.
    /// </summary>
    public static bool NothingNew(PreparedState s, HostRule rules) => s.Fresh && s.Pending == 0 && s.RulesUsed == Used(rules) && !WindowsUpdate.FoundSince(s.Searched);
    /// <summary>After an install: nothing is left only when all of it worked and no restart is due.</summary>
    public static void Installed(bool all) => Change(s => s with { Pending = all ? 0 : -1 });
    public static void SaveApps(List<PreparedApp> apps) => Change(s => s with { Apps = apps });
    public static void Forget(IEnumerable<string> ids) { var l = ids.ToList(); Change(s => s with { WuIds = s.WuIds.Except(l).ToList() }); }
    public static void ForgetApps(IEnumerable<string> ids)
    {
        var set = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gone = new List<string>();
        Change(s =>
        {
            gone.AddRange(s.Apps.Where(a => set.Contains(a.Id)).Select(a => a.File));
            return s with { Apps = s.Apps.Where(a => !set.Contains(a.Id)).ToList() };
        });
        foreach (var f in gone) DeleteFile(f);
    }
    public static void DeleteFile(string path)
    {
        try
        {
            string root = Path.Combine(Path.GetTempPath(), "WinGet") + "\\";
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return;
            if (File.Exists(path)) File.Delete(path);
            if (Path.GetDirectoryName(path) is { } dir && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch { }
    }
}

/// <summary>
/// The slow waiting, done ahead of time by a scheduled task every 4 hours, at sign-in and after sleep: ask Microsoft (35 to 200 s) and winget what is new, and
/// download the app installers. No window, no admin rights, nothing is installed. Downloads only on mains power and an unmetered network.
/// </summary>
static class Prepare
{
    [StructLayout(LayoutKind.Sequential)] struct POWER { public byte Ac, Flag, Percent, Saver; public int Life, Full; }
    [DllImport("kernel32")] static extern bool GetSystemPowerStatus(out POWER p);

    const string StopEvent = @"Local\winoma-update-prepare-stop", SearchEvent = @"Local\winoma-update-prepare-search";
    /// <summary>True while the search part runs. Its result is saved before this turns false.</summary>
    public static bool Searching { get { bool on = EventWaitHandle.TryOpenExisting(SearchEvent, out var e); e?.Dispose(); return on; } }
    /// <summary>
    /// Waits for the background search. Windows runs one search at a time, so a second one would only queue behind it. Runs in the admin
    /// half when there is one: only that sees how much processor Windows Update and Defender use.
    /// </summary>
    public static void WaitForSearch(DateTime since, Action<Prog> report, CancellationToken stop)
    {
        using var w = new SearchWatch("The background search is already running", WindowsUpdate.Catalogues(), report, since);
        while (Searching && !stop.IsCancellationRequested) Thread.Sleep(200);
    }

    /// <summary>A normal run does its own downloads. A search under way may finish.</summary>
    public static void StopDownloads() { if (EventWaitHandle.TryOpenExisting(StopEvent, out var e)) using (e) e.Set(); }

    public static async Task<int> RunAsync(Rules rules)
    {
        using var one = AsUser.SharedMutex(true, @"Local\winoma-update-prepare", out bool first);
        if (!first || Mutex.TryOpenExisting(@"Local\winoma-update", out _)) return 0;     // already preparing, or a run is open
        // Also started at every sign-in and wake. With the 4 hour rhythm, 90 minutes keeps the result under the 6 hours it is good for.
        if (Prepared.Load() is { Pending: >= 0, Searched: var at } && at <= DateTime.Now && DateTime.Now - at < TimeSpan.FromMinutes(90)) return 0;
        Log.Open("-prepare");
        using var stop = AsUser.SharedEvent(StopEvent); using var cts = new CancellationTokenSource();
        var wait = ThreadPool.RegisterWaitForSingleObject(stop, (_, _) => { Log.Write("a normal run took over the downloads"); cts.Cancel(); }, null, -1, true);
        // On battery it still searches: about 6 seconds of processor time every 4 hours. Battery saver is a clear "not now".
        bool power = GetSystemPowerStatus(out var pw);
        if (power && pw.Saver != 0) { Log.Write("battery saver is on"); return 0; }
        System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.BelowNormal;
        Winget.PreferDirectDownloads();
        Prepared.SearchStarts(); var searching = AsUser.SharedEvent(SearchEvent);
        var windows = Task.Run(() =>
        {
            try { var found = new WindowsUpdate().Scan(rules.Host.Drivers, rules.Host.Optional, null, true); Prepared.SaveSearch(found, rules.Host); Log.Write($"Windows: {found.Count(u => !u.Left)} to install"); }
            catch (Exception e) { Log.Write($"Windows search: {e.Message}"); }
            finally { searching.Dispose(); }
        });
        try
        {
            var apps = (await Winget.ScanAsync(true)).Where(a => rules.For(a.Id).Skip == null).ToList();
            Log.Write($"apps: {string.Join(", ", apps.Select(a => $"{a.Id} {a.To}"))}");
            var prev = Prepared.Load().Apps;
            var have = prev.Where(p => File.Exists(p.File) && apps.Any(a => a.Id == p.Id && a.To == p.Version)).ToList();
            foreach (var stale in prev.Where(p => have.All(h => !h.File.Equals(p.File, StringComparison.OrdinalIgnoreCase)))) Prepared.DeleteFile(stale.File);
            bool mains = !power || pw.Ac != 0;
            bool free = NetworkInformation.GetInternetConnectionProfile()?.GetConnectionCost()?.NetworkCostType == NetworkCostType.Unrestricted;
            if (!mains || !free) Log.Write($"no downloads: {(mains ? "metered network" : "on battery")}");
            else foreach (var a in apps.Where(a => a.CanPreload && have.All(p => p.Id != a.Id)).TakeWhile(_ => !cts.IsCancellationRequested))
                try { have.Add(new(a.Id, a.To, await Winget.DownloadAsync(a, _ => { }, cts.Token))); Log.Write($"downloaded {a.Id}"); } catch (Exception e) { Log.Write($"{a.Id}: {e.Message}"); }
            Prepared.SaveApps(have);
        }
        catch (Exception e) { Log.Write($"apps: {e.Message}"); }
        await windows; wait.Unregister(null);
        return 0;
    }
}
