using System.Text;
using System.Text.Json;
using VPanel.Core.Domain;
using VPanel.Core.Utilities;

namespace VPanel.Infrastructure.Docker;

/// <summary>
/// The docker CLI config file (<c>{DataDir}/docker/config.json</c>) generated from the registry logins saved in v-panel.
/// <see cref="DockerCli"/> points <c>DOCKER_CONFIG</c> at its folder when the file exists. The database is the source of
/// truth: the file is rewritten on every change and at startup. Docker needs the logins readable (base64, not encrypted),
/// so the file and its folder are owner-only.
/// </summary>
public static class DockerAuthFile
{
    private const string FileName = "config.json";
    private const string DockerHubKey = "https://index.docker.io/v1/";
    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode OwnerOnlyDir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public static string DirFor(string dataDir) => Path.Combine(dataDir, "docker");

    public static string PathFor(string dataDir) => Path.Combine(DirFor(dataDir), FileName);

    public static string Render(IEnumerable<RegistryCredential> credentials)
    {
        var auths = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var c in credentials)
        {
            var key = c.Server == RegistryHost.DockerHub ? DockerHubKey : c.Server;
            auths[key] = new { auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{c.Username}:{c.Password}")) };
        }
        return JsonSerializer.Serialize(new { auths }, new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Replaces the file atomically; deletes it when there are no credentials.</summary>
    public static void Write(string dataDir, IReadOnlyCollection<RegistryCredential> credentials)
    {
        var path = PathFor(dataDir);
        if (credentials.Count == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }

        var dir = DirFor(dataDir);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
        else
        {
            Directory.CreateDirectory(dir, OwnerOnlyDir);
            File.SetUnixFileMode(dir, OwnerOnlyDir); // the folder may already exist with wider permissions
        }

        var temp = Path.Combine(dir, $".{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerOnlyFile; // owner-only from creation, never chmod'ed later
            using (var stream = new FileStream(temp, options))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(Render(credentials));
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch { /* best effort */ }
            throw;
        }
    }
}
