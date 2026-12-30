using System.Diagnostics;
using System.Xml.Linq;
using Microsoft.Win32;

namespace WinomaUpdate;

/// <summary>
/// Microsoft 365 and Office (Click-to-Run). Neither Windows Update nor winget updates these: they come from Microsoft's Office servers
/// through Office's own client. Here they are one more app, with the same rules for open programs.
/// </summary>
static class Office
{
    public const string Id = "Microsoft.Office.ClickToRun", Source = "office";
    /// <summary>The programs people open. Office's folder also holds helpers without a window, which its updater handles itself.</summary>
    public static readonly List<string> Programs = ["WINWORD", "EXCEL", "POWERPNT", "OUTLOOK", "ONENOTE", "MSACCESS", "MSPUB", "VISIO", "WINPROJ", "lync"];
    /// <summary>Why the last check did not work, or null.</summary>
    public static string? Problem { get; private set; }

    static object? Value(string sub, string name)
    {
        using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var k = hive.OpenSubKey(@"SOFTWARE\Microsoft\Office\ClickToRun" + sub); return k?.GetValue(name);
    }
    static string Config(string name) => Value(@"\Configuration", name) as string ?? "";
    static string Client => Path.Combine(Config("ClientFolder"), "OfficeC2RClient.exe");
    static string Folder => Config("InstallationPath");
    public static Version? Installed => System.Version.TryParse(Config("VersionToReport"), out var v) && File.Exists(Client) ? v : null;

    /// <summary>Asks Microsoft which build this PC's update channel is on. A file of 12 KB; Office itself is not started.</summary>
    public static async Task<AppUpdate?> CheckAsync()
    {
        Problem = null;
        if (Installed is not { } have) return null;
        try
        {
            if (Config("UpdatesEnabled").Equals("False", StringComparison.OrdinalIgnoreCase)) { Log.Write("Office: its updates are switched off on this PC"); return null; }
            string channel = Config("UpdateChannel") is { Length: > 0 } c ? c : Config("CDNBaseUrl"); bool x86 = Config("Platform") == "x86";
            if (channel.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) channel = "https://" + channel[7..];
            if (!channel.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) { Log.Write($"Office: updates come from {channel}, left to Office itself"); return null; }
            string dir = Path.Combine(Path.GetTempPath(), $"winoma-update-office-{Environment.ProcessId}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                string cab = Path.Combine(dir, "v.cab"), xml = Path.Combine(dir, "VersionDescriptor.xml");
                using (var web = new HttpClient { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1 << 20 }) await File.WriteAllBytesAsync(cab, await web.GetByteArrayAsync($"{channel.TrimEnd('/')}/Office/Data/{(x86 ? "v32" : "v64")}.cab"));
                var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "expand.exe")) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
                foreach (var a in new[] { cab, "-F:VersionDescriptor.xml", dir }) psi.ArgumentList.Add(a);
                using (var p = Process.Start(psi)!) { await p.StandardOutput.ReadToEndAsync(); await p.WaitForExitAsync(); }
                // Not "Build": that one is a fixed old version for Windows 7.
                string next = (string?)XDocument.Load(xml).Root?.Element("Available")?.Attribute(x86 ? "I320Version" : "I640Version") ?? "";
                if (!System.Version.TryParse(next, out var to)) throw new InvalidDataException("no version in Microsoft's answer");
                Log.Write($"Office: installed {have}, offered {to}");
                return to <= have ? null : new AppUpdate
                {
                    Id = Id, Name = "Microsoft 365", From = have.ToString(), To = to.ToString(), Source = Source, InstallerType = "clicktorun", NeedsAdmin = true, Processes = Programs,
                };
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
        catch (Exception e) { Problem = e.Message; Log.Write($"Office: {e.Message}"); return null; }
    }

    /// <summary>
    /// Has Office update itself. Its client hands the work to a service and leaves, so the end is read from what the service records.
    /// Never forces Office programs to close: a document with unsaved work would be lost.
    /// </summary>
    public static async Task<Outcome> UpdateAsync(string target, Action<Prog> toScreen)
    {
        using var activity = new Activity(Id, "Microsoft 365", [Folder], toScreen);
        var to = System.Version.Parse(target); var clock = Stopwatch.StartNew(); double quiet = 0; string shown = "";
        activity.Progress(new("starting Office's updater"));
        var psi = new ProcessStartInfo(Client) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "/update", "user", "updatepromptuser=false", "forceappshutdown=false", "displaylevel=false" }) psi.ArgumentList.Add(a);
        using (Process.Start(psi)) { }
        while (clock.Elapsed < TimeSpan.FromMinutes(90))
        {
            await Task.Delay(1000);
            var (step, running) = State();
            if (step != shown) { shown = step; Log.Write($"Office {clock.Elapsed.TotalSeconds:0}s: {step}, version {Installed}"); }
            activity.Progress(new(step));
            // The version changes minutes before Office is through: it still registers its programs. They must not be opened again until it is.
            if (running) { quiet = 0; continue; }
            if (Installed >= to && ++quiet >= 5) return new(true, false, false, "");
            if (Installed < to && ++quiet >= 45) break;     // it needs some seconds to start, and pauses between its steps
        }
        bool open = Native.Processes().Any(p => p.Session != 0 && Programs.Contains(p.Name, StringComparer.OrdinalIgnoreCase));
        string error = $"{Value(@"\Scenario\UPDATE", "LastUpdateError")}", result = $"{Value("", "LastScenarioResult")}";
        Log.Write($"Office: not updated after {clock.Elapsed.TotalSeconds:0}s, version {Installed}, result {result}, error {error}, ready {Value(@"\Updates", "UpdatesReadyToApply")}, programs open {open}");
        return new(false, false, open, open ? "an Office program is open" : error is not ("" or "0") ? $"Office reports error {error}" : clock.Elapsed.TotalMinutes >= 90 ? "Office took longer than 90 minutes" : "Office did not install it");
    }

    static (string Step, bool Running) State()
    {
        string scenario = $"{Value("", "ExecutingScenario")}";
        var tasks = new List<(string Name, string State)>();
        using (var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var k = hive.OpenSubKey(@"SOFTWARE\Microsoft\Office\ClickToRun\Scenario\UPDATE\TasksState"))
            foreach (var n in k?.GetValueNames() ?? []) tasks.Add((n.Split(':')[0], $"{k!.GetValue(n)}"));
        var now = tasks.LastOrDefault(t => t.State.Contains("EXECUTING") && t.Name is not ("SCENARIO" or "BRANCH" or "GROUP"));
        bool client = Native.Processes().Any(p => p.Name.Equals("OfficeC2RClient", StringComparison.OrdinalIgnoreCase));
        string step = now.Name switch
        {
            null => scenario != "" ? "Office is updating" : "waiting for Office's updater",
            "UPDATEDETECTION" => "looking for the new version", "UPDATECLIENTDOWNLOAD" => "downloading Office's own updater", "UPDATEDOWNLOAD" or "STREAM" => "downloading", "UPDATEAPPLY" or "APPLY" => "applying the update", "UPDATEFINALIZE" or "FINALIZE" => "finishing", "INTEGRATE_UPDATE" => "registering the Office programs",
            var other => other.ToLowerInvariant(),
        };
        return (step, scenario != "" || now.Name != null || client);
    }
}
