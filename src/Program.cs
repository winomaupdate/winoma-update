using System.Diagnostics;
using WinomaUpdate;
using Spectre.Console;
using Activity = WinomaUpdate.Activity;

if (args is ["--worker", var pipe, var uiPid]) return await Worker.RunAsync(pipe, int.Parse(uiPid));
if (args is ["--install-setup", .. var setupFlags] && setupFlags.All(f => f is "--task" or "--no-task" or "--optional" or "--drivers")) return Setup.Install(setupFlags);
if (args is ["--uninstall-cleanup"]) return Setup.Uninstall();
if (args is ["--prepare"]) { try { return await Prepare.RunAsync(Rules.Load().Item1); } catch (Exception e) { Log.Open("-prepare"); Log.Write(e.Message); return 1; } }
if (args is ["--later"]) { try { return await Later.RunAsync(Rules.Load().Item1); } catch (Exception e) { Log.Open("-later"); Log.Write(e.Message); return 1; } }
#if DEBUG
if (args is ["--feed-test", var logFile])   // print what the live feed would make of a saved log
{
    string? held = null; string text = File.ReadAllText(logFile); var seen = new Dictionary<string, int>();
    foreach (var t in logFile.Contains("cbs", StringComparison.OrdinalIgnoreCase) ? Activity.CbsPackage().Matches(text).Select(Activity.TranslateServicing) : text.Split('\n').Select(l => Activity.Translate(l.Trim(), ref held)).OfType<string>())
        seen[t] = seen.GetValueOrDefault(t) + 1;
    Console.WriteLine($"{seen.Count} distinct lines, held by: {held}"); foreach (var k in seen.Keys.Where((_, i) => i % Math.Max(1, seen.Count / 14) == 0)) Console.WriteLine("  " + k);
    return 0;
}
if (args is ["--close-test", var folder])  // close and reopen one app, without updating anything
{
    Log.Open("-closetest");
    var app = new AppUpdate { Id = "close-test", Name = "close-test", From = "", To = "", Source = "", Folders = [folder] };
    var open = Apps.Snapshot(app);
    Console.WriteLine($"open: {string.Join(", ", open.Select(o => $"{o.Root.Name} {o.Arguments}"))}");
    Console.WriteLine($"closed by itself: {await Apps.CloseAsync(app)}, left: {Apps.Of(app).Count}");
    Console.WriteLine($"reopened: {string.Join(", ", await Apps.ReopenAsync(app, open, 1000))}"); await Task.Delay(4000);
    Console.WriteLine($"running now: {Apps.Of(app).Count}, started by: {string.Join(", ", Apps.Snapshot(app).Select(o => Native.Processes().FirstOrDefault(p => p.Pid == o.Root.Parent)?.Name ?? "(gone)"))}"); Console.WriteLine(Log.File);
    return 0;
}
if (args is ["--search-test", var abortAfter])     // a real search with the lines the screen would show; installs nothing
{
    Log.Open("-searchtest"); string shown = ""; var t = Stopwatch.StartNew(); var wu = new WindowsUpdate(); using var esc = new CancellationTokenSource();
    if (int.Parse(abortAfter) is > 0 and var sec) _ = Task.Delay(sec * 1000).ContinueWith(_ => { Console.WriteLine($"{t.Elapsed.TotalSeconds,5:0.0}s  -- stop asked"); esc.Cancel(); });
    try { foreach (var u in await Task.Run(() => wu.Scan(false, true, null, true, p => { var l = $"{p.Phase} | {p.Detail}"; if (l != shown) Console.WriteLine($"{t.Elapsed.TotalSeconds,5:0.0}s  {shown = l}"); }, stop: esc.Token))) Console.WriteLine($"found: {u.Title}{(u.Left ? $" ({u.Why})" : "")}"); }
    catch (OperationCanceledException e) { Console.WriteLine(e.Message); }
    Console.WriteLine($"{t.Elapsed.TotalSeconds,5:0.0}s  over"); return 0;
}
if (args is ["--rules-test", var mine])      // the rules as they work with this file on top of the built-in ones
{
    var (r, from) = Rules.Load(mine); Console.WriteLine(from); var o = new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    foreach (var (id, x) in r.Packages) Console.WriteLine($"{id}: {System.Text.Json.JsonSerializer.Serialize(x, o)}"); foreach (var (n, x) in r.Tools) Console.WriteLine($"tool {n}: {System.Text.Json.JsonSerializer.Serialize(x, o)}"); foreach (var (n, x) in r.Hosts) Console.WriteLine($"host {n}: {x}");
    return 0;
}
if (args is ["--pins-test", var table]) { Console.WriteLine(string.Join(" | ", Winget.PinnedIds(File.ReadAllText(table)))); return 0; }      // what "winget pin list" printed
if (args is ["--preserve-test"])     // an installer that deletes files, played by us
{
    Log.Open("-preservetest"); string dir = Path.Combine(Paths.Cache, "preserve-test"), kept = Path.Combine(dir, "sub", "policies.json"), stays = Path.Combine(dir, "stays.txt"), never = Path.Combine(dir, "never.txt");
    void Fill() { Directory.CreateDirectory(Path.GetDirectoryName(kept)!); File.WriteAllText(kept, "mine"); File.WriteAllText(stays, "old"); }
    async Task Try(string what, Func<Outcome> install)
    {
        Fill(); string end; try { var o = await Winget.KeepingAsync([kept, stays, never], () => Task.FromResult(install())); end = $"ok={o.Ok} '{o.Error}'"; } catch (Exception e) { end = $"threw {e.Message}"; }
        Console.WriteLine($"{what,-24} {end}; kept: {(File.Exists(kept) ? File.ReadAllText(kept) : "GONE")}, stays: {File.ReadAllText(stays)}, never: {(File.Exists(never) ? "MADE UP" : "not there")}"); if (Directory.Exists(dir)) Directory.Delete(dir, true); else File.Delete(dir);
    }
    await Try("deletes its folder", () => { Directory.Delete(Path.GetDirectoryName(kept)!, true); File.WriteAllText(stays, "new"); return new(true, false, false, ""); });
    await Try("fails halfway", () => { File.Delete(kept); return new(false, false, false, "exit code 1"); });
    await Try("throws", () => { File.Delete(kept); throw new Exception("winget went away"); });
    await Try("a file in the way", () => { Directory.Delete(Path.GetDirectoryName(kept)!, true); File.WriteAllText(Path.GetDirectoryName(kept)!, "x"); return new(true, false, false, ""); });
    return 0;
}
if (args is ["--trace-test", var began, var ended])     // the log line for a search of the past, such as "2026-01-15 09:00:00" "2026-01-15 09:01:00"
{
    Log.Open("-tracetest"); var t = Stopwatch.StartNew(); SearchTrace.Report(DateTime.Parse(began), DateTime.Parse(ended));
    Console.WriteLine($"{t.Elapsed.TotalSeconds:0.0}s, {Log.File}"); return 0;
}
if (args is ["--admin-search-test"])     // the admin half: joins a background search if one runs, then the check a normal run does. Installs nothing
{
    Log.Open("-admintest"); var t = Stopwatch.StartNew(); string shown = "";
    void Print(Prog p) { var l = $"{p.Phase} | {p.Detail}"; if (l != shown) Console.WriteLine($"{t.Elapsed.TotalSeconds,5:0.0}s  {shown = l}"); }
    using var admin = await Worker.Client.StartAsync() ?? throw new Exception("no admin half");
    if (Prepare.Searching) await admin.CallAsync<bool>("wuWait", Prepared.Load().SearchStarted, Print);
    foreach (var u in await admin.CallAsync<List<WuUpdate>>("wuScan", new Worker.ScanArg(false, true, null, false, $"Checking this PC against the search from {Prepared.Load().Searched:HH:mm}"), Print)) Console.WriteLine($"found: {u.Title}");
    Console.WriteLine($"{t.Elapsed.TotalSeconds,5:0.0}s  over"); return 0;
}
if (args is ["--admin-abort-test"])      // a stop sent right behind a search must reach that search, every time
{
    Log.Open("-aborttest"); using var admin = await Worker.Client.StartAsync() ?? throw new Exception("no admin half");
    for (int i = 1; i <= 5; i++)
    {
        var t = Stopwatch.StartNew(); var scan = admin.CallAsync<List<WuUpdate>>("wuScan", new Worker.ScanArg(false, true, null, true, "abort test")); _ = admin.CallAsync<bool>("wuAbort");
        string end; try { await scan; end = "NOT STOPPED"; } catch (Exception e) { end = e.Message; }
        Console.WriteLine($"{i}: {end} after {t.Elapsed.TotalSeconds:0.0}s");
    }
    return 0;
}
if (args is ["--file-test"])     // run two at once: neither may ever see the shared file missing or half written
{
    var before = Prepared.Load().Searched; int lost = 0;
    for (int i = 0; i < 400; i++) { Prepared.SearchStarts(); if (Prepared.Load().Searched != before) lost++; }
    Console.WriteLine($"400 rounds, lost {lost}"); return 0;
}
if (args is ["--office-test", ..])       // checks, and with "update" really updates Office through the admin half
{
    Log.Open("-officetest"); var t = Stopwatch.StartNew(); var o = await Office.CheckAsync();
    Console.WriteLine($"installed {Office.Installed}, update: {(o == null ? Office.Problem ?? "none" : $"{o.From} -> {o.To}")}  ({t.Elapsed.TotalSeconds:0.0}s)");
    if (args.Contains("who")) { var x = new AppUpdate { Id = Office.Id, Name = "Microsoft 365", From = "", To = "", Source = Office.Source, Processes = Office.Programs }; Console.WriteLine($"with a window: {Apps.Snapshot(x).Count}, in the way: {Apps.Blocker(x)?.Name ?? "nothing"}"); }
    if (args.Contains("again")) o = new AppUpdate { Id = Office.Id, Name = "Microsoft 365", From = "", To = $"{Office.Installed}", Source = Office.Source, Processes = Office.Programs };
    else if (o == null || !args.Contains("update")) return 0;
    Console.WriteLine($"open: {string.Join(", ", Apps.Snapshot(o).Select(r => r.Root.Name))}"); if (Apps.Snapshot(o).Count > 0) return 1;
    using var admin = await Worker.Client.StartAsync() ?? throw new Exception("no admin half"); string shown = ""; double at = -9;
    var r = await admin.CallAsync<Outcome>("office", o.To, p => { var l = $"{p.Act?.Feed.LastOrDefault() ?? p.Phase} | {p.Phase} | CPU {p.Act?.Cpu}% {p.Act?.DiskRate} MB/s, {p.Act?.Files} files, idle {p.Act?.IdleSeconds}s"; if (l != shown && t.Elapsed.TotalSeconds - at > 5) { at = t.Elapsed.TotalSeconds; Console.WriteLine($"{at,5:0}s  {shown = l}"); } });
    Console.WriteLine($"{t.Elapsed.TotalSeconds:0}s  ok={r.Ok} inUse={r.InUse} error='{r.Error}', now {Office.Installed}, still offered: {await Office.CheckAsync() != null}"); return 0;
}
if (args is ["--page-test", var htmlFile])      // finished screens as a web page, to look at the colours without a window
{
    var c = AnsiConsole.Create(new() { Ansi = AnsiSupport.Yes, ColorSystem = ColorSystemSupport.TrueColor, Out = new AnsiConsoleOutput(TextWriter.Null) }); c.Profile.Width = 116; var rec = new Recorder(c);
    foreach (var s in new[] { "nothing", "some", "problem", "working" }) { rec.Write(new Text($"@@{s}\n")); rec.Write(Screen.Page(Demo.Finished(s), 116, 21)); rec.Write(new Text("\n")); }
    File.WriteAllText(htmlFile, rec.ExportHtml()); return 0;
}
if (args is ["--bench"])
{
    async Task T(string what, Func<Task> f) { var t = Stopwatch.StartNew(); await f(); Console.WriteLine($"{t.ElapsedMilliseconds,6} ms  {what}"); }
    var s = Prepared.Load();
    await T("20x process list", () => { for (int i = 0; i < 20; i++) Native.Processes(); return Task.CompletedTask; });
    await T("has Windows found anything since", () => { Console.Write(WindowsUpdate.FoundSince(s.Searched) + " "); return Task.CompletedTask; });
    Console.WriteLine($"since 2 hours ago: {WindowsUpdate.FoundSince(DateTime.Now.AddHours(-2))}; last search left nothing: {Prepared.NothingNew(s, Rules.Load().Item1.Host)}");
    await T("pins, first", async () => await Winget.PinsAsync()); await T("pins, again", async () => Console.Write((await Winget.PinsAsync())("Logitech.GHUB") + " "));
    await T("winget scan with refresh", async () => await Winget.ScanAsync(true)); await T("winget scan without", async () => await Winget.ScanAsync(false)); await T("winget scan with refresh", async () => await Winget.ScanAsync(true)); await T("winget scan without", async () => await Winget.ScanAsync(false));
    await T("confirm one app", async () => Console.Write((await Winget.StillPendingAsync([new AppUpdate { Id = "Obsidian.Obsidian", Name = "", From = "", To = "", Source = "winget" }])).Count + " "));
    return 0;
}
if (args is ["--shortcut-test"])      // when an earlier search may stand in for a new check, and F after a run without the admin half. Installs nothing
{
    Log.Open("-shortcuttest"); var host = Rules.Load().Item1.Host; var now = Prepared.Load();
    foreach (var (what, x) in new[] { ("as it is", now), ("a Defender update is waiting", now with { Pending = 1 }), ("result of an older version", now with { Pending = -1 }), ("rules changed since", now with { RulesUsed = $"drivers={host.Drivers} optional={!host.Optional}" }), ("search over 6 hours old", now with { Searched = DateTime.Now.AddHours(-7) }), ("Windows found something later", now with { Searched = DateTime.Now.AddHours(-2) }) })
        Console.WriteLine($"{what,-32} {(Prepared.NothingNew(x, host) ? "use it" : "check properly")}");
    var f = new Runner(new Options(false, true, false, true, null, [], false, false), Rules.Load().Item1); var t = Stopwatch.StartNew();
    await f.RunAsync(); Console.WriteLine($"run: {t.Elapsed.TotalSeconds:0.0}s, exit {f.ExitCode}, admin half {(f.HasAdmin ? "started" : "not needed")}");
    var again = f.SearchAgainAsync(); await Task.Delay(9000); Console.WriteLine($"F: admin half {(f.HasAdmin ? "started" : "MISSING")}, {f.WuProg?.Phase}"); f.Stopping = true; await again; f.CloseAdmin();
    while (f.Lines.TryDequeue(out var l)) Console.WriteLine("  " + l); return 0;
}
if (args is ["--restart-test", var package, var home, var updatedFrom, .. var roots])     // Ctrl+X for just these process ids, with the package's own rule. Waits for Enter: replace the program meanwhile. "close" as version only closes them
{
    Log.Open("-restarttest");
    var app = new AppUpdate { Id = package, Name = package, From = updatedFrom, To = "", Source = "", Folders = [home], Rule = Rules.Load().Item1.For(package) };
    var chosen = Apps.Snapshot(app).Where(o => roots.Contains(o.Root.Pid.ToString())).ToList();
    foreach (var o in chosen) Console.WriteLine($"open: {o.Root.Pid} {o.Root.Path} {o.Arguments}");
    if (updatedFrom == "close") { foreach (var o in chosen) Console.WriteLine($"closed {o.Root.Pid}: {await Apps.CloseOneAsync(o.Root)}"); return 0; }
    var was = chosen.Select(o => Apps.Build.Of(o.Root.Path)).ToList(); Console.ReadLine(); chosen = Apps.Outdated(app, chosen, was);
    Console.WriteLine($"outdated: {string.Join(", ", chosen.Select(o => o.Root.Pid))}");
    var can = Apps.Restartable(chosen); Console.WriteLine($"restartable: {string.Join(", ", can.Select(o => o.Root.Pid))}");
    var (left, lost) = await Apps.RestartAsync(app, can); Console.WriteLine($"stayed open: {string.Join(", ", left.Select(o => o.Root.Pid))}; one not opened again: {lost}"); return 0;
}
if (args is ["--links-test", var inside, var outside])     // two empty folders, one in the profile and one not: what an administrator run must not do through a link
{
    Log.Open("-linkstest"); using var who = System.Security.Principal.WindowsIdentity.GetCurrent(); var me = who.User!; string sub = Path.Combine(inside, "sub"), link = Path.Combine(inside, "link"), kept = Path.Combine(sub, "kept.txt");
    void Link(string from, string to) { using var p = Process.Start(new ProcessStartInfo(Native.System32("cmd.exe"), ["/c", "mklink", "/J", from, to]) { CreateNoWindow = true, RedirectStandardOutput = true })!; p.WaitForExit(); }
    Directory.CreateDirectory(sub); File.WriteAllText(kept, "mine"); File.WriteAllText(Path.Combine(outside, "theirs.txt"), "x"); Link(link, outside);
    Console.WriteLine($"owner, own file: {Native.ChangeOwner(kept, me, me)}, folder: {Native.ChangeOwner(sub, me, me)}; through the link: {Native.ChangeOwner(Path.Combine(link, "theirs.txt"), me, me)}; inside the profile: {Native.InProfile(sub)}, link: {Native.InProfile(link)}");
    var swapped = await Winget.KeepingAsync([kept], () => { Directory.Delete(sub, true); Link(sub, outside); return Task.FromResult(new Outcome(true, false, false, "")); });
    Console.WriteLine($"put back after the folder became a link: ok={swapped.Ok} '{swapped.Error}', outside has: {string.Join(", ", Directory.GetFiles(outside).Select(Path.GetFileName))}");
    Directory.Delete(link); Directory.Delete(sub); Link(sub, outside); File.WriteAllText(kept, "mine");
    var always = await Winget.KeepingAsync([kept], () => { File.Delete(kept); return Task.FromResult(new Outcome(true, false, false, "")); });
    Console.WriteLine($"put back in a folder that was a link all along: ok={always.Ok}, {(File.Exists(kept) ? File.ReadAllText(kept) : "GONE")}"); Directory.Delete(sub);
    Console.WriteLine($"log name: {Paths.InstallerLog(@"..\..\x*")}, {Paths.InstallerLog("Microsoft.PowerToys")}"); return 0;
}
if (args is ["--livelog-test"])       // an installer log that is still being written has to reach the screen
{
    Log.Open("-livelogtest"); var seen = new HashSet<string>(); using var act = new Activity("Test.Live", "", [], p => { lock (seen) foreach (var l in p.Act?.Feed ?? []) seen.Add(l); });
    using var log = new FileStream(Path.Combine(Paths.Logs, Paths.InstallerLog("Test.Live") + "_001_x.msi.log"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite); log.Write([0xFF, 0xFE]);
    foreach (var l in new[] { "Action start 21:58:28: InstallValidate.", @"Info 1603.The file C:\x\PowerToys.dll is being held in use by the following process: Name: PowerToys, Id: 24288, Window Title: 'x'.", "Action start 21:58:53: UninstallPackageIdentityMSIX." })
    { log.Write(System.Text.Encoding.Unicode.GetBytes(l + new string(' ', 200) + "\r\n")); log.Flush(); await Task.Delay(1100); }
    lock (seen) Console.WriteLine($"shown while the log was open: {string.Join(" | ", seen)}"); return 0;
}
if (args is ["--folders-test"])      // setups that got their folder from the MSI inside
{
    foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine }) foreach (var root in new[] { "Software", @"Software\WOW6432Node" })
    {
        using var k = hive.OpenSubKey($@"{root}\Microsoft\Windows\CurrentVersion\Uninstall");
        foreach (var id in k?.GetSubKeyNames() ?? []) { using var e = k!.OpenSubKey(id); if (e?.GetValue("BundleCachePath") != null) Console.WriteLine($"{e.GetValue("DisplayName")}: {string.Join(", ", Winget.AppFolders(id).Select(Winget.CleanFolder).OfType<string>().Distinct())}"); }
    }
    return 0;
}
if (args is ["--stop-test", ..]) { await Demo.StopTestAsync(); return 0; }
if (args is ["--demo", var scene])      // a screen with made-up data: nothing is scanned, closed or installed
{
    var d = Demo.Make(scene); Console.OutputEncoding = System.Text.Encoding.UTF8;
    using var _ = Native.SetupConsole(hosted: false);
    await AnsiConsole.Live(new Text("")).StartAsync(async c => { for (int i = 0; i < 40; i++) { c.UpdateTarget(Screen.Page(d, Console.WindowWidth, Console.WindowHeight - 1, pad: false)); await Task.Delay(125); } });
    return 0;
}
#endif
var cli = Cli.Parse(args); bool hosted = cli.Hosted, piped = Console.IsOutputRedirected;
if (cli.Error != null) return Refuse($"{cli.Error}\nTry: winoma-update --help", Cli.UsageError);
if (cli.Help) { Console.WriteLine(Cli.HelpText); return 0; }
if (cli.Version) { Console.WriteLine($"winoma-update {Ver.Full}"); return 0; }
var opt = cli.Options with { Yes = cli.Options.Yes || piped };
if (!piped && !hosted && cli.Window)
{
    // Own classic console window: Windows Terminal may be one of the apps being updated.
    var psi = new ProcessStartInfo(Native.System32("conhost.exe")) { UseShellExecute = false };
    psi.ArgumentList.Add(Environment.ProcessPath!); psi.ArgumentList.Add("--hosted");
    foreach (var a in args) if (a != "--window") psi.ArgumentList.Add(a);
    Process.Start(psi);
    return 0;
}

