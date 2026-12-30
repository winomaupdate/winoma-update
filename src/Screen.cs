using Spectre.Console;
using Spectre.Console.Rendering;

namespace WinomaUpdate;

/// <summary>
/// One fixed page: a headline, one bar, one line per item, updated in place. Nothing scrolls. Colour has one meaning each:
/// cyan = happening now, green = updated by this run, yellow = needs you, red = failed, grey = everything else, "nothing to do" included.
/// </summary>
static class Screen
{
    const int NameW = 36, VersionW = 34;
    static string E(string s) => Markup.Escape(s);
    static string Cut(string s, int n) => n <= 0 ? "" : s.Length <= n ? s : s[..(n - 1)] + "…";
    static string Cell(string s, int n) => E(Cut(s, n).PadRight(n));

    static string Bar(double pct, int width, string color = "cyan")
    {
        int n = (int)Math.Round(Math.Clamp(pct, 0, 100) / 100 * width);
        return $"[{color}]{new string('━', n)}[/][grey23]{new string('━', width - n)}[/]";
    }

    /// <summary>Text on the left, text on the right edge. Lengths are of the plain text.</summary>
    static string Spread(string left, string right, int width) => left + new string(' ', Math.Max(1, width - Markup.Remove(left).Length - Markup.Remove(right).Length)) + right;

    public static IRenderable Page(Runner r, int width, int height, bool pad = true, bool showFooter = true)
    {
        width = Math.Max(width, 40); int inner = width - 4;
        var head = Head(r, inner); var foot = showFooter ? Foot(r, inner) : []; var body = Body(r, inner, Math.Max(3, height - head.Count - foot.Count));
        if (pad) while (head.Count + body.Count + foot.Count < height) body.Add("");
        return new Rows(head.Concat(body).Concat(foot).Take(height).Select(l => (IRenderable)(l == "" ? new Text(" ") : new Markup("  " + l).Overflow(Overflow.Crop))));
    }

    static List<string> Head(Runner r, int w)
    {
        // A tool counts once its own updater has found something; until then there may be nothing to install.
        var all = r.Windows.Concat(r.Apps).Concat(r.Tools.Where(x => x.Stage is Stage.Done or Stage.Failed)).ToList();
        int planned = all.Count(x => x.Stage != Stage.Skipped), done = all.Count(x => x.Stage == Stage.Done), failed = all.Concat(r.Checks).Count(x => x.Stage == Stage.Failed), later = all.Count(x => x.Stage == Stage.Scheduled);
        string many(int n) => n == 1 ? "1 update" : $"{n} updates";
        string title, right; double pct;
        if (r.Finished)
        {
            title = r.Problem != null ? $"[bold red]Stopped: {E(Cut(r.Problem, 70))}[/]"
                : failed > 0 ? $"[bold yellow]{many(done)} installed, {failed} problem{(failed == 1 ? "" : "s")}[/]"
                : done > 0 ? $"[bold green]{many(done)} installed[/]{(later > 0 ? $", [yellow]{later} waiting for you[/]" : "")}"
                : later > 0 ? $"[bold yellow]{many(later)} waiting for you[/]" : r.Stopping ? "[bold]Stopped[/]" : "[bold]No updates needed[/]  [grey]everything was already up to date[/]";
            right = $"[grey]{Runner.Secs(r.Total)}[/]"; pct = 100;
            // What it was, by name: also when a long list below is folded up.
            string which = string.Join(", ", all.Where(x => x.Stage == Stage.Done).Select(x => x.Name));
            if (done > 0) title += $"  [grey]{E(Cut(which, Math.Max(0, w - Markup.Remove(title).Length - 12)))}[/]";
        }
        else if (r.Restarting) { title = $"[bold]Restarting {E(Cut(Restarts(r), Math.Max(10, w - 12)))}[/]"; right = ""; pct = 100; }
        else
        {
            var (p, left, late) = r.Steps.Overall(); pct = p;
            title = r.Stopping ? "[bold yellow]Stopping after the current install[/]"
                : planned == 0 && r.Checks.Count == 0 ? "[bold]Looking for updates[/]"
                // Order 90 and up (terminal, T3) waits until the search and everything else is over: nothing is being installed yet.
                : r.SearchingWindows && all.All(x => x.Finished || x.App?.Rule.Order >= 90 && x.Stage is Stage.Waiting or Stage.Downloading or Stage.Ready) ? $"[bold]Looking for Windows updates[/]{(done > 0 ? $"  [grey]{many(done)} installed so far[/]" : "")}"
                : all.All(x => x.Finished) && r.Tools.Any(x => !x.Finished) ? $"[bold]Checking non-winget packages[/]  [grey]{many(done)} installed so far[/]"
                : all.All(x => x.Finished) && r.Checks.Count > 0 ? "[bold]Finishing up[/]" : $"[bold]Installing {many(planned)}[/]  [grey]{done} done[/]";
            right = $"[bold]{pct:0}%[/]  [grey]{(late ? "taking longer than usual" : left < 5 ? "nearly done" : left < 90 ? $"about {Math.Ceiling(left / 5) * 5:0}s left" : $"about {Math.Round(left / 60):0} min left")}[/]";
        }
        string color = !r.Finished ? "cyan" : r.Problem != null || failed > 0 ? "yellow" : done > 0 ? "green" : later > 0 ? "yellow" : "grey50";       // green only when something was updated
        return ["", Spread(title, right, w), Bar(pct, w, color), ""];
    }

