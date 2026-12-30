using System.Diagnostics.Eventing.Reader;
using System.Text;
using System.Text.RegularExpressions;

namespace WinomaUpdate;

/// <summary>
/// Where the time of a slow search went, from the trace Windows Update keeps of itself in C:\Windows\Logs\WindowsUpdate. Unlike SearchWatch,
/// which only sees that a connection is open, it has the start and end of every request to Microsoft. It is readable without admin rights and
/// on disk within half a second. Its lines are plain text without a published format: when they change, the log line goes, nothing else.
/// </summary>
static partial class SearchTrace
{
    public const int SlowSeconds = 30;

    [GeneratedRegex("<EventPayload>([0-9A-F]+)</EventPayload>")] private static partial Regex Payload();
    /// <summary>The id Windows gives a search and repeats on every line that belongs to it: "(cV: 46+VkqOW2U6umyfl.1.0)".</summary>
    [GeneratedRegex(@"\* START \*.*ClientId = winoma-update\b.*cV[:=\s]+([^.\s)]+)\.")] private static partial Regex Ours();
    [GeneratedRegex(@"\(CAgentProtocolTalker::.*operation # (\d+).*cV[:=\s]+([^.\s)]+)\.")] private static partial Regex Request();

    /// <summary>Logs how long Microsoft took to answer during the search between these times. Never throws.</summary>
    public static void Report(DateTime from, DateTime to)
    {
        try
        {
            var asked = Requests(from, to);
            if (asked.Any(r => r.End == null)) { Thread.Sleep(1000); asked = Requests(from, to); }     // its end may not be on disk yet
            if (asked.Count == 0) { Log.Write("slow search: Windows' own trace shows no requests to Microsoft"); return; }
            // One without an end was still waiting when the search was over. Requests can overlap: the same second counts once.
            double waited = 0, longest = 0; var until = from;
            foreach (var (start, end) in asked.Select(r => (r.Start, r.End ?? to)).OrderBy(r => r.Start))
            {
                longest = Math.Max(longest, (end - start).TotalSeconds);
                if (end > until) { waited += (end - (start > until ? start : until)).TotalSeconds; until = end; }
            }
            Log.Write($"slow search: Microsoft took {waited:0.0}s to answer {asked.Count} request{(asked.Count == 1 ? "" : "s")} (longest {longest:0.0}s), the rest took {(to - from).TotalSeconds - waited:0.0}s");
        }
        catch (Exception e) { Log.Write($"slow search: cannot read Windows' own trace: {e.Message}"); }
    }

    static List<(DateTime Start, DateTime? End)> Requests(DateTime from, DateTime to)
    {
        var ours = new HashSet<string>(); var open = new Dictionary<string, DateTime>(); var all = new List<(DateTime, DateTime?)>();
        // A new file begins with the service and every 500 KB, a search writes about 100 KB. By creation: the write time of an open file lags.
        foreach (var file in new DirectoryInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Logs\WindowsUpdate")).GetFiles("*.etl")
            .Where(f => f.CreationTime <= to).OrderByDescending(f => f.CreationTime).Take(3).Reverse())
        {
            using var rd = new EventLogReader(file.FullName, PathType.FilePath);
            while (rd.ReadEvent() is { } e)
                using (e)
                {
                    if (e.TimeCreated is not { } at || at < from || at > to || Payload().Match(e.ToXml()) is not { Success: true } p) continue;
                    string line = Encoding.Unicode.GetString(Convert.FromHexString(p.Groups[1].ValueSpan));
                    if (Ours().Match(line) is { Success: true } s) ours.Add(s.Groups[1].Value);
                    if (Request().Match(line) is not { Success: true } r || !ours.Contains(r.Groups[2].Value)) continue;
                    if (line.Contains(" started;")) open[r.Groups[1].Value] = at;
                    else if (line.Contains(" stopped;") && open.Remove(r.Groups[1].Value, out var start)) all.Add((start, at));
                }
        }
        all.AddRange(open.Values.Select(start => (start, (DateTime?)null)));
        return all;
    }
}
