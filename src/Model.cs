using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace WinomaUpdate;

/// <summary>One pending app update found by winget.</summary>
record AppUpdate
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string From { get; init; }
    public required string To { get; init; }
    public required string Source { get; init; }
    public string InstallerType { get; init; } = "";
    public string NextType { get; init; } = "";     // type of the installer about to run
    public bool NeedsAdmin { get; init; }
    /// <summary>Installed in the system lane: it needs admin rights itself, or its rule has services to put back, which only an administrator can.</summary>
    [JsonIgnore] public bool WantsAdmin => NeedsAdmin || Rule.Services.Count > 0;
    [JsonIgnore] public bool CanPreload => Source is not ("msstore" or Office.Source);     // winget can download it ahead of time
    [JsonIgnore] public bool UsesMsi => NextType is "Msi" or "Wix" or "Burn";
    public List<string> Folders { get; init; } = [];
    public List<string> Families { get; init; } = [];
    public List<string> Processes { get; init; } = [];     // process names, when the folder says too much
    [JsonIgnore] public Rule Rule { get; set; } = new();
    [JsonIgnore] public bool IsMsix => InstallerType.Equals("msix", StringComparison.OrdinalIgnoreCase) || Families.Count > 0;
    /// <summary>
    /// Ask the open app to close before its update. MSIX cannot replace a running app, Nullsoft installers kill it without
    /// asking, and MSI can spend minutes waiting on locked files.
    /// </summary>
    [JsonIgnore] public bool CloseFirst => !Rule.KeepOpen && !Rule.SelfClosing;
}

/// <summary>Per-package behaviour. Everything is optional; see README.md, "Settings".</summary>
record Rule
{
    public string? Skip { get; init; }              // reason: never update this one here
    public bool Show { get; init; }                 // list it even when it is already up to date
    public int Order { get; init; }                 // higher = later
    public bool KeepOpen { get; init; }             // installs fine underneath the running app
    public bool SelfClosing { get; init; }          // its installer closes and restarts the running app properly by itself
    public List<string> Busy { get; init; } = [];   // child processes that mean "in use"; "*" = anything but a shell
    public List<string> SkipWhile { get; init; } = [];  // don't try while these run
    public List<string> Processes { get; init; } = [];  // process names, when the install folder is not registered
    public List<string> Watch { get; init; } = [];      // install folders to show progress from, when none is registered
    public List<string> Preserve { get; init; } = [];   // files the installer deletes; put back afterwards
    public List<string> Services { get; init; } = [];   // keep start type and state across the update
}

record HostRule
{
    public bool Drivers { get; init; }              // install drivers and firmware from Windows Update
    public bool Optional { get; init; }             // install optional and preview updates too
}

record Rules
{
    public Dictionary<string, Rule> Packages { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, HostRule> Hosts { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ToolRule> Tools { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public Rule For(string id) => Packages.TryGetValue(id, out var r) ? r : new();
    public HostRule Host => Hosts.TryGetValue(Environment.MachineName, out var h) ? h
        : Hosts.TryGetValue("*", out var any) ? any
        : Hosts.TryGetValue("default", out var def) ? def : new();

    /// <param name="mine">Your own settings file; the usual one when not given.</param>
    public static (Rules, string) Load(string? mine = null)
    {
        // The defaults (rules.json in the source) are part of the program: they cannot go missing, and nobody edits a file the next install replaces.
        using var s = new StreamReader(typeof(Rules).Assembly.GetManifestResourceStream("rules.json")!);
        var rules = Read("the built-in rules", s.ReadToEnd(), new());
        if (mine == null && File.Exists(Paths.InstallPrefs))
        {
            try
            {
                if (JsonSerializer.Deserialize<HostRule>(File.ReadAllText(Paths.InstallPrefs), Json.Settings) is { } chosen)
                {
                    var hosts = new Dictionary<string, HostRule>(rules.Hosts, StringComparer.OrdinalIgnoreCase) { ["*"] = chosen };
                    rules = rules with { Hosts = hosts };
                }
            }
            catch { }
        }
        mine ??= Paths.Settings;
        return File.Exists(mine) ? (Read(mine, File.ReadAllText(mine), rules), $"built-in + {mine}") : (rules, "built-in");
    }

    /// <summary>What the file looks like. Apps, hosts and tools stay as written, because only what is there may change the built-in one.</summary>
    record Written([property: JsonPropertyName("$schema")] string? Schema, Dictionary<string, JsonElement>? Packages, Dictionary<string, JsonElement>? Hosts, Dictionary<string, JsonElement>? Tools);

    static Rules Read(string file, string text, Rules known)
    {
        try
        {
            var w = JsonSerializer.Deserialize<Written>(text, Json.Settings) ?? new(null, null, null, null);
            var packages = new Dictionary<string, Rule>(known.Packages, StringComparer.OrdinalIgnoreCase);
            foreach (var (id, rule) in w.Packages ?? []) packages[id] = Expand(Over(packages.GetValueOrDefault(id) ?? new(), rule, id));
            var hosts = new Dictionary<string, HostRule>(known.Hosts, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, h) in w.Hosts ?? []) hosts[name] = Over(hosts.GetValueOrDefault(name) ?? hosts.GetValueOrDefault("*") ?? new(), h, name);
            var tools = new Dictionary<string, ToolRule>(known.Tools, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, t) in w.Tools ?? []) { var x = Over(tools.GetValueOrDefault(name) ?? new(), t, name); tools[name] = x with { Exe = Environment.ExpandEnvironmentVariables(x.Exe) }; }
            return new Rules { Packages = packages, Hosts = hosts, Tools = tools };
        }
        catch (JsonException e)
        {
            var name = System.Text.RegularExpressions.Regex.Match(e.Message, "^The JSON property '(.+?)' could not be mapped");      // .NET's words for a name that does not exist
            throw new InvalidDataException($"Could not read {file}: {(name.Success ? $"there is no setting called \"{name.Groups[1].Value}\"" : e.Message)}");
        }
    }