    static bool IsNonWinget(Row x) => x.App?.Source == Office.Source || x.StepKey == Office.Id;

    static List<string> Body(Runner r, int w, int room)
    {
        var sections = new List<(string Title, List<Row> Rows)>
        {
            ("Windows", r.Windows.ToList()),
            ("Winget packages", r.Apps.Where(x => !IsNonWinget(x)).ToList()),
            ("Non-winget packages", r.Apps.Where(IsNonWinget).Concat(r.Tools).ToList()),
            ("Checks", r.Checks.Where(x => x.Stage == Stage.Failed).ToList()),      // the headline says "Finishing up" meanwhile; passed is not news
        };
        List<string> Build(bool folded, int maxWaiting)
        {
            var o = new List<string>();
            foreach (var (title, rows) in sections)
            {
                bool searching = !r.Finished && (title == "Windows" ? r.SearchingWindows : title == "Winget packages" && r.SearchingApps);
                if (title is "Checks" or "Non-winget packages" && rows.Count == 0) continue;
                bool known = title == "Windows" ? r.WindowsKnown || r.Steps[Steps.WuScan] != null || r.Steps[Steps.WuCached] != null : r.AppsKnown || r.Steps[Steps.AppScan] != null;
                if (title != "Checks" && rows.Count == 0 && !searching && !known) continue;
                o.Add($"[grey]{title}[/]");
                if (searching && rows.Count == 0)
                {
                    double elapsed = title == "Windows" ? (r.WindowsSearch.Elapsed.TotalSeconds > 0 ? r.WindowsSearch.Elapsed.TotalSeconds : r.Steps[Steps.WuScan]?.Clock.Elapsed.TotalSeconds ?? r.Steps[Steps.WuCached]?.Clock.Elapsed.TotalSeconds ?? 0) : r.Steps[Steps.AppScan]?.Clock.Elapsed.TotalSeconds ?? 0;
                    string what = title == "Winget packages" ? "Checking winget packages" : "Checking Windows Update";
                    o.Add($"[grey]{Spin(elapsed)}[/] [grey]{Cell(what, NameW)}[/]  {new string(' ', VersionW)}  [grey]{Runner.Secs(elapsed)}[/]");
                    if (title == "Windows" && r.WuProg is { } p) foreach (var l in new[] { p.Phase, p.Detail }) if (!string.IsNullOrEmpty(l)) o.Add($"    [grey]{E(Cut(l, w - 6))}[/]");
                }
                else if (rows.Count == 0 && title == "Windows" && !r.WindowsKnown) o.Add($"[grey]-[/] [grey]{Cell("Not checked", NameW)}  stopped before the search was over[/]");
                else if (rows.Count == 0) o.Add($"[grey]√ {Cell("Already up to date", NameW)}  {(title == "Windows" && r.FromEarlierSearch is { } t ? $"as of {t:HH:mm}" : "")}[/]");
                int hiddenDone = 0, hiddenWaiting = 0, shownWaiting = 0;
                foreach (var x in rows)
                {
                    if (folded && x.Stage == Stage.Done && x.Note == "") { hiddenDone++; continue; }
                    if (x.Stage is Stage.Waiting or Stage.Ready && x.Key == 0 && ++shownWaiting > maxWaiting) { hiddenWaiting++; continue; }
                    o.AddRange(Item(r, x, w));
                }
                // Only packages that are always listed: say that the rest was looked at too.
                if (title == "Winget packages" && r.AllApps && !searching && rows.Count > 0 && rows.All(x => x.Note == Runner.UpToDate)) o.Add($"[grey]√ {Cell("All other winget packages", NameW)}  {Cell("", VersionW)}  already up to date[/]");
                if (hiddenDone > 0) o.Add($"[green]√ {hiddenDone} more updated[/]");
                if (hiddenWaiting > 0) o.Add($"[grey]·  {hiddenWaiting} more waiting[/]");
                o.Add("");
            }
            return o;
        }
        var full = Build(false, 99);
        if (full.Count > room) full = Build(true, 99);
        for (int n = 6; full.Count > room && n >= 0; n--) full = Build(true, n);
        return full.Take(room).ToList();
    }

