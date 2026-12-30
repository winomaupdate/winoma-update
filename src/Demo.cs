#if DEBUG
using System.Diagnostics;
namespace WinomaUpdate;

/// <summary>Screens with made-up data, to look at the layout without updating anything.</summary>
static class Demo
{
    /// <summary>The stop path, printed as text: no window, nothing installed.</summary>
    public static async Task StopTestAsync()
    {
        Runner New() => new(new Options(false, true, false, false, null, [], false, false), new Rules());
        Console.WriteLine("waiting for MSI, then Esc: " + await New().StopWhileWaitingAsync());
        Row App(string id, Stage s, bool stopped = false) => new(id, "", id) { App = new AppUpdate { Id = id, Name = id, From = "1", To = "2", Source = "winget" }, Stage = s, Stopped = stopped };
        var r = New(); r.Apps.Add(App("Terminal", Stage.Skipped, true)); r.Apps.Add(App("Git", Stage.Done)); r.Apps.Add(App("Code", Stage.Scheduled));
        Console.WriteLine("earlier Terminal, Git, Other -> " + string.Join(", ", r.StillScheduled(["Terminal", "Git", "Other"])));
        void Print(string title, Runner x, int width = 110, int lines = 16)
        {
            var w = new StringWriter(); var c = Spectre.Console.AnsiConsole.Create(new() { Ansi = Spectre.Console.AnsiSupport.No, Out = new Spectre.Console.AnsiConsoleOutput(w) }); c.Profile.Width = width;
            c.Write(Screen.Page(x, width, lines)); Console.WriteLine($"--- {title}\n" + string.Join("\n", w.ToString().Split('\n').Select(l => l.TrimEnd()).Where(l => l != "")));
        }
        var a = New(); a.Steps.Begin(Steps.WuScan, 36, "scan"); a.SearchingWindows = true; a.Stopping = true; a.Finished = true; Print("stopped, search still running", a);
        a.SearchingWindows = false; Print("stopped, search ended afterwards", a);
        var b = New(); b.Steps.Begin(Steps.WuScan, 36, "scan"); b.WindowsKnown = true; b.Finished = true; Print("normal, nothing found", b);
        var s = Make("search"); Print("searching", s); s.SearchingApps = false; s.WuProg = new("Microsoft Update: 1 found. Still searching", Detail: "Processor 84% busy, Windows Update 0.6%, Microsoft Defender 62%");
        s.Apps.Add(App("Obsidian", Stage.Done)); Print("apps done, search still running", s);
        var z = Make("search"); z.SearchingApps = false; z.Apps.Add(new Row("T3 Code", "", "t3") { App = new AppUpdate { Id = "t3", Name = "T3 Code", From = "1", To = "2", Source = "winget", Rule = new Rule { Order = 91 } }, Stage = Stage.Ready }); Print("only a last-in-line app, search running", z);
        var y = Make("search"); y.SearchingApps = false; y.Apps.Add(App("Code", Stage.Scheduled)); Print("only a scheduled app, search running", y);
        var f = New(); f.Finished = true; f.Checks.Add(new Row("Tidy up and confirm versions", "", Steps.Finish) { Stage = Stage.Failed, Note = "the admin half stopped" }); Print("tidying up failed", f);
        var d = Make("done"); Print("an app to restart", d, lines: 30); Print("the same in a narrow terminal", d, 80, 30);
        d.Finished = false; d.Restarting = true; Print("Ctrl+X, at work", d, lines: 4); d.Problem = "something earlier"; await d.RestartAppsAsync();
        Console.WriteLine($"restarted: left {d.Outdated.Count}, note '{d.Apps.First().Note}', finished {d.Finished}, restarting {d.Restarting}, earlier problem kept: {d.Problem}");
        Console.WriteLine("same version: " + string.Join(", ", new[] { ("2.0.35", "2.0.35"), ("12.0.35", "2.0.35"), ("1, 1, 37, 2", "1.1.37.2"), ("7.7.0.0", "7.7"), ("", "") }.Select(v => $"'{v.Item1}' and '{v.Item2}' {new Apps.Build(0, default, "162.0.2", v.Item1).Is(v.Item2)}")));
        if (Environment.GetCommandLineArgs().Contains("tools"))      // for real: runs the tools' own updaters
        {
            var u = new Runner(new Options(false, true, true, false, null, [], false, false), Rules.Load().Item1); var run = u.ToolsAsync(); await Task.Delay(400); Print("tools, at work", u);
            await run; u.Finished = true; Print("tools, done", u); while (u.Lines.TryDequeue(out var l)) Console.WriteLine(l);
            foreach (var l in new[] { "\x1b[90m┌\x1b[39m  Upgrade", "\x1b[90m│\x1b[39m", "\x1b[34m●\x1b[39m  From 2.4.2 → 2.6.7", "\x1b[35m◒\x1b[39m  Upgrading\x1b[999D\x1b[J\x1b[35m◐\x1b[39m  Upgrading.\x1b[999D\x1b[J\x1b[32m◇\x1b[39m  Upgrade complete", "✓ Found new version 1.6.4.", "10%\r55%\r100%" })
                Console.WriteLine($"cleaned: '{OwnUpdater.Clean(l)}'");
            var bad = new Rules { Tools = new() { ["Stand-in"] = new() { Exe = Environment.GetEnvironmentVariable("EU_FAKE_TOOL") ?? "" }, ["Broken"] = new() { Exe = Path.Combine(Environment.SystemDirectory, "where.exe"), Version = ["/?"], Update = ["no-such-file-here"] } } };
            var v = new Runner(new Options(false, true, true, false, null, [], false, false), bad); await v.ToolsAsync(); v.Finished = true; Print("a tool whose updater fails", v);
        }
        Console.WriteLine("--- which updates are installed");
        foreach (var (name, asks, driver, isOptional, isNew) in new[] { ("normal", false, false, false, false), ("preview", false, false, true, false), ("driver", false, true, false, false), ("optional driver", false, true, true, false), ("optional new Windows", false, false, true, true), ("asks questions", true, false, true, false) })
            Console.WriteLine($"{name,-22}" + string.Join("", new[] { (true, true), (false, true), (true, false), (false, false) }.Select(h => $"drivers={h.Item1} optional={h.Item2}: {(WindowsUpdate.WhyLeft(asks, driver, isOptional, isNew, h.Item1, h.Item2) is { Length: > 0 } w ? w : "INSTALL"),-46}")));

        // Workflow regression checks: subprocess filter, section stability across 1/F (Steps.Restart), and Esc during ForcedAsync.
        if (!Apps.IsSubprocess("PowerToys.PowerLauncher.exe -powerToysPid 16208 --started-from-runner") || !Apps.IsSubprocess("app.exe --type=gpu-process") || Apps.IsSubprocess("\"C:\\Program Files\\PowerToys\\PowerToys.exe\""))
            throw new Exception("IsSubprocess regression");
        var keep = New(); keep.WindowsKnown = true; keep.AppsKnown = true; keep.FromEarlierSearch = DateTime.Today.AddHours(10).AddMinutes(30);
        keep.Apps.Add(new Row("PowerToys", "0.103.3551 → 0.103.3622", "Microsoft.PowerToys") { App = new AppUpdate { Id = "Microsoft.PowerToys", Name = "PowerToys", From = "0.103.3551", To = "0.103.3622", Source = "winget" }, Stage = Stage.Installing });
        keep.Steps.Restart();       // what pressing 1 (AgainAsync) does
        var sw = new StringWriter(); var sc = Spectre.Console.AnsiConsole.Create(new() { Ansi = Spectre.Console.AnsiSupport.No, Out = new Spectre.Console.AnsiConsoleOutput(sw) }); sc.Profile.Width = 110;
        sc.Write(Screen.Page(keep, 110, 20));
        if (!sw.ToString().Contains("Windows") || !sw.ToString().Contains("Already up to date"))
            throw new Exception("Windows section vanished after Steps.Restart()");
        if (Environment.GetEnvironmentVariable("WU_DATA") is { Length: > 0 } td)
        {
            Directory.CreateDirectory(Path.Combine(td, "state"));
            File.WriteAllText(Path.Combine(td, "state", "install.json"), "{\"drivers\":false,\"optional\":true}");
            File.WriteAllText(Path.Combine(td, "settings.json"), "{\"hosts\":{\"*\":{\"drivers\":true}}}");
            var layered = Rules.Load().Item1.Host;
            File.Delete(Path.Combine(td, "state", "install.json")); File.Delete(Path.Combine(td, "settings.json"));
            if (!layered.Drivers || !layered.Optional) throw new Exception($"install.json + settings.json layering failed: {layered}");
        }
        Console.WriteLine("workflow regression checks: ok");
    }

