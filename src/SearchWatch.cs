using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;

namespace WinomaUpdate;

/// <summary>
/// Windows Update reports nothing while it searches, and a search can take minutes. This shows only what can be measured from the
/// outside: whether its service is connected to Microsoft or working on this PC, which update catalogue Windows has finished (it writes
/// that to its public event log) and what the processor is busy with. It never guesses what a silence means.
/// The stages, by the names Microsoft uses for them ("How Windows Update works", and Windows' own trace of a search):
/// collecting = this PC's hardware, drivers and product versions, which go into the request; syncing = the exchange with the server;
/// evaluating = going through the rules of every update to see which apply here. Then the same for the next catalogue, where collecting
/// cannot be told from evaluating: both happen on this PC, without a connection.
/// </summary>
sealed class SearchWatch : IDisposable
{
    readonly Action<Prog> _report; readonly Timer _timer; readonly Lock _gate = new(); readonly Stopwatch _total = Stopwatch.StartNew();
    readonly string _intro, _since; readonly Dictionary<string, string> _catalogues;
    Dictionary<(int, long), long> _was = []; (long Idle, long All) _pc; long _tick; string _step = "", _load = ""; double _logged = -99; bool _over;
    readonly Timer? _net; readonly bool _joined; readonly List<(bool Microsoft, double From)> _trail = []; int _service;

