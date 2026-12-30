using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace WinomaUpdate;

/// <summary>A command-line tool that winget does not manage and that has an update command of its own, such as Claude Code. See README.md, "tools".</summary>
record ToolRule
{
    public string Exe { get; init; } = "";                      // not there = not installed this way, so nothing is shown
    public List<string>? Version { get; init; }                 // "--version" when not given
    public List<string>? Update { get; init; }                  // "update" when not given; must exit with 0 when there is nothing new, and check that first unless "latest" is given
    public string? Updater { get; init; }                       // the program that updates it, when that is not the tool itself: a path, or a name on PATH
    public List<string>? Latest { get; init; }                  // makes the updater print the newest version, for one that would install the same version again
    public string? Skip { get; init; }
}

/// <summary>Runs such a tool, always as the normal user. Copies that are in use keep running: these updaters put the new version beside them.</summary>
static partial class OwnUpdater
{
    [GeneratedRegex(@"\d+(\.\d+)+")] private static partial Regex Number();
    [GeneratedRegex(@"\x1B\[[0-9;]*[DGJK]|\r")] private static partial Regex Redraw();       // a spinner drawing over its own line
    [GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]")] private static partial Regex Colours();

    /// <summary>What to run for the update. A bare name is looked up on PATH only: Windows itself would try the current folder first.</summary>
    public static string Updater(ToolRule t)
    {
        if (t.Updater is not { Length: > 0 } u) return t.Exe;
        u = Environment.ExpandEnvironmentVariables(u); return Path.IsPathFullyQualified(u) ? u : OnPath(u);
    }

    public static string OnPath(string u)
    {
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(Path.IsPathFullyQualified).Select(d => Path.Combine(d, u)).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException($"{u} is not on PATH");
    }

    /// <summary>Its version, or "" when it does not answer.</summary>
    public static Task<string> VersionAsync(ToolRule t) => VersionAsync(t.Exe, t.Version ?? ["--version"]);
    /// <summary>The newest version there is, or "" when the tool has no such question or gets no answer: then its update is simply run.</summary>
    public static async Task<string> LatestAsync(ToolRule t) => t.Latest == null ? "" : await VersionAsync(Updater(t), t.Latest);
    static async Task<string> VersionAsync(string exe, List<string> args)
    {
        string text = ""; var (code, _) = await RunAsync(exe, args, TimeSpan.FromSeconds(30), l => text += l + "\n");
        return code == 0 && Number().Match(text) is { Success: true } m ? m.Value : "";
    }

    /// <summary>What a person would see of the line in the end: no colours, no frame or tick in front, only the last state of a spinner.</summary>
    public static string Clean(string raw)
    {
        string s = Redraw().Split(raw).Select(x => Colours().Replace(x, "").Trim()).LastOrDefault(x => x.Any(char.IsLetterOrDigit)) ?? "";
        int at = 0; while (at < s.Length && !char.IsLetterOrDigit(s[at]) && s[at] is not ('"' or '\'' or '(' or '/' or '-')) at++;
        return s[at..];
    }

    /// <summary>Exit code and the last line it printed.</summary>
    public static async Task<(int Code, string Last)> RunAsync(string exe, List<string> args, TimeSpan limit, Action<string> line)
    {
        if (await AsUser.HalfAsync() is { } normal)
        {
            var r = await normal.CallAsync<Worker.RunResult>("userRun", new Worker.RunArg(exe, args, limit.TotalSeconds), p => line(p.Phase));
            return (r.Code, r.Last);
        }
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!; p.StandardInput.Close();
        string last = ""; var gate = new Lock();
        async Task Read(StreamReader r)
        {
            while (await r.ReadLineAsync() is { } raw)
                if (Clean(raw) is { Length: > 0 } s) lock (gate) { last = s; line(s); }
        }
        var read = Task.WhenAll(Read(p.StandardOutput), Read(p.StandardError));
        using var cts = new CancellationTokenSource(limit);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (-1, $"no answer within {limit.TotalMinutes:0.#} min"); }
        await Task.WhenAny(read, Task.Delay(2000));     // a helper it left running may still hold the output open
        return (p.ExitCode, last);
    }
}
