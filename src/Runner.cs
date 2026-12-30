using System.Collections.Concurrent;
using System.Diagnostics;

namespace WinomaUpdate;

enum Stage { Waiting, Downloading, Ready, Installing, Done, Failed, Skipped, Scheduled }

/// <summary>One line on the screen: a Windows update, an app, or a check.</summary>
sealed class Row(string name, string version, string step)
{
    public AppUpdate? App { get; init; }
    public string Name => name; public string Version => version; public string StepKey => step;
    public Stage Stage; public Prog Prog = new(""); public string Note = "", Detail = ""; public Stopwatch Clock = new();
    public int Key; public bool Force;      // in use: the number key that updates it now anyway, and whether it was pressed
    public bool Stopped;                    // Esc came first: nothing was decided about this one
    public List<Apps.Running> Old = [];     // updated underneath, still running the old version, and Ctrl+X can restart it
    public DateTime NotBefore;              // an open app is given a moment's notice before it is asked to close
    public bool Finished => Stage is Stage.Done or Stage.Failed or Stage.Skipped or Stage.Scheduled;
}

/// <summary>Rows are added by the workers while the screen draws them, so every change replaces the array and readers keep their own.</summary>
sealed class RowList : IEnumerable<Row>
{
    volatile Row[] _rows = []; readonly Lock _gate = new();
    public int Count => _rows.Length;
    public void Add(Row r) { lock (_gate) _rows = [.. _rows, r]; }
    public void Clear() { lock (_gate) _rows = []; }
    public void Replace(string step, Row r) { lock (_gate) _rows = _rows.Any(x => x.StepKey == step) ? [.. _rows.Select(x => x.StepKey == step ? r : x)] : [.. _rows, r]; }
    public IEnumerator<Row> GetEnumerator() => ((IEnumerable<Row>)_rows).GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

record Options(bool DryRun, bool Yes, bool NoWindows, bool NoApps, string? WuSelfTest, List<string> Only, bool Now, bool Fresh);

/// <summary>The whole run. The screen only reads the public state here.</summary>
sealed class Runner(Options opt, Rules rules)
{
    public readonly RowList Windows = new(), Apps = new(), Tools = new(), Checks = new();
    public readonly ConcurrentQueue<string> Lines = new();      // the same story as plain text, for the log and piped output
    public readonly Stopwatch Total = Stopwatch.StartNew(); public readonly Steps Steps = new();
    public bool WindowsKnown, AppsKnown;    // the search ran to its end; without it "up to date" would be a guess
    public bool SearchingWindows, SearchingApps, Reboot, Finished, Restarting, RestartFailed;
    CancellationTokenSource _stop = new();
    public bool Stopping { get => _stop.IsCancellationRequested; set { if (value) _stop.Cancel(); } }
    readonly SemaphoreSlim _msi = new(1);       // Windows runs one MSI at a time, whichever lane it comes from
    public Prog? WuProg; public DateTime? FromEarlierSearch; public string? Problem;
    public readonly Stopwatch WuItem = new(), WindowsSearch = new(); readonly HashSet<string> _wuTimed = [];
    readonly ConcurrentBag<Task> _post = []; Worker.Client? _admin; Task<Worker.Client?> _adminTask = Task.FromResult<Worker.Client?>(null); List<WuUpdate> _wu = []; volatile bool _wuReady; Task _signatures = Task.CompletedTask; bool _changed; int _keys;

    void Say(string s) { Lines.Enqueue(s); Log.Write(s); }
    public static string Secs(Stopwatch w) => Secs(w.Elapsed.TotalSeconds);
    public static string Secs(double s) => s < 60 ? $"{s:0}s" : $"{(int)(s / 60)}m {(int)s % 60:00}s";

    public void PrepareInitialDraw() { SearchingWindows = !opt.NoWindows; SearchingApps = !opt.NoApps; }