    static char Spin(double seconds) => "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏"[(int)(Math.Max(0, seconds) * 8) % 10];
    static string Progress(double pct, double seconds) => $"{Bar(pct, 12)} {Math.Min(pct, 99),3:0}%  [grey]{Runner.Secs(seconds)}[/]";

    static IEnumerable<string> Item(Runner r, Row x, int w)
    {
        string Line(string icon, string nameColor, string state, string versionColor = "grey") => $"{icon} [{nameColor}]{Cell(x.Name, NameW)}[/]  [{versionColor}]{Cell(x.Version, VersionW)}[/]  {state}";
        string took = Runner.Secs(x.Clock), note = E(Cut(x.Note, w - NameW - VersionW - (x.Stage == Stage.Done ? 17 + took.Length : 14)));     // one line, or the page moves
        switch (x.Stage)
        {
            case Stage.Done: yield return Line("[green]√[/]", "bold white", $"[green]updated[/]  [grey]{took}[/]{(note == "" ? "" : $"  [{(x.Note is Runner.NeedsRestart or Runner.DidNotClose or Runner.NotReopened ? "yellow" : "grey")}]{note}[/]")}", "white"); break;
            case Stage.Failed:
                yield return Line("[red]×[/]", "red", "[red]failed[/]");
                yield return $"    [red]{E(Cut(x.Note, w - 6))}[/]";
                if (x.Detail.StartsWith("fix:")) yield return $"    [grey]{E(Cut(x.Detail, w - 6))}[/]";
                break;
            case Stage.Skipped when x.Note == Runner.UpToDate: yield return Line("[grey]√[/]", "grey", "[grey]already up to date[/]"); break;
            case Stage.Skipped: yield return Line("[grey]-[/]", "grey", $"[grey]{note}[/]"); break;
            case Stage.Scheduled: yield return Line("[yellow]○[/]", "white", $"[yellow]updates when closed[/]"); break;
            case Stage.Installing:
                double pct = Percent(r, x);
                yield return Line("[cyan]●[/]", "bold white", Progress(pct, x.Clock.Elapsed.TotalSeconds));
                yield return "    " + Activity(x, w - 6); break;
            case Stage.Downloading: yield return Line("[grey]↓[/]", "white", $"[grey]downloading{(x.Prog.Percent > 0 ? $" {x.Prog.Percent:0}%" : "")}[/]"); break;
            default:
                double notice = (x.NotBefore - DateTime.UtcNow).TotalSeconds;
                yield return Line("[grey]·[/]", "white", x.Key > 0 && !x.Force ? "[yellow]in use[/]" : notice > 0 ? $"[yellow]open, will close in {notice:0}s[/]" : "[grey]waiting[/]"); break;
        }
    }