    /// <param name="intro">What to say about a search that stays on this PC, or about the background search that is waited for.</param>
    /// <param name="catalogues">Which ones to report; none for a search that stays on this PC.</param>
    /// <param name="since">When the search began, if that was before now.</param>
    public SearchWatch(string intro, Dictionary<string, string> catalogues, Action<Prog> report, DateTime? since = null) { _since = (since is { Year: > 2000 } s ? s : DateTime.Now).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"); _intro = intro; _catalogues = catalogues; _report = report; _joined = since != null; _timer = new Timer(_ => Tick(), null, 0, 1500); if (catalogues.Count > 0) _net = new Timer(_ => Look(), null, 0, 200); }

    /// <summary>An exchange with Microsoft can be over within a second, so this looks more often than the rest.</summary>
    void Look()
    {
        if (!_gate.TryEnter()) return;
        try
        {
            if (_over || _service == 0) return;
            bool on = Native.Connected(_service);
            if (_trail.Count > 0 && _trail[^1].Microsoft == on) return;
            _trail.Add((on, _trail.Count == 0 ? 0 : _total.Elapsed.TotalSeconds)); Tell();
        }
        catch (Exception e) { Log.Write($"search watch: {e.Message}"); }
        finally { _gate.Exit(); }
    }

    string Stage() => _trail.Count == 0 ? "Starting the Windows Update service"
        : Name(_trail.Count - 1) switch { "Collecting" => "Collecting system details on this PC", "Syncing" => "Syncing with Microsoft's update servers", "Evaluating" => "Evaluating which updates apply to this PC", _ => "Processing on this PC" };

    /// <summary>One word per stage, the same on the screen and in the log. A search joined halfway may be at either of its local stages.</summary>
    string Name(int i) => _trail[i].Microsoft ? "Syncing" : i > 0 ? "Evaluating" : _joined ? "Processing" : "Collecting";

    /// <summary>Such as "Collecting 4s, Syncing 1s, Evaluating 2s": where the time went. For the log only.</summary>
    string Trail()
    {
        double now = _total.Elapsed.TotalSeconds;
        var all = _trail.Select((t, i) => $"{Name(i)} {Runner.Secs((i + 1 < _trail.Count ? _trail[i + 1].From : now) - t.From)}").ToList();
        return all.Count == 0 ? "" : "Stages: " + (all.Count > 7 ? "... → " : "") + string.Join(" → ", all.TakeLast(7));
    }

    void Tell()
    {
        string step = _net == null ? _intro : string.Join(". ", _found.Concat(_joined ? [_intro] : []).Append(Stage()));
        if (step != _step || _total.Elapsed.TotalSeconds - _logged >= 15) { _step = step; _logged = _total.Elapsed.TotalSeconds; Log.Write($"search {_logged:0.0}s: {step}. {_load}"); }
        _report(new(step, Detail: _load));
    }

    void Tick()
    {
        if (!_gate.TryEnter()) return;
        try
        {
            if (_over) return;
            Finished(); _load = Load(); Tell();
        }
        catch (Exception e) { Log.Write($"search watch: {e.Message}"); }
        finally { _gate.Exit(); }
    }

    /// <summary>Catalogues finished since the start: event 26, "Windows Update successfully found N updates", with the catalogue's id.</summary>
    void Finished()
    {
        if (_catalogues.Count == 0) return;
        var q = new EventLogQuery("Microsoft-Windows-WindowsUpdateClient/Operational", PathType.LogName, $"*[System[EventID=26 and TimeCreated[@SystemTime>='{_since}']]]");
        using var rd = new EventLogReader(q);
        while (rd.ReadEvent() is { } e)
            using (e)
                if (e.Properties.Count >= 2 && Guid.TryParse(e.Properties[1].Value?.ToString(), out var id) && _catalogues.Remove(id.ToString(), out var name)) _found.Add($"{name}: {e.Properties[0].Value} found");
    }
    readonly List<string> _found = [];

    /// <summary>
    /// A running Defender scan, from its own event log: 1000 = started, 1001, 1002 and 1005 = finished, stopped, failed. A full scan can
    /// take most of the processor for an hour, and searches of Windows Update run at background priority. Start and end are matched by the
    /// scan's id: one scan can start in the second another one ends. A scan from before the engine's own start ended with that engine.
    /// </summary>
    static string DefenderScan(long engineStarted)
    {
        try
        {
            using var rd = new EventLogReader(new EventLogQuery("Microsoft-Windows-Windows Defender/Operational", PathType.LogName, "*[System[(EventID=1000 or EventID=1001 or EventID=1002 or EventID=1005)]]") { ReverseDirection = true });
            var from = engineStarted > 0 ? DateTime.FromFileTime(engineStarted) : DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
            var ended = new HashSet<string>();
            for (int i = 0; i < 30 && rd.ReadEvent() is { } e; i++)
                using (e)
                {
                    if (e.TimeCreated is not { } at || at < from) return "";
                    string id = e.Properties.Count > 6 ? $"{e.Properties[2].Value}" : "";
                    if (e.Id != 1000) ended.Add(id);
                    else if (id != "" && !ended.Contains(id)) return $"Microsoft Defender {$"{e.Properties[6].Value}".ToLowerInvariant()} running since {at:HH:mm}";
                }
            return "";
        }
        catch (Exception e) when (e is EventLogException or UnauthorizedAccessException) { return ""; }
    }
    string _scan = ""; int _ticks;

    /// <summary>How busy the PC is and with what. Programs of other accounts are only visible to the admin half.</summary>
    string Load()
    {
        double secs = Stopwatch.GetElapsedTime(_tick).TotalSeconds; _tick = Stopwatch.GetTimestamp();
        var pc = Native.ProcessorTime(); var (idle, all) = (pc.Idle - _pc.Idle, pc.All - _pc.All); bool first = _pc.All == 0; _pc = pc;
        int service = _service = Native.ServicePid("wuauserv"); var now = new Dictionary<(int, long), long>(); var use = new Dictionary<string, double>(); long engine = 0;
        foreach (var p in Native.Processes())
        {
            if (p.Name == "MsMpEng") engine = p.Created;
            if (Native.Usage(p.Pid) is not { } u) continue;
            now[(p.Pid, p.Created)] = u.Cpu;
            if (!_was.TryGetValue((p.Pid, p.Created), out long before)) continue;
            string name = p.Pid == service || p.Name is "TiWorker" or "TrustedInstaller" ? "Windows Update" : p.Name == "MsMpEng" ? "Microsoft Defender" : p.Name;
            use[name] = use.GetValueOrDefault(name) + (u.Cpu - before) / 1e5 / secs / Environment.ProcessorCount;
        }
        _was = now;
        if (_ticks++ % 10 == 0) _scan = DefenderScan(engine);
        if (first || all <= 0) return _scan;
        string s = $"Processor {100.0 * (all - idle) / all:0}% busy";
        if (use.TryGetValue("Windows Update", out double wu)) s += $", Windows Update {wu:0.0}%";
        // Named only when it is big enough to matter: a search runs at background priority, so anything heavy goes first.
        if (use.Where(x => x.Key is not ("Windows Update" or "winoma-update")).OrderByDescending(x => x.Value).FirstOrDefault() is { Value: >= 15 } top) s += $", {top.Key} {top.Value:0}%";
        return _scan == "" ? s : $"{s}. {_scan}";
    }

    public void Dispose() { lock (_gate) { if (_over) return; _over = true; } _timer.Dispose(); _net?.Dispose(); Log.Write($"search ended after {_total.Elapsed.TotalSeconds:0.0}s. {Trail()}"); }
}
