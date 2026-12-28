using System.Reflection;

namespace VPanel.Web;

/// <summary>
/// Version and git commit of the running build, read from the assembly's informational version
/// (<c>1.2.3+&lt;commit&gt;</c>). The values are embedded at build time from <c>scripts/version.sh</c>.
/// </summary>
public sealed record AppVersion(string Version, string? Commit)
{
    private const string RepositoryUrl = "https://github.com/lockerbill/v-panel";

    public static AppVersion Current { get; } =
        Parse(typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    public string? ShortCommit => Commit is { Length: > 7 } c ? c[..7] : Commit;

    public string? CommitUrl => Commit is null ? null : $"{RepositoryUrl}/commit/{Commit}";

    /// <summary>Compact form for the UI, e.g. <c>v1.2.3 · 89cfcfb</c>.</summary>
    public string Display => Commit is null ? $"v{Version}" : $"v{Version} · {ShortCommit}";

    /// <summary>Full form reported to MCP clients, e.g. <c>1.2.3+89cfcfb2...</c>.</summary>
    public string Informational => Commit is null ? Version : $"{Version}+{Commit}";

    public static AppVersion Parse(string? informationalVersion)
    {
        if (string.IsNullOrWhiteSpace(informationalVersion)) return new AppVersion("0.0.0-dev", null);
        var parts = informationalVersion.Trim().Split('+', 2);
        return new AppVersion(parts[0], parts.Length == 2 && parts[1].Length > 0 ? parts[1] : null);
    }
}