    public static Runner Finished(string scene)
    {
        var d = new Runner(new Options(false, true, false, false, null, [], false, false), new Rules()) { WindowsKnown = true };
        void Add(RowList to, string name, string version, Stage s, string note, double secs = 0) { var c = new Stopwatch(); to.Add(new Row(name, version, "#" + name) { Stage = s, Note = note, Clock = c, Detail = note }); }
        d.Steps.Begin(Steps.WuCached, 1, "scan"); d.Steps.End(Steps.WuCached, false); d.Steps.Begin(Steps.AppScan, 1, "scan"); d.Steps.End(Steps.AppScan, false);
        if (scene == "nothing") d.FromEarlierSearch = DateTime.Today.AddHours(22).AddMinutes(59);
        else
        {
            Add(d.Windows, "Defender signatures", "1.469.12.0", Stage.Done, "");
            Add(d.Apps, "Obsidian", "1.15.1 → 1.16.2", Stage.Done, "reopened");
            d.Apps.Add(new Row("Microsoft 365", "→ 16.0.20729.20116", Office.Id) { Stage = scene == "problem" ? Stage.Failed : Stage.Done, Note = scene == "problem" ? "Office did not install it" : "" });
            Add(d.Apps, "Logitech G HUB", "2026.7 → 2026.8", Stage.Skipped, "pinned in winget"); if (scene != "some") Add(d.Apps, "Windows Terminal", "1.22 → 1.23", scene == "working" ? Stage.Waiting : Stage.Scheduled, "ssh is working in it");
        }
        Add(d.Tools, "Claude Code", "2.1.358", Stage.Skipped, Runner.UpToDate); Add(d.Tools, "Antigravity CLI", scene == "nothing" ? "1.6.4" : "1.5.32 → 1.6.4", scene == "nothing" ? Stage.Skipped : Stage.Done, scene == "nothing" ? Runner.UpToDate : ""); Add(d.Tools, "OpenCode", "2.6.7", Stage.Skipped, Runner.UpToDate);
        d.Finished = scene != "working"; return d;
    }