    /// <summary>The installer's own figure, or the time-based one when that is further. See Steps.cs.</summary>
    static double Percent(Runner r, Row x)
    {
        if (x.App == null && x.StepKey == "") return Math.Max(x.Prog.Percent, 100 * Step.Guess(x.Clock.Elapsed.TotalSeconds, r.Steps.WuExpected(x.Detail)));
        double files = r.Steps.UsualTime(x.StepKey) == null && x.Prog.Act is { Files: > 0, FilesExpected: > 20 } a ? 97.0 * Math.Min(a.Files, a.FilesExpected) / a.FilesExpected : 0;
        return Math.Max(Math.Max(x.Prog.Percent, files), 100 * (r.Steps[x.StepKey]?.Fraction ?? 0));
    }

    /// <summary>One line under a running item: its latest step, and proof that it is working.</summary>
    static string Activity(Row x, int w)
    {
        var a = x.Prog.Act;
        string step = a?.Feed.LastOrDefault() ?? (x.App != null || x.StepKey == "" ? x.Prog.Phase : x.Detail);
        if (a is { Blocker: { } who, IdleSeconds: >= 15 })
            return $"[yellow]{E(Cut($"{(step == "" ? "waiting" : step)} — {who} is holding its files open ({a.IdleSeconds:0}s)", w))}[/]";
        if (a is { IdleSeconds: >= 20 })
            return step != ""
                ? $"[grey]{E(Cut($"{step} (working quietly for {a.IdleSeconds:0}s)", w))}[/]"
                : $"[yellow]{E(Cut($"waiting on installer ({a.IdleSeconds:0}s)", w))}[/]";
        var bits = new List<string>();
        if (a is { DiskRate: >= 0.1 }) bits.Add($"{a.DiskRate:0.#} MB/s"); else if (a is { Cpu: >= 0.5 }) bits.Add($"CPU {a.Cpu:0}%");
        if (a is { Files: > 0 }) bits.Add($"{a.Files} files"); else if (a is { WrittenMb: > 0 }) bits.Add($"{a.WrittenMb:0} MB");
        string tail = string.Join(", ", bits);
        return $"[grey]{E(Cut(step, w - tail.Length - 3))}{(tail == "" ? "" : "  " + tail)}[/]";
    }

    static string Restarts(Runner r) => string.Join(", ", r.Outdated.Select(x => x.Name));

    static List<string> Foot(Runner r, int w)
    {
        var o = new List<string>();
        if (r.Restarting) return o;
        string tag = $"[grey]Winoma Update {E(Ver.Short)}[/]", shortTag = $"[grey]v{E(Ver.Short)}[/]";
        string WithVer(string left) => left == "" ? Spread("", tag, w)
            : w - Markup.Remove(left).Length >= Markup.Remove(tag).Length + 4 ? Spread(left, tag, w)
            : w - Markup.Remove(left).Length >= Markup.Remove(shortTag).Length + 2 ? Spread(left, shortTag, w) : left;
        var busy = r.InUse;
        foreach (var x in busy.Take(3)) o.Add($"[yellow]{x.Key}[/]  close {E(x.Name)}, update it and open it again  [grey]({E(x.Note)})[/]");
        if (!r.Finished) { o.Add(WithVer(r.Stopping ? "" : "[grey]Esc  stop after the current install[/]")); return o; }
        if (r.Reboot) o.Add("[yellow]R[/]  restart Windows to finish");
        if (r.Outdated.Count > 0) o.Add($"[yellow]Ctrl+X[/]  restart {E(Cut(Restarts(r), Math.Max(10, w - 26)))} and close");
        string keys = "Esc  close      L  log";
        if (r.FromEarlierSearch is { } t) keys += $"      F  ask Microsoft again (last asked {t:HH:mm})";
        o.Add(WithVer($"[grey]{keys}[/]"));
        return o;
    }

    public static IEnumerable<string> Summary(Runner r, Options o)
    {
        if (o.DryRun) { yield return $"Winoma Update {Ver.Short} — Dry run: nothing was changed."; yield break; }
        var all = r.Windows.Concat(r.Apps).Concat(r.Tools).ToList();
        yield return $"Done: {all.Count(x => x.Stage == Stage.Done)} installed, {all.Concat(r.Checks).Count(x => x.Stage == Stage.Failed)} failed, {all.Count(x => x.Stage == Stage.Scheduled)} scheduled, in {Runner.Secs(r.Total)}{(r.Reboot ? ". Restart needed" : "")}";
        yield return $"Winoma Update {Ver.Short}  ·  Log: {Log.File}";
    }
}