    public async Task RunAsync()
    {
        try
        {
            Steps.Load();
            if (!opt.DryRun) { Winget.PreferDirectDownloads(); await Later.TakeOverAsync(); }
            foreach (var old in Directory.Exists(Paths.Cache) ? Directory.GetFiles(Paths.Cache, "reopen-*.lnk") : []) try { File.Delete(old); } catch { }
            var prepared = opt.Fresh || opt.WuSelfTest != null ? new() : Prepared.Load();

            if (!opt.DryRun) Prepare.StopDownloads();

            // Ask for admin at once, so the one prompt comes while you are still looking.
            // Not when nothing needs it: neither Windows Update, as far as is known, nor (further down) any app.
            bool nothing = !opt.NoWindows && opt.WuSelfTest == null && !opt.Fresh && !Prepare.Searching && Prepared.NothingNew(prepared, rules.Host);
            _adminTask = opt.DryRun || opt.NoWindows || nothing ? Task.FromResult<Worker.Client?>(null) : Worker.Client.StartAsync();
            if (nothing) ShowEarlier(prepared);
            var windows = opt.NoWindows || nothing ? Task.CompletedTask : WindowsAsync(_adminTask, prepared, !opt.Fresh);
            var tools = opt.NoApps ? Task.CompletedTask : ToolsAsync();
            if (!opt.NoApps) await ScanAppsAsync();
            if (opt.DryRun) { await Task.WhenAll(windows, tools); return; }
            if ((opt.NoWindows || nothing) && Apps.Any(r => !r.Finished && NeedsAdminHalf(r.App!))) _adminTask = Worker.Client.StartAsync();

            var queue = Apps.Where(r => !r.Finished).OrderBy(r => r.App!.Rule.Order).ToList();
            var slots = new SemaphoreSlim(4);
            var downloads = queue.Select(r => DownloadAsync(r, slots, prepared)).ToList();

            // Two installs side by side: one system-wide (Windows Update, then system apps), one per-user.
            // Defender signatures go in next to them. Terminal and T3 (order 90 and up) wait until all of it is finished.
            await Task.WhenAll(LaneAsync(true, queue, _adminTask, windows), LaneAsync(false, queue, _adminTask, windows)); await _signatures;
            foreach (var r in queue.Where(r => r.App!.Rule.Order >= 90))
            {
                while (!Stopping && r.Stage is Stage.Waiting or Stage.Downloading || DateTime.UtcNow < r.NotBefore && !Stopping) await Task.Delay(100);
                if (!Stopping && !r.Finished) await InstallAsync(r);
            }
            foreach (var r in queue.Where(r => !r.Finished)) { r.Stopped = true; Finish(r, Stage.Skipped, "stopped"); }
            foreach (var r in Windows.Where(r => !r.Finished)) { r.Stopped = true; r.Stage = Stage.Skipped; r.Note = "stopped"; }
            await Task.WhenAll(downloads); await tools;
            await FinishUpAsync();
            await ForcedAsync();
            Reschedule();
        }
        catch (Exception e) { Problem = e.Message; Log.Write(e.ToString()); Lines.Enqueue(e.Message); }
        finally { SearchingWindows = SearchingApps = false; Total.Stop(); Finished = true; }
    }

    async Task LaneAsync(bool system, List<Row> queue, Task<Worker.Client?> adminTask, Task windows)
    {
        if (system)
        {
            _admin = await adminTask;
            if (_admin == null) foreach (var r in queue.Where(r => r.App!.WantsAdmin)) Finish(r, Stage.Skipped, "needs admin rights");
        }
        while (!Stopping)
        {
            foreach (var r in queue.Where(r => r.App!.WantsAdmin == system && r.App.Rule.Order < 90 && r.Force && r.Stage == Stage.Scheduled)) r.Stage = Stage.Ready;
            if (system && _wuReady) { _wuReady = false; await InstallWindowsAsync(_admin!, false); continue; }
            var left = queue.Where(r => r.App!.WantsAdmin == system && r.App.Rule.Order < 90 && !r.Finished).ToList();
            if (left.FirstOrDefault(r => r.Stage == Stage.Ready && (r.Force || DateTime.UtcNow >= r.NotBefore)) is { } next) await InstallAsync(next);
            else if (left.Count == 0 && (!system || windows.IsCompleted && !_wuReady)) return;
            else await Task.Delay(100);
        }
        // Stopped: do not sit out a search that can take a minute. It notices by itself and changes nothing any more.
    }

    static bool NeedsAdminHalf(AppUpdate a) => a.WantsAdmin || (a.CloseFirst && WinomaUpdate.Apps.HasElevated(a));
    async Task<Worker.Client?> AdminAsync() => _admin ??= await _adminTask;

    // ------------------------------------------------------------------ after the installs, or a key pressed
    async Task ForcedAsync()
    {
        while (!Stopping && Apps.FirstOrDefault(r => r.Force && r.Stage == Stage.Scheduled) is { } r)
        {
            if (NeedsAdminHalf(r.App!) && await AdminAsync() == null)
            {
                _adminTask = Worker.Client.StartAsync();
                if (await AdminAsync() == null && r.App!.WantsAdmin) { r.Force = false; Finish(r, Stage.Skipped, "needs admin rights"); continue; }
            }
            await InstallAsync(r); await FinishUpAsync();
        }
        foreach (var r in Apps.Where(r => r.Force && !r.Finished)) { r.Force = false; Finish(r, Stage.Scheduled, "stopped"); }
    }

    public bool HasForced => Apps.Any(r => r.Force && r.Stage == Stage.Scheduled);

    /// <summary>The run is over and a number key was pressed.</summary>
    public async Task ApplyNowAsync() => await AgainAsync(async () => { foreach (var r in Apps.Where(r => r.Force && r.Stage == Stage.Scheduled)) Plan(r); PlanChecks(); await ForcedAsync(); });

    /// <summary>The run used an earlier search and F was pressed: ask Microsoft now.</summary>
    public async Task SearchAgainAsync() => await AgainAsync(async () =>
    {
        Windows.Clear(); SearchingWindows = true; WindowsKnown = false;
        if (_admin == null) _adminTask = Worker.Client.StartAsync();       // the first run may have done without
        var search = WindowsAsync(_adminTask, new());
        await LaneAsync(true, [], _adminTask, search); await _signatures;
        await FinishUpAsync();
    });

    async Task AgainAsync(Func<Task> work)
    {
        Finished = false; Problem = null; _stop = new(); Total.Start(); Steps.Restart(); Checks.Clear();
        _wuReady = SearchingWindows = false; WuProg = null;       // left over when Esc ended the last run in the middle of Windows Update
        try { await Later.TakeOverAsync(); await work(); Reschedule(); }
        catch (Exception e) { Problem = e.Message; Log.Write(e.ToString()); }
        finally { Total.Stop(); Finished = true; }
    }

