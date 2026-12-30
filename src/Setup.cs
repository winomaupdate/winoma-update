using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace WinomaUpdate;

/// <summary>
/// Per-user environment setup and cleanup run by the packaged installer (--install-setup / --uninstall-cleanup).
/// Kept inside the app so the installer never has to spawn PowerShell.
/// </summary>
static class Setup
{
    const string TaskName = "Winoma Update Prepare";
    const string RunOnceSubKey = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    const string LaterStopEvent = @"Local\winoma-update-later-stop";
    const string PrepareStopEvent = @"Local\winoma-update-prepare-stop";

    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint SendMessageTimeoutW(nint hWnd, uint msg, nuint wParam, string lParam, uint flags, uint timeout, out nuint result);

    /// <summary>Adds the install folder to user PATH, saves opt-in installer choices, optionally registers the background pre-fetch task, and resumes scheduled updates.</summary>
    public static int Install(string[] flags)
    {
        string exe = Environment.ProcessPath!;
        string dest = Path.GetDirectoryName(exe)!.TrimEnd('\\');
        string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "winoma-update");
        string stateDir = Path.Combine(data, "state");
        string prefsFile = Path.Combine(stateDir, "install.json");

        bool registerTask = flags.Contains("--task") && !flags.Contains("--no-task");
        bool optional = flags.Contains("--optional");
        bool drivers = flags.Contains("--drivers");

        try { Log.Open("-setup", tidy: false); Log.Write($"install-setup: flags=[{string.Join(' ', flags)}] dest={dest}"); } catch { }

        UpdateUserPath(dest, remove: false);

        // Save installer-selected host defaults in state\install.json without ever touching the user's own settings.json.
        try
        {
            if (optional || drivers)
            {
                Directory.CreateDirectory(stateDir);
                var json = JsonSerializer.Serialize(new { drivers, optional }, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(prefsFile, json);
            }
            else if (File.Exists(prefsFile))
            {
                File.Delete(prefsFile);
            }
        }
        catch (Exception e) { Log.Write($"install.json: {e.Message}"); }

        if (registerTask) RegisterPrepareTask(exe);
        else StopAndRemovePrepareTask();

        if (File.Exists(Path.Combine(stateDir, "scheduled.json")))
        {
            try { Later.Schedule(Later.Load()); AsUser.TakeBack([]); } catch (Exception e) { Log.Write($"resume later: {e.Message}"); }
        }
        return 0;
    }

    /// <summary>Removes the scheduled task, PATH entry, RunOnce entry, winget downloader override, and app data (keeping settings.json).</summary>
    public static int Uninstall()
    {
        string exe = Environment.ProcessPath!;
        string dest = Path.GetDirectoryName(exe)!.TrimEnd('\\');
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string data = Path.Combine(localAppData, "winoma-update");

        StopAndRemovePrepareTask();
        StopBackgroundWatchers(dest);

        try
        {
            using var ro = Registry.CurrentUser.OpenSubKey(RunOnceSubKey, writable: true);
            ro?.DeleteValue("WinomaUpdate", throwOnMissingValue: false);
        }
        catch { }

        UpdateUserPath(dest, remove: true);
        RestoreWingetSettings(localAppData);

        // Remove any pre-downloaded installers Winoma Update placed in %TEMP%\WinGet, plus any legacy .NET single-file extraction folder.
        try
        {
            string prepFile = Path.Combine(data, "cache", "prepared.json");
            if (File.Exists(prepFile) && JsonSerializer.Deserialize<PreparedState>(File.ReadAllText(prepFile)) is { } st)
                foreach (var a in st.Apps) Prepared.DeleteFile(a.File);
        }
        catch { }
        try
        {
            string dotNetTemp = Path.Combine(Path.GetTempPath(), ".net", "winoma-update");
            if (Directory.Exists(dotNetTemp)) Directory.Delete(dotNetTemp, recursive: true);
        }
        catch { }

        // Delete logs, cache and state while keeping the user's own settings.json.
        if (Directory.Exists(data))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(data))
            {
                string name = Path.GetFileName(entry);
                if (name.Equals("settings.json", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                    else File.Delete(entry);
                }
                catch { }
            }
            try { if (!Directory.EnumerateFileSystemEntries(data).Any()) Directory.Delete(data); } catch { }
        }