    public static Runner Make(string scene)
    {
        var d = new Runner(new Options(true, true, false, false, null, [], false, false), new Rules());
        Row Win(string title, Stage s, double pct = -1, Act? act = null, string note = "") { var (n, v) = Names.Windows(title); var x = new Row(n, v, "") { Stage = s, Detail = title, Prog = new("installing", pct, 0, 0, null, act), Note = note }; x.Clock.Start(); d.Windows.Add(x); return x; }
        Row App(string n, string from, string to, Stage s, string note = "", Act? act = null, double pct = -1, int key = 0)
        {
            var x = new Row(Names.App(n), Names.Versions(from, to), n) { Stage = s, Note = note, Key = key, Prog = new(s == Stage.Downloading ? "downloading" : "installing", pct, 0, 0, null, act), App = new AppUpdate { Id = n, Name = n, From = from, To = to, Source = "winget" } };
            if (note == Runner.NeedsRestart) x.Old = [new(new Proc(0, 0, n, 0, 0), null, "", n)];
            x.Clock.Start(); d.Apps.Add(x); if (s == Stage.Installing) d.Steps.Begin(n, 25, "user"); return x;
        }
        if (scene == "search") { d.SearchingWindows = d.SearchingApps = true; d.Steps.Begin(Steps.WuScan, 60, "scan"); d.Steps.Begin(Steps.AppScan, 5, "scan"); d.WuProg = new("Evaluating which updates apply to this PC", Detail: "Processor 31% busy, Windows Update 3.1%"); return d; }
        d.WindowsKnown = true; bool done = scene == "done";
        var act = new Act("msiexec", 14, 612, 38.5, 1284, 3136, 0, null, ["writing PowerToys.EnvironmentVariables.exe"]);
        d.Steps.PlanExactly(Steps.WuInstall, 60, 60, "system").Clock.Start();
        Win("2026-12 .NET Framework Security Update (KB5137299)", Stage.Done);
        Win("2026-12 Update (KB5143899) (26300.10253)", done ? Stage.Done : Stage.Installing, 37, new Act("TiWorker", 9, 2210, 64, 0, 0, 0, null, ["installing CoreSystem-WinTrust"]), done ? "finishes at restart" : "");
        Win("Security Intelligence Update for Microsoft Defender Antivirus - KB2267602 (Version 1.467.180.0) - Current Channel (Broad)", done ? Stage.Done : Stage.Waiting);
        App("AutoHotkey", "2.0.34", "2.0.35", Stage.Done, Runner.NeedsRestart); App("Google Chrome (EXE)", "159.0.8154.108", "159.0.8154.113", Stage.Done);
        App("Microsoft Teams", "26304.1215.5447.8183", "26334.1708.5530.6563", done ? Stage.Done : Stage.Ready); App("Microsoft Visual Studio Code (User)", "1.149.1", "1.151.1", done ? Stage.Done : Stage.Downloading, pct: 62);
        App("Nextcloud", "35.0.6", "35.0.7", done ? Stage.Failed : Stage.Ready, done ? "installer exit code 1603" : ""); App("PowerToys (Preview) x64", "0.102.3290.0", "0.103.3551", done ? Stage.Done : Stage.Installing, done ? "reopened" : "", act);
        App("Windows Terminal", "1.22.10731.0", "1.23.11121.0", Stage.Scheduled, "ssh is working in it", key: 1); App("Logitech G HUB", "2026.7", "2026.8", Stage.Skipped, "pinned in winget");
        if (done) { d.Finished = true; d.Reboot = true; d.FromEarlierSearch = DateTime.Now.AddHours(-1); d.Checks.Add(new Row("Tidy up and confirm versions", "", Steps.Finish) { Stage = Stage.Done }); }
        return d;
    }
}
#endif
