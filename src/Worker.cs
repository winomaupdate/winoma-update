using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace WinomaUpdate;

/// <summary>
/// The admin half. The window runs as the normal user and starts this once (one UAC prompt); the two talk
/// JSON lines over a private pipe. Only the named operations below exist: it cannot be told to run a command.
/// Started from an administrator terminal it is the other way round as well: a second copy, with normal rights, does the per-user installs (AsUser.cs).
/// </summary>
static class Worker
{
    record Msg(int Id, string Op, JsonElement Arg);
    record Reply(int Id, string Kind, JsonElement? Data, string? Error);
    public record UpgradeArg(string Id, string Name, List<string> Folders, List<string> Preserve, List<string> Services);
    public record CloseArg(string Id, List<string> Folders, List<string> Families, List<string> Processes);
    public record RunArg(string Exe, List<string> Args, double Seconds);
    public record RunResult(int Code, string Last);
    public record ScanArg(bool Drivers, bool Optional, string? Reinstall, bool Online, string Intro);

    // ------------------------------------------------------------------ admin side, or the normal side of an administrator run
    public static async Task<int> RunAsync(string pipeName, int uiPid)
    {
        bool admin = Environment.IsPrivilegedProcess; Log.Open(admin ? "-admin" : "-user", tidy: false);
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(15000);
        Native.GetNamedPipeServerProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out uint server);
        if (server != uiPid) { Log.Write($"pipe belongs to {server}, expected {uiPid}"); return 2; }
        using var rd = new StreamReader(pipe, Encoding.UTF8);
        var wr = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
        var gate = new Lock(); WindowsUpdate? wu = null; int running = 0; var search = new CancellationTokenSource();
        void Send(int id, string kind, object? data, string? err = null)
        {
            var line = JsonSerializer.Serialize(new Reply(id, kind, data == null ? null : JsonSerializer.SerializeToElement(data), err));
            lock (gate) try { wr.WriteLine(line); } catch (IOException) { }
        }
        while (await rd.ReadLineAsync() is { } line)
        {
            var m = JsonSerializer.Deserialize<Msg>(line)!;
            // Taken care of here, in the order they arrive: as tasks of their own, a stop could overtake the search it is meant for.
            if (m.Op == "wuAbort") { Log.Write($"request {m.Id} wuAbort"); search.Cancel(); Send(m.Id, "result", true); continue; }
            if (m.Op is "wuScan" or "wuWait") search = new CancellationTokenSource();
            var stop = search.Token;
            Interlocked.Increment(ref running);
            _ = Task.Run(async () =>
            {
                try
                {
                    Log.Write($"request {m.Id} {m.Op}");
                    Action<Prog> prog = Throttle(p => Send(m.Id, "progress", p));
                    object? result = m.Op switch
                    {
                        "wuScan" => (wu = new WindowsUpdate()).Scan(m.Arg.Deserialize<ScanArg>()!.Drivers, m.Arg.Deserialize<ScanArg>()!.Optional, m.Arg.Deserialize<ScanArg>()!.Reinstall, m.Arg.Deserialize<ScanArg>()!.Online, prog, m.Arg.Deserialize<ScanArg>()!.Intro, stop),
                        "wuWait" => Do(() => Prepare.WaitForSearch(m.Arg.Deserialize<DateTime>(), prog, stop)),
                        "wuDownload" => Do(() => wu!.Download(prog)),
                        "wuInstall" => InstallWindows(wu!, m.Arg.Deserialize<bool>(), prog),
                        "wuReboot" => WindowsUpdate.RebootPending(),
                        "upgrade" => await UpgradeAsync(m.Arg.Deserialize<UpgradeArg>()!, prog),
                        "office" => await Office.UpdateAsync(m.Arg.Deserialize<string>()!, prog),
                        "wuUnknown" => WindowsUpdate.NotInstalled(m.Arg.Deserialize<List<string>>()!),
                        "keepServices" => RememberServices(m.Arg.Deserialize<List<string>>()!),
                        "services" => Do(RestoreAllServices),
                        "close" when admin && m.Arg.Deserialize<CloseArg>()! is var c => await Apps.CloseAsync(new AppUpdate { Id = c.Id, Name = c.Id, From = "", To = "", Source = "", Folders = c.Folders, Families = c.Families, Processes = c.Processes }),
                        // Only with normal rights: the admin half must never run a command or a per-user installer.
                        "userUpgrade" when !admin && m.Arg.Deserialize<UpgradeArg>()! is var u => await Winget.UpgradeAsync(u.Id, u.Name, u.Folders, u.Preserve, prog),
                        "userRun" when !admin && m.Arg.Deserialize<RunArg>()! is var x => await OwnUpdater.RunAsync(x.Exe, x.Args, TimeSpan.FromSeconds(x.Seconds), l => Send(m.Id, "progress", new Prog(l))) is var (code, last) ? new RunResult(code, last) : null,
                        "kill" => Kill(m.Arg.Deserialize<Proc>()!),
                        _ => throw new InvalidOperationException($"unknown operation {m.Op}"),
                    };
                    Send(m.Id, "result", result);
                }
                catch (Exception e) { Log.Write($"{m.Op}: {e}"); Send(m.Id, "error", null, e is System.Runtime.InteropServices.COMException c ? $"{c.Message.Trim()} (0x{c.HResult:X8})" : e.Message); }
                finally { Interlocked.Decrement(ref running); }
            });
        }
        search.Cancel();        // window closed: nobody is waiting for a search any more
        while (Volatile.Read(ref running) > 0) await Task.Delay(500);   // window closed: let a running install finish
        if (admin) { Log.Close(); AsUser.TakeBack([]); }
        return 0;
    }

    static List<WuResult> InstallWindows(WindowsUpdate wu, bool signatures, Action<Prog> prog)
    {
        using var activity = new Activity(null, "", [], prog);
        return wu.Install(signatures, activity.Progress);
    }

    static bool Do(Action a) { a(); return true; }

    static bool Kill(Proc p)
    {
        // An app the update opened runs on this desktop; services never do.
        using var me = Process.GetCurrentProcess();
        if (!Native.Processes().Any(x => x.Pid == p.Pid && x.Created == p.Created && x.Path == p.Path && x.Session != 0 && x.Session == me.SessionId)) return false;
        using var x = Process.GetProcessById(p.Pid); x.Kill(); return true;
    }

    static async Task<Outcome> UpgradeAsync(UpgradeArg a, Action<Prog> prog)
    {
        RememberServices(a.Services);
        try { return await Winget.UpgradeAsync(a.Id, a.Name, a.Folders, a.Preserve, prog); } finally { RestoreAllServices(); }
    }

    /// <summary>How they are before the first install that touches them. A second try must not take what the first one changed for normal.</summary>
    static bool RememberServices(List<string> names)
    {
        lock (Remembered) foreach (var s in names.Where(n => Remembered.All(r => !r.Name.Equals(n, StringComparison.OrdinalIgnoreCase))).Select(ServiceState).OfType<(string, int, bool)>()) Remembered.Add(s);
        return true;
    }

    static readonly List<(string Name, int Start, bool Running)> Remembered = [];
    /// <summary>Re-applied after installer-launched apps are closed, in case launching the app started its service again.</summary>
    static void RestoreAllServices() { lock (Remembered) foreach (var (name, start, running) in Remembered) RestoreService(name, start, running); }

    static (string, int, bool)? ServiceState(string name)
    {
        using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
        if (k?.GetValue("Start") is not int start) return null;
        using var s = new ServiceController(name);
        return (name, start, s.Status == ServiceControllerStatus.Running);
    }

    static void RestoreService(string name, int start, bool running)
    {
        if (ServiceState(name) is not var (_, now, up)) return;
        if (now != start)
        {
            string mode = start switch { 2 => "auto", 3 => "demand", 4 => "disabled", _ => "" };
            if (mode != "") using (var p = Process.Start(new ProcessStartInfo(Native.System32("sc.exe"), ["config", name, "start=", mode]) { CreateNoWindow = true })!) p.WaitForExit();
            Log.Write($"service {name}: start type back to {mode}");
        }
        if (up && !running) try { using var s = new ServiceController(name); s.Stop(); s.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20)); Log.Write($"service {name}: stopped again"); } catch (Exception e) { Log.Write($"service {name}: {e.Message}"); }
    }

    static Action<Prog> Throttle(Action<Prog> send)
    {
        long last = 0; string phase = "";
        return p =>
        {
            long now = Environment.TickCount64;
            if (p.Phase == phase && now - last < 120) return;
            last = now; phase = p.Phase; send(p);
        };
    }

    // ------------------------------------------------------------------ window side
    public sealed class Client : IDisposable
    {
        readonly string _name; readonly NamedPipeServerStream _pipe; readonly StreamWriter _wr; int _next; readonly Lock _gate = new();
        readonly ConcurrentDictionary<int, (TaskCompletionSource<JsonElement?> Done, Action<Prog>? Progress)> _open = new();

        Client(NamedPipeServerStream p, string name) { _pipe = p; _name = name; _wr = new StreamWriter(p, new UTF8Encoding(false)) { AutoFlush = true }; _ = Task.Run(ReadAsync); }

        /// <summary>Starts the admin half. Null when the UAC prompt is declined.</summary>
        public static async Task<Client?> StartAsync()
        {
            string name = "winoma-update-" + Guid.NewGuid().ToString("N");
            // Administrators too: on a standard account somebody else's name is typed into the UAC prompt.
            var pipe = Pipe(name, new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null));
            Process? p;
            try
            {
                p = await Task.Run(() => Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--worker {name} {Environment.ProcessId}")
                { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }));
            }
            catch (Win32Exception e) { Log.Write($"admin half not started: {e.Message}"); pipe.Dispose(); return null; }
            return await ConnectAsync(pipe, p?.Id, "admin half");
        }

        /// <summary>From an administrator run: the half with normal rights. Null when it cannot be started.</summary>
        public static async Task<Client?> StartNormalAsync()
        {
            string name = "winoma-update-" + Guid.NewGuid().ToString("N");
            // Made by an administrator, a pipe is closed to the normal user unless told otherwise. The process ids are checked on both ends.
            var pipe = Pipe(name);
            int? pid = await Task.Run(() => AsUser.Start($"\"{Environment.ProcessPath}\" --worker {name} {Environment.ProcessId}"));
            if (pid == null) { pipe.Dispose(); return null; }
            return await ConnectAsync(pipe, pid, "normal half");
        }

        /// <summary>Open to this user and whoever is named here. By default every account on the PC could take the only connection.</summary>
        static NamedPipeServerStream Pipe(string name, params System.Security.Principal.SecurityIdentifier[] others)
        {
            var allow = new PipeSecurity(); using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
            foreach (var who in others.Prepend(me.User!)) allow.AddAccessRule(new PipeAccessRule(who, PipeAccessRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
            return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, allow);
        }

        static async Task<Client> ConnectAsync(NamedPipeServerStream pipe, int? expected, string what)
        {
            using var cts = new CancellationTokenSource(20000);
            try { await pipe.WaitForConnectionAsync(cts.Token); }
            catch (OperationCanceledException) { pipe.Dispose(); throw new Exception($"the {what} did not start within 20 s"); }
            Native.GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out uint pid);
            if (pid != expected) { pipe.Dispose(); throw new Exception($"an unexpected process answered instead of the {what}"); }
            return new Client(pipe, what);
        }

        async Task ReadAsync()
        {
            try
            {
                using var rd = new StreamReader(_pipe, Encoding.UTF8);
                while (await rd.ReadLineAsync() is { } line)
                {
                    var r = JsonSerializer.Deserialize<Reply>(line)!;
                    if (!_open.TryGetValue(r.Id, out var o)) continue;
                    if (r.Kind == "progress")
                    {
                        // A mistake in showing progress must not end this loop: that closes the pipe, and the admin half with it.
                        try { o.Progress?.Invoke(r.Data!.Value.Deserialize<Prog>()!); } catch (Exception e) { Log.Write($"progress: {e}"); }
                        continue;
                    }
                    _open.TryRemove(r.Id, out _);
                    if (r.Kind == "error") o.Done.TrySetException(new Exception(r.Error)); else o.Done.TrySetResult(r.Data);
                }
            }
            catch (Exception e) { Log.Write($"pipe of the {_name}: {e.Message}"); }
            foreach (var o in _open.Values) o.Done.TrySetException(new Exception($"the {_name} stopped"));
        }

        public async Task<T> CallAsync<T>(string op, object? arg = null, Action<Prog>? progress = null, CancellationToken stop = default)
        {
            int id = Interlocked.Increment(ref _next);
            var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _open[id] = (tcs, progress);
            string line = JsonSerializer.Serialize(new Msg(id, op, JsonSerializer.SerializeToElement(arg)));
            // Checked under the lock: a stop is either seen here, or its own message goes out after this one. It can never be sent first.
            lock (_gate)
            {
                if (stop.IsCancellationRequested) { _open.TryRemove(id, out _); throw new OperationCanceledException(stop); }
                _wr.WriteLine(line);
            }
            var r = await tcs.Task;
            return r is { } e ? e.Deserialize<T>()! : default!;
        }

        public void Dispose() { try { _pipe.Dispose(); } catch { } }
    }
}