    /// <summary>Apps that were updated while open and need a restart to switch over.</summary>
    public List<Row> Outdated => Apps.Where(r => r.Old.Count > 0).ToList();

    /// <summary>The run is over and Ctrl+X was pressed. An app that stays open stays on the list, for another try.</summary>
    public async Task RestartAppsAsync()
    {
        Finished = false; Restarting = true;
        var results = await Task.WhenAll(Outdated.Select(async r =>
        {
            try { var (left, lost) = await WinomaUpdate.Apps.RestartAsync(r.App!, r.Old); return (Row: r, Left: left, Note: left.Count > 0 ? DidNotClose : lost ? NotReopened : "restarted"); }
            catch (Exception e) { Log.Write($"restart {r.App!.Id}: {e}"); return (Row: r, Left: WinomaUpdate.Apps.StillOpen(r.Old), Note: NotReopened); }
        }));
        RestartFailed = results.Any(x => x.Note != "restarted");
        Finished = true; Restarting = false;        // before the list gets shorter: the headline names what is on it
        foreach (var (r, left, note) in results) { r.Old = left; r.Note = note; Say($"{(note == "restarted" ? "√" : "!")} {r.Name}  {note}"); }
    }
    public const string NeedsRestart = "app needs a restart", DidNotClose = "did not close", NotReopened = "start it yourself";

    /// <summary>Apps something is working in, which a number key can still update now.</summary>
    public List<Row> InUse => Apps.Where(r => r is { Key: > 0, Force: false, Stage: Stage.Waiting or Stage.Downloading or Stage.Ready or Stage.Scheduled }).ToList();
    public bool Press(int key)
    {
        if (InUse.FirstOrDefault(r => r.Key == key) is not { } r) return false;
        r.Force = true; Say($"> {r.Name}: will quit, update and reopen now"); return true;
    }
    void NeedsKey(Row r) { if (r.Key == 0 && _keys < 9) r.Key = ++_keys; }
    public bool HasAdmin => _admin != null;
    public void CloseAdmin() => _admin?.Dispose();
    /// <summary>Where the per-user apps of this run live.</summary>
    public IEnumerable<string> UserFolders => Apps.Where(r => r.App is { NeedsAdmin: false }).SelectMany(r => r.App!.Folders);