#if DEBUG
const string MutexName = @"Local\winoma-update-debug";
#else
const string MutexName = @"Local\winoma-update";
#endif
using var single = AsUser.SharedMutex(true, MutexName, out bool first);
if (!first) return Refuse("Winoma Update is already running.", 1);

Console.OutputEncoding = System.Text.Encoding.UTF8;
using var console = !piped ? Native.SetupConsole(hosted) : null;
Log.Open();
Rules rules = new(); string? rulesProblem = null;
try { (rules, var rulesFile) = Rules.Load(); Log.Write($"winoma-update {Ver.Full} on {Environment.MachineName}, args: {string.Join(' ', args)}, rules: {rulesFile}"); }
catch (Exception e) { rulesProblem = e.Message; Log.Write(e.ToString()); }
var run = new Runner(opt, rules);
#if DEBUG
if (cli.DemoRun != null) run = cli.DemoRun == "done" ? Demo.Make("done") : Demo.Finished(cli.DemoRun);      // the real key loop on made-up results
#endif
int exitRequested = 0;
Console.CancelKeyPress += (_, e) => { e.Cancel = true; if (run.Finished) Volatile.Write(ref exitRequested, 1); else if (!run.Restarting) run.Stopping = true; };
Native.StayAwake(true);
Task work;
if (rulesProblem != null) work = FailAsync(run, rulesProblem);
else if (cli.DemoRun != null) work = Task.CompletedTask;
else if (!piped && !opt.DryRun) { run.PrepareInitialDraw(); work = Task.Run(run.RunAsync); }
else work = run.RunAsync();

