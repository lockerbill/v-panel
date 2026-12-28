using System.Text.RegularExpressions;

namespace VPanel.Infrastructure.Topology;

/// <summary>
/// Finds the hostnames a service is configured to talk to. Deliberately strict: "postgres" is a user, database and image name as
/// often as a host, so a plain word only counts in a variable whose name says it holds a host.
/// </summary>
public static partial class HostReferenceFinder
{
    // scheme://[user:password@]host[:port][,host[:port]...]
    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9+.\-]*://(?:[^\s/?#""']*@)?([^\s/?#;""'()]+)[^\s""']*")]
    private static partial Regex UrlRegex();

    // host:port as a separate word (not a path, a registry/image:tag or user:password@)
    [GeneratedRegex(@"(?<![\w.\-/:])([A-Za-z0-9][\w.\-]*):(\d{2,5})(?![\w.:@\-])")]
    private static partial Regex HostPortRegex();

    // ADO.NET / libpq style: Host=db;..., Server=tcp:db,1433;..., host=db port=5432
    [GeneratedRegex(@"(?:^|[;\s""'])(?:Host|Server|Data Source|Addr|Address|Network Address|Endpoint)\s*=\s*(?:tcp:)?([A-Za-z0-9][\w.\-]*)", RegexOptions.IgnoreCase)]
    private static partial Regex ConnectionStringRegex();

    [GeneratedRegex(@"^([A-Za-z0-9][\w.\-]*)(?::\d{1,5})?$")]
    private static partial Regex BareHostRegex();

    [GeneratedRegex(@"[^A-Za-z0-9]+")]
    private static partial Regex KeySeparatorRegex();

    private static readonly string[] HostKeyEndings =
        ["HOST", "HOSTS", "HOSTNAME", "SERVER", "SERVERS", "ADDR", "ADDRESS", "URL", "URLS", "URI", "ENDPOINT", "ENDPOINTS", "BROKER", "BROKERS", "UPSTREAM", "DSN"];

    private static readonly string[] ImageKeyEndings = ["IMAGE", "TAG", "VERSION"];

    /// <summary>Hosts in the value of an environment variable.</summary>
    public static IReadOnlySet<string> InVariable(string key, string value)
    {
        var words = KeySeparatorRegex().Split(key.ToUpperInvariant()).Where(w => w.Length > 0 && !w.All(char.IsAsciiDigit)).ToList();
        var last = words.LastOrDefault() ?? "";
        if (ImageKeyEndings.Any(last.EndsWith)) return new HashSet<string>();

        var hosts = Find(value);
        if (HostKeyEndings.Any(last.EndsWith) || words.Any(w => w.StartsWith("CONNECTIONSTRING", StringComparison.Ordinal)))
            foreach (var part in value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (BareHostRegex().Match(part) is { Success: true } m) hosts.Add(m.Groups[1].Value);
        return hosts;
    }

    /// <summary>Hosts in a command line: only URLs, host:port and connection strings.</summary>
    public static IReadOnlySet<string> InText(string text) => Find(text);

    private static HashSet<string> Find(string text)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Addresses inside a URL are read from its authority only, so its path and query cannot match the looser patterns below.
        var rest = UrlRegex().Replace(text, m =>
        {
            foreach (var part in m.Groups[1].Value.Split(','))
                if (BareHostRegex().Match(part) is { Success: true } host) hosts.Add(host.Groups[1].Value);
            return " ";
        });
        foreach (Match m in HostPortRegex().Matches(rest)) hosts.Add(m.Groups[1].Value);
        foreach (Match m in ConnectionStringRegex().Matches(rest)) hosts.Add(m.Groups[1].Value);
        return hosts;
    }
}
