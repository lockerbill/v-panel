using System.Text;
using System.Text.Json;
using VPanel.Core.Domain;
using VPanel.Infrastructure.Docker;

namespace VPanel.Tests.Engine;

public sealed class DockerAuthFileTests : IDisposable
{
    private readonly string _dataDir = Directory.CreateTempSubdirectory("vpanel-auth-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dataDir, true); } catch { /* best effort */ }
    }

    [Fact]
    public void Renders_docker_config_format()
    {
        var json = DockerAuthFile.Render([
            new RegistryCredential { Server = "ghcr.io", Username = "bob", Password = "fake-token" },
            new RegistryCredential { Server = "docker.io", Username = "bob", Password = "p:w" }]);
        var auths = JsonDocument.Parse(json).RootElement.GetProperty("auths");
        Assert.Equal("bob:fake-token", Decode(auths.GetProperty("ghcr.io")));
        Assert.Equal("bob:p:w", Decode(auths.GetProperty("https://index.docker.io/v1/")));
        Assert.False(auths.TryGetProperty("docker.io", out _));
    }

    [Fact]
    public void Paths_are_under_the_data_dir()
    {
        Assert.Equal(Path.Combine(_dataDir, "docker"), DockerAuthFile.DirFor(_dataDir));
        Assert.Equal(Path.Combine(_dataDir, "docker", "config.json"), DockerAuthFile.PathFor(_dataDir));
    }

    [Fact]
    public void Write_is_owner_only_on_unix()
    {
        DockerAuthFile.Write(_dataDir, [new RegistryCredential { Server = "ghcr.io", Username = "bob", Password = "fake-token" }]);
        // Rewriting replaces the file in place.
        DockerAuthFile.Write(_dataDir, [new RegistryCredential { Server = "ghcr.io", Username = "bob", Password = "fake-token-2" }]);

        var path = DockerAuthFile.PathFor(_dataDir);
        var auths = JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("auths");
        Assert.Equal("bob:fake-token-2", Decode(auths.GetProperty("ghcr.io")));
        Assert.Equal(["config.json"], Directory.GetFiles(DockerAuthFile.DirFor(_dataDir)).Select(Path.GetFileName));

        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(DockerAuthFile.DirFor(_dataDir)));
    }

    [Fact]
    public void Write_tightens_an_existing_folder_on_unix()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(DockerAuthFile.DirFor(_dataDir));
        File.SetUnixFileMode(DockerAuthFile.DirFor(_dataDir), (UnixFileMode)0b111_101_101);
        DockerAuthFile.Write(_dataDir, [new RegistryCredential { Server = "ghcr.io", Username = "bob", Password = "fake-token" }]);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(DockerAuthFile.DirFor(_dataDir)));
    }

    [Fact]
    public void Write_with_no_credentials_deletes_the_file()
    {
        DockerAuthFile.Write(_dataDir, [new RegistryCredential { Server = "ghcr.io", Username = "bob", Password = "fake-token" }]);
        Assert.True(File.Exists(DockerAuthFile.PathFor(_dataDir)));

        DockerAuthFile.Write(_dataDir, []);
        Assert.False(File.Exists(DockerAuthFile.PathFor(_dataDir)));
        DockerAuthFile.Write(_dataDir, []); // nothing to delete: no error
    }

    internal static string Decode(JsonElement e) =>
        Encoding.UTF8.GetString(Convert.FromBase64String(e.GetProperty("auth").GetString()!));
}