    /// <summary>What has to wait for its app to close: found in this run, plus earlier entries this run did not settle (stopped, --only).</summary>
    public List<string> StillScheduled(List<string> earlier)
    {
        var settled = Apps.Where(r => r.App != null && r.Finished && !r.Stopped).Select(r => r.App!.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Apps.Where(r => r.Stage == Stage.Scheduled).Select(r => r.App!.Id).Concat(earlier.Where(i => !settled.Contains(i))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    void Reschedule()
    {
        try { Later.Schedule(StillScheduled(Later.Load())); } catch (Exception e) { Problem = "Could not schedule the waiting updates: " + e.Message; Log.Write(e.ToString()); }
    }

    /// <summary>As soon as there is something to install, the checks afterwards count too. Otherwise the bar stands still at the end.</summary>
    void PlanChecks() => Steps.Plan(Steps.Finish, 10, "tidy");

    /// <summary>Close what the updates opened and re-read the versions, only when something changed.</summary>
    async Task FinishUpAsync()
    {
        if (!_changed && _post.IsEmpty) return;
        var r = new Row("Tidy up and confirm versions", "", Steps.Finish) { Stage = Stage.Installing, Detail = "closing what the updates opened, checking the new versions" };
        Checks.Replace(Steps.Finish, r); Steps.Begin(Steps.Finish, 10, "tidy"); r.Clock.Start();
        try
        {
            await Task.WhenAll(Task.WhenAll(_post.ToArray()), VerifyAsync());
            if (_admin != null) { await _admin.CallAsync<bool>("services"); Reboot |= await _admin.CallAsync<bool>("wuReboot"); }
            // Closed by hand meanwhile: nothing left to restart.
            foreach (var x in Outdated) if ((x.Old = WinomaUpdate.Apps.StillOpen(x.Old)).Count == 0 && x.Note == NeedsRestart) x.Note = "";
            r.Stage = Stage.Done;
        }
        catch (Exception e) { Log.Write($"{r.Name}: {e}"); r.Stage = Stage.Failed; r.Note = e.Message; Say($"× {r.Name}  {e.Message}"); }
        r.Clock.Stop(); Steps.End(Steps.Finish);
        _changed = false; _post.Clear();
    }

    // ------------------------------------------------------------------ Windows Update
    /// <summary>Searches, downloads and installs Defender signatures. The system lane installs the rest.</summary>
    async Task WindowsAsync(Task<Worker.Client?> adminTask, PreparedState prepared, bool reuse = false)
    {
        SearchingWindows = true; WindowsKnown = false; WindowsSearch.Restart(); var stop = _stop.Token;
        // Esc leaves a search or download running. Once a key has started another run, the old one must not touch the screen or the results.
        bool Current() => stop == _stop.Token;
        try
        {
            bool early = prepared.Fresh;
            Steps.Begin(early ? Steps.WuCached : Steps.WuScan, early ? 8 : 60, "scan");
            void Show(Prog p) { if (Current() && SearchingWindows) WuProg = p; }
            if (!adminTask.IsCompleted) Show(new("Waiting for you to allow admin rights"));
            var admin = await adminTask; WuProg = null;
            if (stop.IsCancellationRequested) return;
            using var esc = stop.Register(() => { if (admin != null) _ = admin.CallAsync<bool>("wuAbort"); });
            bool joined = !early && opt.WuSelfTest == null && Prepare.Searching;
            if (joined || !early && opt.WuSelfTest == null && reuse)
            {
                // It is asking Microsoft right now, so its result is good for --fresh and F as well. One that ended while the admin half was
                // starting is good too, unless a new search was asked for.
                var since = Prepared.Load().SearchStarted;
                if (!joined) { }
                else if (admin != null) await admin.CallAsync<bool>("wuWait", since, Show, stop); else await Task.Run(() => Prepare.WaitForSearch(since, Show, stop));
                if (!Current() || stop.IsCancellationRequested) return;
                prepared = Prepared.Load(); early = prepared.Fresh && (reuse || prepared.Searched >= since);      // older: that search failed
                if (early) { Steps.End(Steps.WuScan, false); Steps.Begin(Steps.WuCached, 8, "scan"); }
            }
            async Task<List<WuUpdate>> Search(bool online)
            {
                var arg = new Worker.ScanArg(rules.Host.Drivers, rules.Host.Optional, opt.WuSelfTest, online, online ? "No result from Windows yet" : $"Evaluating the results of the {prepared.Searched:HH:mm} search on this PC");
                return admin != null ? await admin.CallAsync<List<WuUpdate>>("wuScan", arg, Show, stop) : await Task.Run(() => new WindowsUpdate().Scan(arg.Drivers, arg.Optional, null, online, Show, arg.Intro, stop));
            }
            var found = await Search(!early);
            if (early && prepared.WuIds.Except(found.Select(u => u.Id)).ToList() is { Count: > 0 } gone
                && (admin != null ? await admin.CallAsync<List<string>>("wuUnknown", gone) : await Task.Run(() => WindowsUpdate.NotInstalled(gone))).Count > 0)
            {
                // The earlier search knew of something that is neither offered now nor installed meanwhile: do not trust it.
                Log.Write("earlier search result is incomplete, searching again"); early = false;
                if (!Current()) return;
                WuProg = null; Steps.End(Steps.WuCached, false); Steps.Begin(Steps.WuScan, 60, "scan"); found = await Search(true);
            }
            if (opt.WuSelfTest == null) Prepared.SaveSearch(found, rules.Host, early ? prepared.Searched : null);
            if (!Current()) return;
            _wu = found; FromEarlierSearch = early ? prepared.Searched : null;
            if (stop.IsCancellationRequested) return;
            WindowsKnown = true; WuProg = null;
            Steps.End(early ? Steps.WuCached : Steps.WuScan);
            foreach (var u in _wu)
            {
                var (name, version) = Names.Windows(u.Title);
                Windows.Add(new Row(name, version, "") { Stage = u.Left ? Stage.Skipped : admin == null && !opt.DryRun ? Stage.Skipped : Stage.Waiting, Note = u.Left ? u.Why : admin == null ? "needs admin rights" : "", Detail = u.Title });
                Say($"  Windows: {u.Title}{(u.Left ? $"  ({u.Why})" : "")}");
            }
            if (_wu.All(u => u.Left)) Say("√ Windows is up to date");
            var go = _wu.Where(u => !u.Left).ToList();
            if (go.Count == 0 || admin == null || opt.DryRun) return;
            PlanChecks(); Steps.Begin(Steps.WuDownload, 15, "system");
            foreach (var g in go.GroupBy(u => WindowsUpdate.IsSignature(u.Title)))
                Steps.PlanExactly(g.Key ? Steps.WuSignatures : Steps.WuInstall, g.Sum(u => Steps.WuExpected(u.Title)), g.Sum(u => Steps.WuSlowest(u.Title)), g.Key ? "tools" : "system");
            SearchingWindows = false;
            foreach (var r in Windows.Where(r => r.Stage == Stage.Waiting)) r.Stage = Stage.Downloading;
            await admin.CallAsync<bool>("wuDownload", null, p => { if (!Current()) return; WuProg = p; if (Steps[Steps.WuDownload] is { } s) s.Real = p.Percent; Apply(p, Stage.Downloading); });
            if (stop.IsCancellationRequested) return;       // Esc: a later run must not find this one's download ready to install
            Steps.End(Steps.WuDownload);
            foreach (var r in Windows.Where(r => r.Stage == Stage.Downloading)) { r.Stage = Stage.Ready; r.Prog = new(""); }
            if (go.Any(u => WindowsUpdate.IsSignature(u.Title))) await (_signatures = InstallWindowsAsync(admin, true));
            if (stop.IsCancellationRequested) return;
            _wuReady = go.Any(u => !WindowsUpdate.IsSignature(u.Title));     // after the signatures: Windows runs one install of its own at a time
        }
        catch (Exception e) when (stop.IsCancellationRequested) { Log.Write($"Windows Update: {e.Message}"); }
        catch (Exception e) { Say($"× Windows Update: {e.Message}"); Windows.Add(new Row("Windows Update", "", "") { Stage = Stage.Failed, Note = e.Message }); }
        finally { if (Current()) { SearchingWindows = false; WindowsSearch.Stop(); WuProg = null; foreach (var k in new[] { Steps.WuScan, Steps.WuCached, Steps.WuDownload }) Steps.End(k, false); } }
    }

    void ShowEarlier(PreparedState s)
    {
        SearchingWindows = false; WindowsKnown = true; FromEarlierSearch = s.Searched; Steps.Begin(Steps.WuCached, 1, "scan"); Steps.End(Steps.WuCached, false);
        foreach (var u in s.Listed)
        {
            var (name, version) = Names.Windows(u.Title);
            Windows.Add(new Row(name, version, "") { Stage = Stage.Skipped, Note = u.Why, Detail = u.Title }); Say($"  Windows: {u.Title}  ({u.Why})");
        }
        Say($"√ Windows is up to date, as of {s.Searched:HH:mm}");
    }

    void Apply(Prog p, Stage active)
    {
        foreach (var i in p.Items ?? [])
        {
            if (Windows.FirstOrDefault(r => r.Detail == i.Title) is not { } r || r.Finished) continue;
            double pct = double.TryParse(i.State.TrimEnd('%'), out var v) && i.State.EndsWith('%') ? v : -1;
            r.Prog = p with { Percent = i.State == "done" ? 100 : pct, Items = null };
            if (active != Stage.Installing) continue;
            if (pct >= 0 && r.Stage != Stage.Installing) { r.Stage = Stage.Installing; r.Clock.Restart(); WuItem.Restart(); }
            if (i.State is "done" or "failed" && _wuTimed.Add(i.Title))
            {
                r.Clock.Stop(); r.Stage = i.State == "done" ? Stage.Done : Stage.Ready;    // a failed one gets its second try
                if (i.State == "done") Steps.Remember(Steps.WuKey(i.Title), Math.Max(r.Clock.Elapsed.TotalSeconds, WuItem.Elapsed.TotalSeconds));
            }
        }
    }

    async Task InstallWindowsAsync(Worker.Client admin, bool signatures)
    {
        string key = signatures ? Steps.WuSignatures : Steps.WuInstall; var step = Steps.Begin(key, 60, "system"); _wuTimed.Clear();
        var mine = _wu.Where(u => !u.Left && WindowsUpdate.IsSignature(u.Title) == signatures).ToList();
        bool msi = mine.Any(u => System.Text.RegularExpressions.Regex.IsMatch(u.Title, @"\.NET \d|Visual Studio|Office|SQL Server"));
        if (msi) try { await _msi.WaitAsync(_stop.Token); } catch (OperationCanceledException) { Steps.End(key, false); return; }
        try
        {
            var results = await admin.CallAsync<List<WuResult>>("wuInstall", signatures, p => { WuProg = p; step.Real = p.Percent; Apply(p, Stage.Installing); });
            foreach (var x in results)
            {
                if (Windows.FirstOrDefault(r => r.Detail == x.Title) is { } r)
                {
                    r.Clock.Stop(); r.Stage = x.Ok ? Stage.Done : Stage.Failed; r.Note = x.Ok ? x.Reboot ? "finishes at restart" : "" : x.Error;
                    if (x.Ok && _wuTimed.Add(x.Title)) Steps.Remember(Steps.WuKey(x.Title), r.Clock.Elapsed.TotalSeconds);
                }
                Say(x.Ok ? $"√ {x.Title}{(x.Reboot ? "  finishes at restart" : "")}" : $"× {x.Title}  {x.Error}");
                Reboot |= x.Reboot; _changed |= x.Ok;
            }
            Prepared.Forget(mine.Select(u => u.Id)); Prepared.Installed(results.All(x => x.Ok && !x.Reboot) && Windows.All(r => r.Stage is Stage.Done or Stage.Skipped));
        }
        catch (Exception e)
        {
            Say($"× Windows Update: {e.Message}");
            foreach (var r in Windows.Where(r => !r.Finished && mine.Any(u => u.Title == r.Detail))) { r.Stage = Stage.Failed; r.Note = e.Message; }
        }
        finally { if (msi) _msi.Release(); WuProg = null; Steps.End(key, false); }
    }

    // ------------------------------------------------------------------ apps
    void Plan(Row r) => Steps.Plan(r.App!.Id, r.App.Source == Office.Source ? 600 : 30, r.App.Rule.Order >= 90 ? "last" : r.App.WantsAdmin ? "system" : "user");

    async Task ScanAppsAsync()
    {
        SearchingApps = true; Steps.Begin(Steps.AppScan, 5, "scan");
        try
        {
            var pins = Winget.PinsAsync();
            var show = rules.Packages.Where(p => p.Value.Show).Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var current = new ConcurrentBag<(string Id, string Name, string Version)>();
            var found = await Winget.ScanAsync(true, show, current);
            if (opt.Only.Count > 0) found = found.Where(a => Wanted(a.Id, a.Name)).ToList();
            var pinned = found.Count == 0 ? _ => false : await pins;
            string ownDir = AppContext.BaseDirectory.TrimEnd('\\');
            foreach (var a in found.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
            {
                a.Rule = rules.For(a.Id);
                var r = new Row(Names.App(a.Name), Names.Versions(a.From, a.To), a.Id) { App = a };
                bool isSelf = a.Id.Equals("WinomaUpdate.WinomaUpdate", StringComparison.OrdinalIgnoreCase) || a.Folders.Any(f => f.Equals(ownDir, StringComparison.OrdinalIgnoreCase));
                string? why = pinned(a.Id) ? "pinned in winget" : isSelf ? "close Winoma Update to upgrade itself" : a.Rule.Skip ?? (a.From.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ? "installed version unknown" : null);
                if (why != null) { r.Stage = Stage.Skipped; r.Note = why; }
                else
                {
                    Plan(r); PlanChecks();
                    if (WinomaUpdate.Apps.BusyReason(a) is { } busy) { r.Note = busy; NeedsKey(r); r.Force = opt.Now; }
                    else if (a.CloseFirst && WinomaUpdate.Apps.Snapshot(a).Count > 0 && !opt.Yes && !opt.Now) r.NotBefore = DateTime.UtcNow.AddSeconds(10);
                }
                Apps.Add(r);
                Say($"  {r.Name}  {a.From} → {a.To}{(why != null ? $"  skipped: {why}" : r.Note != "" ? $"  {r.Note}: updates when closed" : "")}");
            }
            foreach (var c in current.Where(c => Wanted(c.Id, c.Name)).OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
            {
                Apps.Add(new Row(Names.App(c.Name), c.Version, c.Id) { Stage = Stage.Skipped, Note = UpToDate }); Say($"√ {Names.App(c.Name)} {c.Version} is up to date");
            }
            if (Office.Problem is { } p && Wanted(Office.Id, "Microsoft 365")) { Apps.Add(new Row("Microsoft 365", "", Office.Id) { Stage = Stage.Skipped, Note = "could not be checked" }); Say($"- Microsoft 365 could not be checked: {p}"); }
            else if (Apps.All(r => r.Finished)) Say("√ Winget packages are up to date");
        }
        catch (Exception e) { Say($"× winget: {e.Message}"); Apps.Add(new Row("winget", "", "") { Stage = Stage.Failed, Note = e.Message }); }
        finally { SearchingApps = false; AppsKnown = true; Steps.End(Steps.AppScan); }
    }

    /// <summary>
    /// Command-line tools with an updater of their own, side by side. It alone knows what is new, so it is simply run; the version tells
    /// whether anything changed. One that is not installed is not mentioned and nothing is started for it.
    /// </summary>
    internal Task ToolsAsync() => Task.WhenAll(rules.Tools.Where(t => File.Exists(t.Value.Exe) && Wanted(t.Key)).Select(t => ToolAsync(t.Key, t.Value)).ToList());

    async Task ToolAsync(string name, ToolRule t)
    {
        string key = "#tool:" + name, from = ""; var r = new Row(name, "", key) { Stage = Stage.Installing, Detail = "looking for a new version" };
        void Show(string version, Stage s, string note = "") => Tools.Replace(key, r = new Row(name, version, key) { Clock = r.Clock, Stage = s, Note = note, Detail = r.Detail });
        void Fail(string why) { r.Clock.Stop(); Steps.End(key, false); Show(from, Stage.Failed, why); Say($"× {name}  {why}"); }
        if (!opt.DryRun) { Tools.Add(r); r.Clock.Start(); Steps.Begin(key, 10, "tools"); }
        try
        {
            from = await OwnUpdater.VersionAsync(t);
            if (opt.DryRun) { Say($"  {name} {from}: {t.Skip ?? "its own updater looks for a new version, not in a dry run"}"); return; }
            if (t.Skip != null || Stopping) { r.Clock.Stop(); Steps.End(key, false); Show(from, Stage.Skipped, t.Skip ?? "stopped"); return; }
            if (from == "") { Fail("does not answer when asked for its version"); return; }
            Show(from, Stage.Installing);
            if (await OwnUpdater.LatestAsync(t) == from) { r.Clock.Stop(); Steps.End(key); Show(from, Stage.Skipped, UpToDate); Say($"√ {name} {from} is up to date"); return; }
            var was = new FileInfo(t.Exe); var (size, time) = (was.Length, was.LastWriteTimeUtc);
            var (code, last) = await OwnUpdater.RunAsync(OwnUpdater.Updater(t), t.Update ?? ["update"], TimeSpan.FromMinutes(15), l => { r.Detail = l; Log.Write($"{name}: {l}"); });
            if (code != 0) { Fail(last == "" ? $"its updater ended with code {code}" : last); return; }
            // The same program file is the same version. Not for a small one: a launcher can stay as it is while the program behind it changes.
            var file = new FileInfo(t.Exe); bool same = size > 10 << 20 && file.Exists && file.Length == size && file.LastWriteTimeUtc == time;
            string to = same ? from : await OwnUpdater.VersionAsync(t);
            if (to == "") { Fail("does not answer after its update"); return; }
            r.Clock.Stop(); Steps.End(key);
            if (to == from) { Show(from, Stage.Skipped, UpToDate); Say($"√ {name} {from} is up to date"); }
            else { Show(Names.Versions(from, to), Stage.Done); Say($"√ {name}  {from} → {to}  {Secs(r.Clock)}"); }
        }
        catch (Exception e) { Log.Write($"{name}: {e}"); Fail(e.Message); }
    }

    /// <summary>--only: part of a name or id is enough.</summary>
    bool Wanted(params string[] names) => opt.Only.Count == 0 || opt.Only.Any(o => names.Any(n => n.Contains(o, StringComparison.OrdinalIgnoreCase)));
    public bool AllApps => opt.Only.Count == 0;
    public const string UpToDate = "up to date";

    async Task DownloadAsync(Row r, SemaphoreSlim slots, PreparedState prepared)
    {
        var a = r.App!;
        if (!a.CanPreload) { r.Stage = Stage.Ready; return; }
        if ((opt.Fresh ? prepared : Prepared.Load()).Apps.Any(p => p.Id == a.Id && p.Version == a.To && File.Exists(p.File))) { Log.Write($"{a.Id}: downloaded earlier"); r.Stage = Stage.Ready; return; }
        await slots.WaitAsync();
        try
        {
            if (r.Finished || Stopping) return;
            r.Stage = Stage.Downloading; var w = Stopwatch.StartNew();
            await Winget.DownloadAsync(a, p => r.Prog = p, _stop.Token);
            Log.Write($"downloaded {a.Id} in {w.Elapsed.TotalSeconds:n1}s");
        }
        catch (Exception e) { Log.Write($"early download of {a.Id} failed, winget will fetch it itself: {e.Message}"); }
        finally { slots.Release(); if (!r.Finished) { r.Stage = Stage.Ready; r.Prog = new(""); } }
    }

    async Task InstallAsync(Row r)
    {
        var a = r.App!; r.Stage = Stage.Installing; r.Clock.Restart(); r.Prog = new("starting"); r.Note = "";
        Plan(r); Steps.Begin(a.Id, 30, "user");
        if (!r.Force && WinomaUpdate.Apps.BusyReason(a) is { } busy) { NeedsKey(r); Finish(r, Stage.Scheduled, busy); return; }
        // Before closing anything: the app should not stand closed while its installer waits for its turn.
        if (a.UsesMsi)
        {
            r.Prog = new("waiting for another installer");
            try { await _msi.WaitAsync(_stop.Token); } catch (OperationCanceledException) { r.Clock.Reset(); r.Stage = Stage.Ready; return; }     // Esc: it had not started
        }
        try { await InstallNowAsync(r); } finally { if (a.UsesMsi) _msi.Release(); }
    }

    async Task InstallNowAsync(Row r)
    {
        var a = r.App!; var before = Native.Processes(); var open = WinomaUpdate.Apps.Snapshot(a); var was = open.Select(o => WinomaUpdate.Apps.Build.Of(o.Root.Path)).ToList();
        string names = string.Join(", ", open.Select(o => o.Root.Name).Distinct());
        async Task<bool> Close()
        {
            bool elevated = WinomaUpdate.Apps.HasElevated(a);
            var admin = elevated ? await AdminAsync() : _admin;
            r.Prog = new($"asking {names} to close");
            if (await WinomaUpdate.Apps.CloseAsync(a, admin)) return true;
            _post.Add(WinomaUpdate.Apps.ReopenAsync(a, open, 2000));
            r.Force = false; NeedsKey(r); Finish(r, Stage.Scheduled, elevated && admin == null ? "running as administrator" : "it did not want to close");
            return false;
        }
        Outcome o;
        try
        {
            if (open.Count > 0 && a.CloseFirst && !await Close()) return;
            o = await UpgradeAsync(r);
            for (int i = 0; o.Blocked && i < 120 && !Stopping; i++) { r.Prog = new("waiting for another installer"); await Task.Delay(5000); o = await UpgradeAsync(r); }
            if (!o.Ok && o.InUse && a.CloseFirst && WinomaUpdate.Apps.Snapshot(a).Count > 0)
            {
                // Something of it came back while the installer ran (a watchdog, or a second installer that started it).
                Log.Write($"{a.Id} failed while open ({o.Error}); closing it and trying once more");
                if (!await Close()) return;
                o = await UpgradeAsync(r);
            }
        }
        catch (Exception e) { o = new(false, false, false, e.Message); }
        // Office run by another program has no window to close: it waits like an open app, it did not fail.
        if (!o.Ok && o.InUse && a.Source == Office.Source) { _post.Add(WinomaUpdate.Apps.ReopenAsync(a, open, 2000)); NeedsKey(r); Finish(r, Stage.Scheduled, o.Error); return; }
        Reboot |= o.Reboot; _changed |= o.Ok; Steps.End(a.Id, o.Ok);
        var old = o.Ok && a.Rule.KeepOpen ? WinomaUpdate.Apps.Outdated(a, open, was) : []; r.Old = WinomaUpdate.Apps.Restartable(old);
        Finish(r, o.Ok ? Stage.Done : Stage.Failed, o.Ok ? (old.Count > 0 ? NeedsRestart : o.Reboot ? "finishes at restart" : "") : o.Error);
        _post.Add(TidyAsync(r, before, open, DateTime.UtcNow));
    }

    async Task TidyAsync(Row r, List<Proc> before, List<Apps.Running> open, DateTime finished)
    {
        try
        {
            // Side by side: what was open before is never taken for something the update opened.
            var reopening = r.App!.Rule.SelfClosing ? Task.FromResult<List<string>>([]) : WinomaUpdate.Apps.ReopenAsync(r.App, open, 4000);
            var closing = r.App!.IsMsix || r.App.Source == Office.Source || r.App.InstallerType == "portable" || WinomaUpdate.Apps.OnlyConsole(Folders(r.App)) ? null      // nothing here can open a window
                : WinomaUpdate.Apps.CloseOpenedAsync(r.App, before, finished, _admin);
            var reopened = await reopening;
            if (reopened.Count > 0) { Say($"  reopened {string.Join(", ", reopened)}"); if (r.Note == "") r.Note = "reopened"; }
            var shut = closing == null ? [] : await closing;
            if (shut.Count > 0) Say($"  closed {string.Join(", ", shut)}, which the {r.Name} update had opened");
        }
        catch (Exception e) { Log.Write($"tidy {r.App!.Id}: {e}"); }
    }

    async Task<Outcome> UpgradeAsync(Row r)
    {
        var a = r.App!; var folders = Folders(a);
        if (a.Source == Office.Source) return await _admin!.CallAsync<Outcome>("office", a.To, p => r.Prog = p);
        var arg = new Worker.UpgradeArg(a.Id, a.Name, folders, a.Rule.Preserve, a.Rule.Services);
        if (a.NeedsAdmin) return await _admin!.CallAsync<Outcome>("upgrade", arg, p => r.Prog = p);
        // A per-user install, but the services in its rule are the admin half's to put back.
        if (a.Rule.Services.Count > 0) await _admin!.CallAsync<bool>("keepServices", a.Rule.Services);
        try { return await AsUser.HalfAsync() is { } normal ? await normal.CallAsync<Outcome>("userUpgrade", arg, p => r.Prog = p) : await Winget.UpgradeAsync(a.Id, a.Name, folders, a.Rule.Preserve, p => r.Prog = p); }
        finally { if (a.Rule.Services.Count > 0) await _admin!.CallAsync<bool>("services"); }
    }

    /// <summary>Where the app lives. Some packages do not register it; the folder then usually carries their name.</summary>
    static List<string> Folders(AppUpdate a)
    {
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), lp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return a.Folders.Concat(a.Rule.Watch).Concat(new[] { Path.Combine(pf, a.Name), Path.Combine(pf + " (x86)", a.Name), Path.Combine(lp, "Programs", a.Name) }.Where(f => !a.IsMsix && Directory.Exists(f))).ToList();
    }

    void Finish(Row r, Stage s, string note)
    {
        r.Stage = s; r.Note = note; r.Clock.Stop(); Steps.End(r.StepKey, false);
        Say(s switch
        {
            Stage.Done => $"√ {r.Name}  {r.App!.From} → {r.App.To}  {Secs(r.Clock)}{(note == "" ? "" : "  " + note)}",
            Stage.Failed => $"× {r.Name}  {note}",
            Stage.Scheduled => $"> {r.Name}  scheduled, updates when it is closed  ({note})",
            _ => $"- {r.Name}  {note}",
        });
    }

    /// <summary>winget's "success" is not proof (G HUB, EA app): read the versions again.</summary>
    async Task VerifyAsync()
    {
        var done = Apps.Where(r => r.Stage == Stage.Done).ToList();
        if (done.Count == 0) return;
        try
        {
            var pending = await Winget.StillPendingAsync(done.Select(r => r.App!).ToList());
            foreach (var r in done.Where(r => pending.Contains(r.App!.Id)))
            {
                bool waiting = r.App!.IsMsix || WinomaUpdate.Apps.Of(r.App).Count > 0;
                r.Note = waiting ? NeedsRestart : "winget said done, but the version is unchanged";
                if (!waiting) r.Stage = Stage.Failed;
                Say($"! {r.Name}  {r.Note}");
            }
            Log.Write($"verified {done.Count(r => !pending.Contains(r.App!.Id))}/{done.Count}");
            Prepared.ForgetApps(done.Where(r => !pending.Contains(r.App!.Id)).Select(r => r.App!.Id));
        }
        catch (Exception e) { Log.Write($"verify: {e.Message}"); }
    }

#if DEBUG
    /// <summary>Esc while an app waits for the other lane's MSI: it must not install when its turn comes.</summary>
    public async Task<string> StopWhileWaitingAsync()
    {
        await _msi.WaitAsync();
        var r = new Row("Test", "", "test") { App = new AppUpdate { Id = "test.none", Name = "none", From = "1", To = "2", Source = "winget", NextType = "Msi" }, Stage = Stage.Ready }; Apps.Add(r);
        var t = InstallAsync(r); await Task.Delay(300); string before = $"{r.Stage}, {r.Prog.Phase}";
        Stopping = true; await t; _msi.Release();
        return $"{before} -> {r.Stage}, slot free: {_msi.CurrentCount == 1}";
    }
#endif

    public int ExitCode => Problem != null || Windows.Concat(Apps).Concat(Tools).Concat(Checks).Any(r => r.Stage == Stage.Failed) ? 1 : Stopping ? Cli.StoppedEarly : 0;
}