    /// <summary>
    /// A rule on top of the built-in one for the same app or tool: a setting it mentions replaces the built-in value, lists included, and the rest
    /// stays. null means as if it was never set. A name that does not exist is refused: with a mistyped "busy", an app in use would be closed.
    /// </summary>
    static T Over<T>(T known, JsonElement mine, string id) where T : new()
    {
        if (mine.ValueKind != JsonValueKind.Object) throw new JsonException($"the rule for {id} must be written as {{ ... }}");
        var all = JsonSerializer.SerializeToNode(known)!.AsObject(); var unset = JsonSerializer.SerializeToNode(new T())!.AsObject();
        foreach (var p in mine.EnumerateObject())
        {
            if (all.Select(x => x.Key).FirstOrDefault(k => k.Equals(p.Name, StringComparison.OrdinalIgnoreCase)) is not { } key)
                throw new JsonException($"the rule for {id} has \"{p.Name}\", which does not exist. There is: {string.Join(", ", all.Select(x => JsonNamingPolicy.CamelCase.ConvertName(x.Key)))}");
            all[key] = p.Value.ValueKind == JsonValueKind.Null ? unset[key]?.DeepClone() : JsonNode.Parse(p.Value.GetRawText());
        }
        try { return all.Deserialize<T>()!; } catch (JsonException e) { throw new JsonException($"the rule for {id}: {e.Message}"); }
    }

    static Rule Expand(Rule r)
    {
        static List<string> Each(List<string> l) => l.Select(Environment.ExpandEnvironmentVariables).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return r with { Busy = Each(r.Busy), SkipWhile = Each(r.SkipWhile), Processes = Each(r.Processes), Watch = Each(r.Watch), Preserve = Each(r.Preserve), Services = Each(r.Services) };
    }
}

record WuUpdate(string Id, string Title, string Kind, double SizeMb, bool Left, string Why = "");     // Left: listed but not installed, and why
record WuResult(string Id, string Title, bool Ok, bool Reboot, string Error);

/// <summary>Progress of one operation. Percent below 0 means "not reported".</summary>
record Prog(string Phase, double Percent = -1, long Done = 0, long Total = 0, string? Detail = null, Act? Act = null, List<WuItem>? Items = null);
/// <summary>State of one Windows update: waiting, done, failed, or its own percentage.</summary>
record WuItem(string Title, string State);
record Outcome(bool Ok, bool Reboot, bool InUse, string Error, bool Blocked = false);   // Blocked: another installer is running

static class Json
{
    /// <summary>Written by a person: comments and trailing commas are fine, a name that does not exist is not.</summary>
    public static readonly JsonSerializerOptions Settings = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
}

/// <summary>
/// The folder in the profile. settings.json is the user's and only ever read; everything else is the app's own. cache can be deleted at any
/// time, state cannot: it holds the updates that wait for their app to close.
/// </summary>
static class Paths
{
    public static readonly string Data =
#if DEBUG
        Environment.GetEnvironmentVariable("WU_DATA") ??      // tests leave the real folder alone
#endif
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "winoma-update");
    public static readonly string Settings = Path.Combine(Data, "settings.json");
    public static readonly string Logs = Path.Combine(Data, "logs");
    public static readonly string Cache = Path.Combine(Data, "cache");
    public static readonly string Downloads = Path.Combine(Cache, "downloads");
    public static readonly string Timings = Path.Combine(Cache, "timings.json");
    public static readonly string Prepared = Path.Combine(Cache, "prepared.json");
    public static readonly string Pins = Path.Combine(Cache, "pins.json");
    public static readonly string Scheduled = Path.Combine(Data, "state", "scheduled.json");
    public static readonly string InstallPrefs = Path.Combine(Data, "state", "install.json");

    /// <summary>The start of the name of an app's installer logs. The admin half gets the id over the pipe, so it must not lead to another folder.</summary>
    public static string InstallerLog(string id) => "installer-" + string.Concat(id.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
    /// <summary>As administrator nothing is written or deleted through a link that leads out of the user's profile.</summary>
    public static bool LogsSafe => !Environment.IsPrivilegedProcess || Native.InProfile(Logs);

    /// <summary>Before anything is read: makes the cache and state folders.</summary>
    static Paths()
    {
        try
        {
            Directory.CreateDirectory(Cache); Directory.CreateDirectory(Path.GetDirectoryName(Scheduled)!);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }      // each use of a file reports its own problem
    }
}

static class Ver
{
    public static readonly string Full = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(Ver).Assembly)?.InformationalVersion ?? "0.1.0";
    public static readonly string Short = Full.Split('+')[0];
}

static class Log
{
    static readonly Lock Gate = new();
    static StreamWriter? _w;
    public static string File { get; private set; } = "";

    public static void Open(string suffix = "", bool tidy = true)
    {
        Directory.CreateDirectory(Paths.Logs);
        if (!Paths.LogsSafe) return;
        if (tidy) foreach (var old in new DirectoryInfo(Paths.Logs).GetFiles("*.log").OrderByDescending(f => f.LastWriteTimeUtc).Skip(60)) try { old.Delete(); } catch { }
        File = Path.Combine(Paths.Logs, $"{DateTime.Now:yyyy-MM-dd_HHmmss}{suffix}.log");
        _w = new StreamWriter(new FileStream(File, FileMode.Create, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
    }
    public static void Write(string s) { lock (Gate) _w?.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {s}"); }
    public static void Close() { lock (Gate) { _w?.Dispose(); _w = null; } }
}
