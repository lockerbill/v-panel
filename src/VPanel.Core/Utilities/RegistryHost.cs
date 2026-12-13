using System.Globalization;
using System.Text.RegularExpressions;

namespace VPanel.Core.Utilities;

/// <summary>Container registry host names as docker uses them for logins (e.g. <c>ghcr.io</c>, <c>registry.local:5000</c>).</summary>
public static partial class RegistryHost
{
    /// <summary>Docker Hub. Its login key in docker's config.json is <c>https://index.docker.io/v1/</c>.</summary>
    public const string DockerHub = "docker.io";

    private static readonly string[] DockerHubAliases = ["index.docker.io", "index.docker.io/v1", "registry-1.docker.io"];

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*(?::(?<port>[0-9]{1,5}))?$")]
    private static partial Regex HostRegex();

    /// <summary>
    /// Accepts a host or <c>host:port</c>, optionally with an http(s) scheme and a trailing slash, in any case.
    /// Docker Hub aliases become <see cref="DockerHub"/>. Anything with a path (e.g. <c>ghcr.io/owner</c>) is rejected.
    /// </summary>
    public static bool TryNormalize(string? input, out string server)
    {
        server = "";
        if (string.IsNullOrWhiteSpace(input)) return false;
        var value = input.Trim().ToLowerInvariant();
        foreach (var scheme in (string[])["https://", "http://"])
            if (value.StartsWith(scheme, StringComparison.Ordinal)) { value = value[scheme.Length..]; break; }
        value = value.TrimEnd('/');
        if (DockerHubAliases.Contains(value)) value = DockerHub;

        if (value.Length is 0 or > 255) return false;
        var match = HostRegex().Match(value);
        if (!match.Success) return false;
        if (match.Groups["port"] is { Success: true } port &&
            int.Parse(port.Value, CultureInfo.InvariantCulture) is < 1 or > 65535) return false;
        server = value;
        return true;
    }
}
