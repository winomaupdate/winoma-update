using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace WinomaUpdate;

/// <summary>
/// Updates that had to wait because their app was in use. A windowless copy of the tool waits until the app is closed,
/// updates it and says so. It never closes an app itself. A RunOnce entry carries the list across sign-out and restart.
/// </summary>
static class Later
{
    static string ListFile => Paths.Scheduled;
    const string RunOnce = @"Software\Microsoft\Windows\CurrentVersion\RunOnce", Entry = "WinomaUpdate", StopEvent = @"Local\winoma-update-later-stop", OneOnly = @"Local\winoma-update-later";

    public static List<string> Load() { try { return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(ListFile)) ?? []; } catch { return []; } }

    static void Save(List<string> ids)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunOnce);
        if (ids.Count == 0) { try { File.Delete(ListFile); } catch { } k.DeleteValue(Entry, false); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(ListFile)!);
        File.WriteAllText(ListFile, JsonSerializer.Serialize(ids));
        // conhost --headless: no console window flashes up at sign-in.
        k.SetValue(Entry, $"\"{Native.System32("conhost.exe")}\" --headless \"{Environment.ProcessPath}\" --later");
    }

    /// <summary>A normal run takes over: the waiting copy stops, after the install it may be in the middle of.</summary>
    public static async Task TakeOverAsync()
    {
        if (!EventWaitHandle.TryOpenExisting(StopEvent, out var stop)) return;
        using (stop) stop.Set();
        for (int i = 0; i < 600 && Mutex.TryOpenExisting(OneOnly, out var m); i++) { m.Dispose(); await Task.Delay(500); }
    }

    /// <summary>Replaces the schedule and starts the waiting copy.</summary>
    public static void Schedule(List<string> ids)
    {
        Save(ids);
        if (ids.Count == 0) return;
        // It waits with normal rights, also when an administrator run started it. If that is not possible the RunOnce entry starts it at the next sign-in.
        AsUser.Start($"\"{Path.Combine(Environment.SystemDirectory, "conhost.exe")}\" --headless \"{Environment.ProcessPath}\" --later");
    }

    public static async Task<int> RunAsync(Rules rules)
    {
        using var one = AsUser.SharedMutex(true, OneOnly, out bool first);
        if (!first) return 0;
        using var stop = AsUser.SharedEvent(StopEvent);
        Log.Open("-later");
        var ids = Load();
        if (ids.Count == 0) return 0;
        Save(ids);      // Windows removed the RunOnce entry before starting this; put it back until the list is empty
        List<AppUpdate>? apps = null;
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try { apps = (await Winget.ScanAsync(true)).Where(a => ids.Contains(a.Id, StringComparer.OrdinalIgnoreCase)).ToList(); break; }
            catch (Exception e) { Log.Write($"scan: {e.Message}"); if (stop.WaitOne(60_000)) return 0; }     // no network yet after sign-in
        }
        if (apps == null) { Log.Write("winget cannot be reached; the list is kept for the next sign-in"); return 0; }
        foreach (var a in apps) a.Rule = rules.For(a.Id);
        Save(apps.Select(a => a.Id).ToList());
        Log.Write($"waiting for: {string.Join(", ", apps.Select(a => a.Id))}");
        while (apps.Count > 0)
        {
            var free = apps.FirstOrDefault(a => Apps.Blocker(a) == null);
            if (free == null)
            {
                // Sleep until a program that is in the way ends. One that may not be watched (it runs as admin) is looked at every 30 s.
                var exits = apps.Select(a => Apps.Blocker(a) is { } b ? Native.ExitOf(b.Pid) : null).ToList();
                var handles = exits.OfType<WaitHandle>().Take(60).Prepend(stop).ToArray();
                int hit = WaitHandle.WaitAny(handles, exits.Contains(null) ? 30_000 : 600_000);
                foreach (var h in handles.Skip(1)) h.Dispose();
                if (hit == 0) { Log.Write("a normal run took over"); return 0; }
                continue;
            }
            // Look twice: an app that is only restarting itself is not closed.
            if (stop.WaitOne(6000)) { Log.Write("a normal run took over"); return 0; }
            if (Apps.Blocker(free) != null) continue;
            if (free.WantsAdmin)
            {
                // An admin prompt out of nowhere is one nobody should get used to accepting. It stays on the list for the next run.
                Toast($"{free.Name} can be updated now", "It needs admin rights: open Winoma Update when it suits you.");
                Log.Write($"{free.Id} is free, left for the next run (needs admin)"); apps.Remove(free); continue;
            }
            if (!await UpdateAsync(free, stop)) continue;
            apps.Remove(free); Save(Load().Where(i => !i.Equals(free.Id, StringComparison.OrdinalIgnoreCase)).ToList());
        }
        return 0;
    }

    /// <summary>False when the app was opened again meanwhile and got in the way, or a normal run wants to take over: it stays on the list.</summary>
    static async Task<bool> UpdateAsync(AppUpdate a, WaitHandle stop)
    {
        Toast($"Updating {a.Name}", $"{a.From} → {a.To}. Give it a moment before you open it again.");
        var before = Native.Processes(); var clock = Stopwatch.StartNew(); Outcome o;
        try
        {
            o = await Winget.UpgradeAsync(a.Id, a.Name, a.Folders, a.Rule.Preserve, _ => { });
            for (int i = 0; o.Blocked && i < 60; i++) { if (stop.WaitOne(10_000)) return false; o = await Winget.UpgradeAsync(a.Id, a.Name, a.Folders, a.Rule.Preserve, _ => { }); }
            if (o.Ok && !a.IsMsix && (await Winget.StillPendingAsync([a])).Contains(a.Id)) o = new(false, false, false, "winget said done, but the version is unchanged");
        }
        catch (Exception e) { o = new(false, false, false, e.Message); }
        Log.Write($"{a.Id} {a.From} -> {a.To}: {(o.Ok ? "ok" : o.Error)} in {Runner.Secs(clock)}");
        if (!o.Ok && o.InUse && Apps.Blocker(a) != null) return false;
        await Apps.CloseOpenedAsync(a, before, DateTime.UtcNow, null);
        if (o.Ok) Toast($"{a.Name} is updated", $"Now on {a.To}.{(o.Reboot ? " It finishes at the next restart." : "")}");
        else Toast($"{a.Name} was not updated", o.Error + ". The next Winoma Update run tries again.");
        return true;
    }

    static void Toast(string title, string text)
    {
        try
        {
            const string id = "WinomaUpdate";
            using (var k = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{id}")) k.SetValue("DisplayName", "Winoma Update");
            var x = new XmlDocument();
            x.LoadXml($"<toast><visual><binding template='ToastGeneric'><text>{System.Security.SecurityElement.Escape(title)}</text><text>{System.Security.SecurityElement.Escape(text)}</text></binding></visual><audio silent='true'/></toast>");
            ToastNotificationManager.CreateToastNotifier(id).Show(new ToastNotification(x) { Tag = "update", ExpirationTime = DateTimeOffset.Now.AddHours(12) });
        }
        catch (Exception e) { Log.Write($"toast: {e.Message}"); }
    }
}
