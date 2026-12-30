namespace WinomaUpdate;

/// <summary>
/// The command line. Anything not known here is refused: a mistyped --dry-run must never turn into a real update.
/// </summary>
sealed record Cli(Options Options, bool Hosted, bool Window, bool Help, bool Version, string? Error, string? DemoRun)
{
    public const int UsageError = 2, StoppedEarly = 130;

    public const string HelpText = """
        winoma-update              update Windows and every winget app
          --dry-run                only show what would be updated
          -y, --yes                no 10 second notice before open apps are closed
          --now                    apps in use: quit, update and reopen them instead of waiting
          --only <id,id>           only these apps (part of the winget id is enough)
          --fresh                  ask Microsoft again instead of using a search from the last 6 hours
          --no-windows --no-apps
          --window                 open in a separate classic console window
          --prepare                search and download ahead of time, install nothing (the scheduled task does this)
          -V, --version            show the version
          -h, --help               show this

        Esc or Ctrl+C stops after the current install.
        Exit code: 0 success, 1 something failed, 2 wrong option, 130 stopped early.
        """;

    public static Cli Parse(string[] args)
    {
        bool dry = false, yes = false, noWindows = false, noApps = false, now = false, fresh = false, hosted = false, window = false, help = false, version = false;
        string? error = null, selfTest = null, demo = null; List<string> only = [];
        for (int i = 0; i < args.Length && error == null; i++)
        {
            // --name=value is the same as --name value
            int eq = args[i].StartsWith("--") ? args[i].IndexOf('=') : -1; bool valueUsed = false;
            string name = eq < 0 ? args[i] : args[i][..eq]; string? given = eq < 0 ? null : args[i][(eq + 1)..];
            string Value(string what)
            {
                valueUsed = true;
                string v = given ?? (i + 1 < args.Length && !args[i + 1].StartsWith('-') ? args[++i] : "");
                if (v.Trim(' ', ',') == "") error = $"{name} needs {what}";
                return v;
            }
            switch (name)
            {
                case "--dry-run": dry = true; break;
                case "--yes" or "-y": yes = true; break;
                case "--now": now = true; break;
                case "--fresh": fresh = true; break;
                case "--no-windows": noWindows = true; break;
                case "--no-apps": noApps = true; break;
                case "--only": only.AddRange(Value("part of a winget id, for example: --only firefox").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); break;
                case "--window": window = true; break;
                case "--hosted": hosted = true; break;                              // the Start Menu shortcut: this window is ours
                case "--wu-selftest": selfTest = Value("a search"); break;
                case "--help" or "-h" or "-?" or "/?": help = true; break;
                case "--version" or "-V": version = true; break;
                case "--prepare" or "--later" or "--worker" or "--install-setup" or "--uninstall-cleanup" or "--no-task": error = $"{name} cannot be combined with other options"; break;      // alone they never get here
#if DEBUG
                case "--demo-run": demo = Value("a scene"); break;
#endif
                default: error = $"unknown option: {args[i]}"; break;
            }
            if (given != null && !valueUsed) error ??= $"{name} takes no value";
        }
        return new(new(dry, yes, noWindows, noApps, selfTest, only, now, fresh), hosted, window, help, version, error, demo);
    }
}
