using System.Text.RegularExpressions;

namespace WinomaUpdate;

/// <summary>Short names and versions, so one line per item is enough.</summary>
static partial class Names
{
    [GeneratedRegex(@"KB\d+")] private static partial Regex Kb();
    [GeneratedRegex(@"Version ([\d.]+)")] private static partial Regex Ver();
    [GeneratedRegex(@"^(\d{4}-\d\d) ")] private static partial Regex Month();

    public static (string Name, string Version) Windows(string title)
    {
        string kb = Kb().Match(title).Value, ver = Ver().Match(title).Groups[1].Value, month = Month().Match(title).Groups[1].Value;
        string id = ver != "" ? ver : kb;
        if (title.Contains("Security Intelligence Update")) return ("Defender signatures", id);
        if (title.Contains("Defender") && title.Contains("platform")) return ("Defender platform", id);
        if (title.Contains("Malicious Software Removal")) return ("Malicious Software Removal Tool", id);
        string s = Regex.Replace(title, @"\([^)]*\)|\bKB\d+\b|for x64( Client|-based Systems)?|- Current Channel|^\d{4}-\d\d ", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim(' ', '-');
        if (s is "Update" or "Cumulative Update" or "Security Update" || s.StartsWith("Cumulative Update for Windows")) s = "Windows monthly update";
        return (s, month == "" ? id : $"{month}  {id}");
    }

    public static string App(string name)
    {
        name = Regex.Replace(name, @"\s*\((EXE|User|x64[^)]*|x86[^)]*|64-bit|Preview|Beta)\)|\s+x64$", "", RegexOptions.IgnoreCase);
        name = Regex.Replace(name, @"\s*-\s*Windows [\d.]+$|\s+[\d.]{5,}$", "").Trim();
        return name.StartsWith("Microsoft Visual Studio Code") ? "Visual Studio Code" : name;
    }

    public static string Versions(string from, string to) => from.Length + to.Length + 3 <= 32 ? $"{from} → {to}" : $"→ {to}";
}