        return 0;
    }

    static void UpdateUserPath(string entry, bool remove)
    {
        static string Norm(string p) => Environment.ExpandEnvironmentVariables(p).Trim().TrimEnd('\\');
        string target = Norm(entry);
        bool changed = false;

        using (var key = Registry.CurrentUser.CreateSubKey("Environment"))
        {
            var kind = RegistryValueKind.ExpandString;
            try { kind = key.GetValueKind("Path"); } catch { }
            string raw = key.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
            var parts = raw.Split(';', StringSplitOptions.RemoveEmptyEntries).Where(p => p.Trim() != "").ToList();
            bool has = parts.Any(p => Norm(p).Equals(target, StringComparison.OrdinalIgnoreCase));

            if (remove)
            {
                if (has) { parts = parts.Where(p => !Norm(p).Equals(target, StringComparison.OrdinalIgnoreCase)).ToList(); changed = true; }
            }
            else if (!has)
            {
                parts.Add(entry);
                changed = true;
            }

            if (changed) key.SetValue("Path", string.Join(";", parts), kind);
        }

        if (changed) SendMessageTimeoutW(-1, 0x001A /* WM_SETTINGCHANGE */, 0, "Environment", 2 /* SMTO_ABORTIFHUNG */, 1000, out _);
    }

    static void RegisterPrepareTask(string exe)
    {
        try
        {
            if (Type.GetTypeFromProgID("Schedule.Service") is not { } t || Activator.CreateInstance(t) is not { } obj) return;
            dynamic svc = obj;
            svc.Connect(null, null, null, null);
            dynamic td = svc.NewTask(0);
            td.RegistrationInfo.Description = "Searches for updates and downloads app installers ahead of time. Installs nothing.";
            td.Principal.LogonType = 3; // TASK_LOGON_INTERACTIVE_TOKEN
            td.Principal.RunLevel = 0;  // TASK_RUNLEVEL_LUA

            dynamic t1 = td.Triggers.Create(1); // TASK_TRIGGER_TIME
            t1.StartBoundary = DateTime.Now.AddMinutes(2).ToString("yyyy-MM-dd'T'HH:mm:ss");
            t1.Repetition.Interval = "PT4H";
            t1.Enabled = true;

            dynamic t2 = td.Triggers.Create(9); // TASK_TRIGGER_LOGON
            using (var me = System.Security.Principal.WindowsIdentity.GetCurrent()) t2.UserId = me.Name;
            t2.Delay = "PT1M";
            t2.Enabled = true;

            // Event 1 = resume from sleep/hibernation, 507 = resume from Modern Standby.
            dynamic t3 = td.Triggers.Create(0); // TASK_TRIGGER_EVENT
            t3.Subscription = "<QueryList><Query Id='0' Path='System'><Select Path='System'>*[System[Provider[@Name='Microsoft-Windows-Power-Troubleshooter'] and EventID=1]]</Select><Select Path='System'>*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=507]]</Select></Query></QueryList>";
            t3.Delay = "PT45S";
            t3.Enabled = true;

            dynamic act = td.Actions.Create(0); // TASK_ACTION_EXEC
            act.Path = Native.System32("conhost.exe");
            act.Arguments = $"--headless \"{exe}\" --prepare";

            td.Settings.DisallowStartIfOnBatteries = false;
            td.Settings.StopIfGoingOnBatteries = false;
            td.Settings.StartWhenAvailable = true;
            td.Settings.RunOnlyIfNetworkAvailable = true;
            td.Settings.ExecutionTimeLimit = "PT20M";
            td.Settings.Priority = 8;
            td.Settings.MultipleInstances = 2; // TASK_INSTANCES_IGNORE_NEW
            td.Settings.Enabled = true;

            dynamic folder = svc.GetFolder("\\");
            folder.RegisterTaskDefinition(TaskName, td, 6 /* CREATE_OR_UPDATE */, null, null, 3 /* INTERACTIVE_TOKEN */, null);
            Log.Write($"registered task '{TaskName}' (first run in 2m)");
        }
        catch (Exception e) { Log.Write($"register task: {e.Message}"); }
    }

    static void StopAndRemovePrepareTask()
    {
        try
        {
            if (Type.GetTypeFromProgID("Schedule.Service") is not { } t || Activator.CreateInstance(t) is not { } obj) return;
            dynamic svc = obj;
            svc.Connect(null, null, null, null);
            dynamic folder = svc.GetFolder("\\");
            try { folder.GetTask(TaskName).Stop(0); } catch { }
            try { folder.DeleteTask(TaskName, 0); } catch { }
        }
        catch { }
    }

    static void StopBackgroundWatchers(string dest)
    {
        foreach (var ev in new[] { LaterStopEvent, PrepareStopEvent })
            if (EventWaitHandle.TryOpenExisting(ev, out var stop))
                using (stop) stop.Set();

        int self = Environment.ProcessId;
        string prefix = dest + "\\";
        for (int i = 0; i < 40; i++)
        {
            bool other = Native.Processes().Any(p => p.Pid != self && p.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (!other) break;
            Thread.Sleep(250);
        }
    }

    static void RestoreWingetSettings(string localAppData)
    {
        string ws = Path.Combine(localAppData, @"Packages\Microsoft.DesktopAppInstaller_8wekyb3d8bbwe\LocalState\settings.json");
        string wb = ws + ".bak-winoma-update";
        try
        {
            if (File.Exists(wb) && File.Exists(ws) && Math.Abs((File.GetLastWriteTimeUtc(ws) - File.GetCreationTimeUtc(wb)).TotalSeconds) < 5)
            {
                File.Move(wb, ws, overwrite: true);
                return;
            }
            if (File.Exists(ws))
            {
                var docOpt = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
                if (JsonNode.Parse(File.ReadAllText(ws), documentOptions: docOpt) is JsonObject root
                    && root["network"] is JsonObject net
                    && net["downloader"]?.GetValue<string>() == "wininet")
                {
                    net.Remove("downloader");
                    if (net.Count == 0) root.Remove("network");
                    bool hasRealKeys = root.Any(kv => !kv.Key.Equals("$schema", StringComparison.OrdinalIgnoreCase));
                    if (hasRealKeys) File.WriteAllText(ws, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                    else File.Delete(ws);
                }
            }
            if (File.Exists(wb)) File.Delete(wb);
        }
        catch { }
    }
}
