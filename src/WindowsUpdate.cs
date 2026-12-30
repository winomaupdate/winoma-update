using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WinomaUpdate;

/// <summary>Windows Update through its COM API, with live progress. Needs admin to download and install.</summary>
sealed class WindowsUpdate
{
    // The API insists on callback objects; the numbers come from polling the job.
    [ComImport, Guid("8C3F1CDD-6173-4591-AEBD-A56A53CA77C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDownloadProgressChangedCallback { void Invoke([MarshalAs(UnmanagedType.IUnknown)] object job, [MarshalAs(UnmanagedType.IUnknown)] object args); }
    [ComImport, Guid("77254866-9F5B-4C8E-B9E2-C77A8530D64B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDownloadCompletedCallback { void Invoke([MarshalAs(UnmanagedType.IUnknown)] object job, [MarshalAs(UnmanagedType.IUnknown)] object args); }
    [ComImport, Guid("E01402D5-F8DA-43BA-A012-38894BD048F1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IInstallationProgressChangedCallback { void Invoke([MarshalAs(UnmanagedType.IUnknown)] object job, [MarshalAs(UnmanagedType.IUnknown)] object args); }
    [ComImport, Guid("45F4F6F3-D602-4F98-9A8A-3EFA152AD2D3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IInstallationCompletedCallback { void Invoke([MarshalAs(UnmanagedType.IUnknown)] object job, [MarshalAs(UnmanagedType.IUnknown)] object args); }
    [ComImport, Guid("88AEE058-D4B0-4725-A2F1-814A67AE964C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISearchCompletedCallback { void Invoke([MarshalAs(UnmanagedType.IUnknown)] object job, [MarshalAs(UnmanagedType.IUnknown)] object args); }
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class Callback : ISearchCompletedCallback, IDownloadProgressChangedCallback, IDownloadCompletedCallback, IInstallationProgressChangedCallback, IInstallationCompletedCallback
    {
        void ISearchCompletedCallback.Invoke(object job, object args) { }
        void IDownloadProgressChangedCallback.Invoke(object job, object args) { }
        void IDownloadCompletedCallback.Invoke(object job, object args) { }
        void IInstallationProgressChangedCallback.Invoke(object job, object args) { }
        void IInstallationCompletedCallback.Invoke(object job, object args) { }
    }

    readonly dynamic _session;
    readonly List<dynamic> _pick = [];
    bool _force;    // self-test only: run the real download and install again on an update that is already there

    public WindowsUpdate() { _session = New("Microsoft.Update.Session"); _session.ClientApplicationID = "winoma-update"; }
    static dynamic New(string progId) => Activator.CreateInstance(Type.GetTypeFromProgID(progId, true)!)!;

    /// <summary>
    /// Whether any search of Windows itself found something after this time (event 26; the Store's catalogue does not count). The event of
    /// the search in question comes up to six seconds late. When the log cannot be read the answer is yes: then look properly.
    /// </summary>
    public static bool FoundSince(DateTime search)
    {
        try
        {
            string from = search.AddSeconds(10).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            using var rd = new System.Diagnostics.Eventing.Reader.EventLogReader(new System.Diagnostics.Eventing.Reader.EventLogQuery("Microsoft-Windows-WindowsUpdateClient/Operational",
                System.Diagnostics.Eventing.Reader.PathType.LogName, $"*[System[EventID=26 and TimeCreated[@SystemTime>='{from}']]]"));
            while (rd.ReadEvent() is { } e)
                using (e)
                    if (e.Properties.Count < 2 || $"{e.Properties[0].Value}" != "0" && !$"{e.Properties[1].Value}".Contains("855e8a7c", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        catch (Exception e) { Log.Write($"update log: {e.Message}"); return true; }
    }

    /// <summary>The update catalogues Windows itself searches on this PC, by id.</summary>
    public static Dictionary<string, string> Catalogues()
    {
        var d = new Dictionary<string, string>();
        try { foreach (dynamic s in New("Microsoft.Update.ServiceManager").Services) if ((bool)s.OffersWindowsUpdates) d[Guid.Parse((string)s.ServiceID).ToString()] = Name((string)s.ServiceID); } catch (Exception e) { Log.Write($"catalogues: {e.Message}"); }
        return d;
        // Windows' own names for the others are internal ones, such as "DCat Flighting Prod".
        static string Name(string id) => id.StartsWith("7971f918", StringComparison.OrdinalIgnoreCase) ? "Microsoft Update" : id.StartsWith("9482f4b4", StringComparison.OrdinalIgnoreCase) ? "Windows Update" : "Microsoft's other update catalogue";
    }

    /// <param name="stop">Ends the search in Windows too, which would otherwise carry on with it for a minute or two.</param>
    public List<WuUpdate> Scan(bool drivers, bool optional, string? reinstall, bool online, Action<Prog>? report = null, string intro = "No result from Windows yet", CancellationToken stop = default)
    {
        bool selfTest = reinstall != null; _force = selfTest; _pick.Clear();
        dynamic searcher = _session.CreateUpdateSearcher();
        searcher.Online = online;       // offline: what the last search brought in, without asking Microsoft (6 s instead of 35 to 200)
        dynamic found;
        stop.ThrowIfCancellationRequested();
        var began = DateTime.Now;
        try
        {
            using (new SearchWatch(intro, online ? Catalogues() : [], report ?? (_ => { })))     // the offline one can take 40 s too, on a busy PC
            {
                dynamic job = searcher.BeginSearch(selfTest ? "IsInstalled=1 and Type='Software'" : "IsInstalled=0 and IsHidden=0", new Callback(), null);
                for (bool asked = false; !(bool)job.IsCompleted; Thread.Sleep(100))
                    if (stop.IsCancellationRequested && !asked) { asked = true; Log.Write("search: asked Windows to stop"); job.RequestAbort(); }
                if (stop.IsCancellationRequested) throw new OperationCanceledException("the search was stopped");
                found = searcher.EndSearch(job);
            }
        }
        // Also for one that failed: a server that does not answer is a likely reason.
        finally { if (online && !stop.IsCancellationRequested && DateTime.Now is var ended && (ended - began).TotalSeconds >= SearchTrace.SlowSeconds) SearchTrace.Report(began, ended); }
        // 2 = fine, 3 = with errors in one of the catalogues: what was found still counts.
        if ((int)found.ResultCode is not (2 or 3)) throw new Exception($"the search failed (result {(int)found.ResultCode})");
        if ((int)found.ResultCode == 3) Log.Write("Windows finished the search with errors");
        var list = new List<WuUpdate>();
        for (int i = 0; i < found.Updates.Count; i++)
        {
            dynamic u = found.Updates.Item(i);
            string title = u.Title;
            if (selfTest && (list.Count > 0 || !title.Contains(reinstall!, StringComparison.OrdinalIgnoreCase))) continue;
            bool driver = (int)u.Type == 2;
            string why = selfTest ? "" : WhyLeft((bool)u.InstallationBehavior.CanRequestUserInput, driver, (bool)u.BrowseOnly, (bool)u.BrowseOnly && NewWindows(u), drivers, optional);
            list.Add(new((string)u.Identity.UpdateID, title, driver ? "driver" : "update", Math.Round((double)(decimal)u.MaxDownloadSize / 1048576, 1), why != "", why));
            if (why == "") _pick.Add(u);
        }
        return list;
    }

    /// <summary>Why an update is only listed, or "" when it is installed. "Optional" is what Windows calls BrowseOnly.</summary>
    public static string WhyLeft(bool asks, bool driver, bool isOptional, bool newWindows, bool drivers, bool optional) =>
        asks ? "asks questions, install it in Settings"
        : driver && !drivers ? "driver, left alone"
        : isOptional && newWindows ? "new Windows version, install it in Settings"      // a decision of its own, not an update to slip in
        : isOptional && !optional ? "optional, left alone" : "";

    static bool NewWindows(dynamic u)
    {
        for (int i = 0; i < u.Categories.Count; i++) if (((string)u.Categories.Item(i).CategoryID).Equals("3689bdc8-b205-4af4-8d4a-a63924c5e9d5", StringComparison.OrdinalIgnoreCase)) return true;     // "Upgrades"
        return false;
    }

    /// <summary>Which of these updates are not installed as far as this PC knows. Asks nobody, takes a second or two.</summary>
    public static List<string> NotInstalled(List<string> ids)
    {
        dynamic s = ((dynamic)New("Microsoft.Update.Session")).CreateUpdateSearcher(); s.Online = false;
        return ids.Where(id =>
        {
            if (!Guid.TryParse(id, out var g)) return true;
            dynamic r = s.Search($"UpdateID='{g}'");
            return r.Updates.Count == 0 || !(bool)r.Updates.Item(0).IsInstalled;
        }).ToList();
    }

    dynamic Collection(Func<dynamic, bool> want)
    {
        dynamic c = New("Microsoft.Update.UpdateColl");
        foreach (var u in _pick) if (want(u)) { if (!(bool)u.EulaAccepted) u.AcceptEula(); c.Add(u); }
        return c;
    }

    public void Download(Action<Prog> report)
    {
        dynamic todo = Collection(u => _force || !(bool)u.IsDownloaded);
        if (todo.Count == 0) return;
        dynamic d = _session.CreateUpdateDownloader();
        d.Updates = todo;
        if (_force) d.IsForced = true;
        try { d.Priority = 4; } catch { d.Priority = 3; }   // extra high: foreground, no background throttling
        dynamic job = d.BeginDownload(new Callback(), new Callback(), null);
        Poll(job, report, "downloading", todo, true);
        dynamic r = d.EndDownload(job);
        for (int i = 0; i < todo.Count; i++)
        {
            dynamic x = r.GetUpdateResult(i);
            if ((int)x.ResultCode is not (2 or 3)) Log.Write($"WU download failed 0x{(int)x.HResult:X8} {todo.Item(i).Title}");
        }
    }

    /// <summary>Virus signatures for Defender: small, no restart, and in nobody's way, so they do not wait for other installs.</summary>
    public static bool IsSignature(string title) => title.Contains("Security Intelligence Update");

    /// <param name="signatures">Install only the Defender signatures, or only everything else.</param>
    public List<WuResult> Install(bool signatures, Action<Prog> report)
    {
        var results = new List<WuResult>();
        bool Mine(dynamic u) => IsSignature((string)u.Title) == signatures;
        dynamic todo = Collection(u => Mine(u) && (_force || (bool)u.IsDownloaded));
        foreach (var u in _pick) if (Mine(u) && !_force && !(bool)u.IsDownloaded) results.Add(new(u.Identity.UpdateID, u.Title, false, false, "download failed"));
        for (int attempt = 1; todo.Count > 0; attempt++)
        {
            dynamic ins = _session.CreateUpdateInstaller();
            for (int waited = 0; (bool)ins.IsBusy && waited < 600; waited += 2) { report(new("waiting for another Windows installation")); Thread.Sleep(2000); }
            ins.Updates = todo;
            if (_force) ins.IsForced = true;
            dynamic job = ins.BeginInstall(new Callback(), new Callback(), null);
            Poll(job, report, attempt == 1 ? "installing" : "installing (second try)", todo, false);
            dynamic r = ins.EndInstall(job);
            dynamic again = New("Microsoft.Update.UpdateColl");
            for (int i = 0; i < todo.Count; i++)
            {
                dynamic u = todo.Item(i), x = r.GetUpdateResult(i);
                int code = (int)x.ResultCode, hr = (int)x.HResult;
                Log.Write($"WU install attempt {attempt}: result={code} hr=0x{hr:X8} reboot={(bool)x.RebootRequired} {u.Title}");
                // One retry: transient servicing errors (such as 0x800f0989) often succeed on a second attempt.
                if (code is not (2 or 3) && attempt == 1) again.Add(u);
                else results.Add(new(u.Identity.UpdateID, u.Title, code is 2 or 3, (bool)x.RebootRequired, code is 2 or 3 ? "" : $"0x{hr:X8}"));
            }
            todo = again;
        }
        return results;
    }

    static void Poll(dynamic job, Action<Prog> report, string phase, dynamic updates, bool download)
    {
        int last = -1; var moved = Stopwatch.StartNew();
        while (!(bool)job.IsCompleted)
        {
            dynamic p = job.GetProgress();
            int pct = (int)p.PercentComplete, idx = (int)p.CurrentUpdateIndex, cur = (int)p.CurrentUpdatePercentComplete;
            int key = pct * 1_000_000 + idx * 1000 + cur;
            if (key != last) { last = key; moved.Restart(); Log.Write($"WU {phase} {pct}%, update {idx + 1} of {updates.Count} at {cur}%"); }
            var items = new List<WuItem>();
            for (int i = 0; i < updates.Count; i++)
            {
                int code = 0; try { code = (int)p.GetUpdateResult(i).ResultCode; } catch { }   // 0 not started, 1 in progress, 2 and 3 done
                items.Add(new((string)updates.Item(i).Title, code is 2 or 3 ? "done" : code is 4 or 5 ? "failed" : i == idx ? $"{cur}%" : "waiting"));
            }
            string? detail = moved.Elapsed.TotalMinutes >= 2 ? $"Windows has reported the same percentage for {(int)moved.Elapsed.TotalMinutes} min" : null;
            long done = 0, total = 0;
            if (download) { done = (long)(decimal)p.TotalBytesDownloaded; total = (long)(decimal)p.TotalBytesToDownload; }
            report(new(phase, pct, done, total, detail, null, items));
            Thread.Sleep(300);
        }
    }

    public static bool RebootPending() => (bool)New("Microsoft.Update.SystemInfo").RebootRequired;
}