if (piped || opt.DryRun)
{
    while (true)
    {
        bool end = work.IsCompleted;
        while (run.Lines.TryDequeue(out var l)) Console.WriteLine(l);
        if (end) break;
        await Task.Delay(100);
    }
    foreach (var l in Screen.Summary(run, opt)) Console.WriteLine(l);
}
else
{
    if (hosted) Console.Clear();
    bool keys = !Console.IsInputRedirected, showLog;
    // In a terminal it ends by itself like any other command, unless a key can still do something: update an app that is in use, or restart Windows.
    bool Over() => work.IsCompleted && (!keys || !hosted && (run.Stopping || run.InUse.Count == 0 && !run.Reboot));
    bool leaving = false;       // Ctrl+X: the window closes once the apps have been restarted
    do
    {
        showLog = false;
        await AnsiConsole.Live(new Text("")).Overflow(VerticalOverflow.Crop).StartAsync(async ctx =>
        {
            var size = (Console.WindowWidth, Console.WindowHeight);
            void Draw(bool footer = true) => ctx.UpdateTarget(Screen.Page(run, size.WindowWidth, size.WindowHeight - 1, pad: hosted, showFooter: footer));
            void Leave() { if (!hosted) { Draw(footer: false); ctx.Refresh(); } }       // what stays in the terminal has no key hints
            bool still = false;     // over and drawn: nothing changes any more, and drawing again would undo a selection made with the mouse
            while (true)
            {
                if (size != (Console.WindowWidth, Console.WindowHeight)) { size = (Console.WindowWidth, Console.WindowHeight); still = false; if (hosted) Console.Clear(); }
                bool over = work.IsCompleted;
                if (over && !leaving && !run.Stopping && run.HasForced) { work = Again(run.ApplyNowAsync); over = false; still = false; }
                if (over && leaving) { leaving = false; if (!run.RestartFailed) { Draw(); Leave(); return; } }
                if (!over || !still) Draw();
                if (over != still) { still = over; Native.MouseSelect(over); if (over) Native.StayAwake(false); }
#if DEBUG
                Log.Write($"bar {run.Steps.Overall().Percent:0}% left {run.Steps.Overall().Left:0}");
#endif
                if (Volatile.Read(ref exitRequested) != 0 && run.Finished || Over()) { Leave(); return; }
                while (keys && Console.KeyAvailable)
                {
                    var k = Console.ReadKey(true);
                    if (run.Restarting) continue;
                    bool ctrl = (k.Modifiers & ConsoleModifiers.Control) != 0;
                    bool quit = k.Key == ConsoleKey.Escape || (ctrl && k.Key is ConsoleKey.X or ConsoleKey.D or ConsoleKey.Q or ConsoleKey.C) || (run.Finished && k.Key == ConsoleKey.Q);
                    if (char.IsAsciiDigit(k.KeyChar) && run.Press(k.KeyChar - '0') && run.Finished) work = Again(run.ApplyNowAsync);
                    else if (!run.Finished) { if (quit) run.Stopping = true; }
                    else if (ctrl && k.Key == ConsoleKey.X && run.Outdated.Count > 0) { leaving = true; work = run.RestartAppsAsync(); }
                    // Only named keys count here: stray typing must not throw the result away.
                    else if (quit) { Leave(); return; }
                    else if (k.Key == ConsoleKey.L)
                    {
                        if (hosted) Process.Start(new ProcessStartInfo(Native.System32("notepad.exe"), $"\"{Log.File}\""));
                        else { showLog = true; Leave(); return; }
                    }
                    else if (k.Key == ConsoleKey.F && run.FromEarlierSearch != null) work = Again(run.SearchAgainAsync);
                    else if (k.Key == ConsoleKey.R && run.Reboot) { Process.Start(new ProcessStartInfo(Native.System32("shutdown.exe"), "/r /t 0") { CreateNoWindow = true }); return; }
                }
                await Task.Delay(125);
            }
        });
        if (showLog && File.Exists(Log.File))       // then the page again: the other keys still work
        {
            using var fs = new FileStream(Log.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            while (sr.ReadLine() is { } line) Console.WriteLine("  " + line);
        }
    } while (showLog);
    if (!hosted)
    {
        if (run.Reboot) AnsiConsole.MarkupLine("  [yellow]Restart Windows to finish[/]");
        if (run.FromEarlierSearch is { } asked) AnsiConsole.MarkupLine($"  [grey]Microsoft was last asked at {asked:HH:mm}, --fresh asks again[/]");
        AnsiConsole.MarkupLine($"  [grey]Winoma Update {Markup.Escape(Ver.Short)}  ·  Log: {Markup.Escape(Log.File)}[/]");
    }
}
run.CloseAdmin(); AsUser.Close();
AsUser.TakeBack(run.UserFolders);
Native.StayAwake(false);
return run.ExitCode;

int Refuse(string why, int code)
{
    Console.Error.WriteLine(why);
    if (hosted && !Console.IsInputRedirected) { Console.Error.WriteLine("\nPress any key to close"); Console.ReadKey(true); }      // our own window would be gone before it could be read
    return code;
}
Task Again(Func<Task> f) { Native.StayAwake(true); return f(); }
static Task FailAsync(Runner r, string msg) { r.Problem = msg; r.Lines.Enqueue(msg); r.Total.Stop(); r.Finished = true; return Task.CompletedTask; }
