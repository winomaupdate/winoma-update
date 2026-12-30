using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinomaUpdate;

/// <summary>One part of the run. Knows how long it usually takes, so it can show movement when nothing else reports any.</summary>
sealed class Step(double expected, double slowest, string lane)
{
    public string Lane => lane;     // parts in the same lane follow each other, different lanes run side by side
    public readonly Stopwatch Clock = new();
    public bool Done; public double Real = -1;      // Real: a percentage somebody actually reported
    public double Expected => expected;
    /// <summary>Slower than any known run, not just than the usual one: the same update can be 5 s one day and 25 s the next.</summary>
    public bool Late => !Done && Clock.Elapsed.TotalSeconds > Math.Max(slowest * 1.25, slowest + 5);

    /// <summary>From elapsed time. Slows down after 80% of the expected time but never stops, so late is visible and not frozen.</summary>
    public static double Guess(double elapsed, double expected)
    {
        double x = elapsed / Math.Max(expected, 1);
        return x < 0.8 ? x : 0.8 + 0.19 * (1 - Math.Exp(-(x - 0.8) / 0.19));
    }
    public double Fraction => Done ? 1 : Math.Max(Guess(Clock.Elapsed.TotalSeconds, expected), Real / 100);
    public bool Guessed => !Done && Guess(Clock.Elapsed.TotalSeconds, expected) > Real / 100;
    /// <summary>Clearly past the usual time, this is one of the slow runs: count down to the slowest known one instead.</summary>
    public double Left => Done ? 0 : Clock.Elapsed.TotalSeconds is var t && t > expected * 1.25 && t < slowest ? slowest - t : (1 - Fraction) * expected;
}

/// <summary>All parts of the run together: the overall bar, and the times remembered for the next run.</summary>
sealed class Steps
{
    public const string AppScan = "#app-scan", WuScan = "#wu-scan", WuCached = "#wu-cached", WuDownload = "#wu-download", WuInstall = "#wu-install", WuSignatures = "#wu-signatures", Finish = "#finish";
    readonly ConcurrentDictionary<string, Step> _all = new(); Dictionary<string, List<double>> _times = []; double _shown;

    public void Load() { try { _times = JsonSerializer.Deserialize<Dictionary<string, List<double>>>(File.ReadAllText(Paths.Timings)) ?? []; } catch { } }
    double[] Times(string key) { lock (_times) return _times.TryGetValue(key, out var l) && l is { Count: > 0 } ? [.. l.Order()] : []; }
    /// <summary>The middle one of the last five times; null when it never ran here.</summary>
    public double? UsualTime(string key) => Times(key) is { Length: > 0 } t ? t[t.Length / 2] : null;
    double SlowestTime(string key, double usual) => Times(key).Append(usual).Max();
    public void Remember(string key, double seconds)
    {
        lock (_times) { _times[key] = [.. (_times.GetValueOrDefault(key) ?? []).TakeLast(4), Math.Round(Math.Max(seconds, 1), 1)]; try { File.WriteAllText(Paths.Timings, JsonSerializer.Serialize(_times)); } catch { } }
    }

    public Step? this[string key] => _all.GetValueOrDefault(key);
    public Step Plan(string key, double usual, string lane) => _all.GetOrAdd(key, k => new Step(UsualTime(k) ?? usual, SlowestTime(k, usual), lane));
    public Step PlanExactly(string key, double expected, double slowest, string lane) => _all[key] = new Step(expected, slowest, lane);
    public Step Begin(string key, double usual, string lane) { var s = Plan(key, usual, lane); s.Done = false; s.Clock.Restart(); return s; }
    public void End(string key, bool remember = true)
    {
        if (this[key] is not { } s) return;
        if (remember && !s.Done && s.Clock.IsRunning) Remember(key, s.Clock.Elapsed.TotalSeconds);
        s.Done = true; s.Clock.Stop();
    }
    public void Restart() { _all.Clear(); _shown = 0; _searching = true; }

    /// <summary>Percent of the whole run, seconds left, and whether a running part is overdue.</summary>
    public (double Percent, double Left, bool Late) Overall()
    {
        var parts = _all.Values.ToList();
        bool searching = parts.Any(s => s.Lane == "scan" && !s.Done);
        // Lanes run side by side, so of each stage only the longest lane costs time.
        double Lane(string lane, Func<Step, double> f) { var l = parts.Where(s => s.Lane == lane).Select(f).ToList(); return l.Count == 0 ? 0 : lane is "scan" or "tools" ? l.Max() : l.Sum(); }
        double Path(Func<Step, double> f) => Lane("scan", f) + Math.Max(Math.Max(Lane("system", f), Lane("user", f)), Lane("tools", f)) + Lane("last", f) + Lane("tidy", f);
        double all = Path(s => s.Expected), left = Path(s => s.Left), pct = all > 0 ? 100 * (1 - left / all) : 0;
        // Never backwards, except once: when the searches end and it turns out how much there is to do.
        if (searching != _searching) { _searching = searching; _shown = 0; }
        _shown = Math.Max(_shown, Math.Min(pct, 99));
        return (_shown, left, parts.Any(s => s.Late));
    }
    bool _searching = true;

    /// <summary>The same kind of Windows update, whatever its month and version: "Security Intelligence Update for ...".</summary>
    public static string WuKey(string title) => "#wu:" + Regex.Replace(Regex.Replace(title, @"\([^)]*\)|KB\d+|[\d.\-]+", " "), @"\s+", " ").Trim();
    static double WuDefault(string title) => title.Contains("Security Intelligence") ? 25 : title.Contains(".NET") ? 25 : Regex.IsMatch(title, @"^\d{4}-\d\d .*Update") ? 600 : 60;
    public double WuExpected(string title) => UsualTime(WuKey(title)) ?? WuDefault(title);
    public double WuSlowest(string title) => SlowestTime(WuKey(title), WuDefault(title));
}
