using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VPanel.Core.Abstractions;
using VPanel.Infrastructure.Data;
using VPanel.Infrastructure.Docker;
using VPanel.Infrastructure.Seed;
using VPanel.Infrastructure.Services;
using VPanel.Tests.Engine;

namespace VPanel.Tests.Services;

public class RegistryCredentialServiceTests
{
    // Fake values only: never a real token.
    private const string FakeToken = "fake-token";

    [Fact]
    public async Task Password_is_encrypted_at_rest_and_trimmed()
    {
        await using var host = await ServiceTestHost.CreateAsync();
        var registries = host.Get<RegistryCredentialService>();

        var saved = await registries.SaveAsync("ghcr.io", " bob ", FakeToken + "\n", "admin");
        Assert.True(saved.Success, string.Join("; ", saved.Errors));
        Assert.Equal("bob", saved.Value!.Username);

        Assert.Equal(FakeToken, await StoredPasswordAsync(host));
        var raw = await RawPasswordAsync(host);
        Assert.StartsWith("dp1:", raw);
        Assert.DoesNotContain(FakeToken, raw);
    }

    [Fact]
    public async Task Saving_same_server_updates_the_row()
    {
        await using var host = await ServiceTestHost.CreateAsync();
        var registries = host.Get<RegistryCredentialService>();

        Assert.True((await registries.SaveAsync("ghcr.io", "bob", FakeToken, "admin")).Success);
        Assert.True((await registries.SaveAsync("https://GHCR.IO/", "alice", FakeToken + "-2", "admin")).Success);

        var row = Assert.Single(await registries.ListAsync());
        Assert.Equal("ghcr.io", row.Server);
        Assert.Equal("alice", row.Username);
        Assert.Equal(FakeToken + "-2", await StoredPasswordAsync(host));
    }

    [Fact]
    public async Task Blank_password_keeps_the_stored_one()
    {
        await using var host = await ServiceTestHost.CreateAsync();
        var registries = host.Get<RegistryCredentialService>();

        Assert.True((await registries.SaveAsync("ghcr.io", "bob", FakeToken, "admin")).Success);
        var updated = await registries.SaveAsync("ghcr.io", "alice", null, "admin");
        Assert.True(updated.Success, string.Join("; ", updated.Errors));
        Assert.True((await registries.SaveAsync("ghcr.io", "alice", "  ", "admin")).Success);

        Assert.Equal("alice", Assert.Single(await registries.ListAsync()).Username);
        Assert.Equal(FakeToken, await StoredPasswordAsync(host));
    }

    [Fact]
    public async Task Invalid_input_is_rejected()
    {
        await using var host = await ServiceTestHost.CreateAsync();
        var registries = host.Get<RegistryCredentialService>();

        Assert.False((await registries.SaveAsync("ghcr.io/lockerbill", "bob", FakeToken, "admin")).Success);
        Assert.False((await registries.SaveAsync("ghcr.io", "", FakeToken, "admin")).Success);
        Assert.False((await registries.SaveAsync("ghcr.io", "a:b", FakeToken, "admin")).Success);
        var noPassword = await registries.SaveAsync("ghcr.io", "bob", null, "admin");
        Assert.False(noPassword.Success);
        Assert.Contains("Password or token is required.", noPassword.Errors);

        Assert.Empty(await registries.ListAsync());
    }

    [Fact]
    public async Task Audit_has_no_password()
    {
        await using var host = await ServiceTestHost.CreateAsync();
        var registries = host.Get<RegistryCredentialService>();

        var saved = await registries.SaveAsync("ghcr.io", "bob", FakeToken, "admin");
        Assert.True((await registries.DeleteAsync(saved.Value!.Id, "admin")).Success);
        Assert.Empty(await registries.ListAsync());
        Assert.False((await registries.DeleteAsync(saved.Value.Id, "admin")).Success);

        var audit = await host.Get<AuditService>().RecentAsync();
        Assert.Contains(audit, a => a is { Action: "registry.save", Target: "ghcr.io" });
        Assert.Contains(audit, a => a is { Action: "registry.delete", Target: "ghcr.io" });
        Assert.DoesNotContain(audit, a => $"{a.User} {a.Action} {a.Target} {a.Detail}".Contains(FakeToken));
    }

    [Fact]
    public async Task Docker_commands_use_the_saved_login()
    {
        await using var host = await ServiceTestHost.CreateAsync();
        var registries = host.Get<RegistryCredentialService>();
        var docker = host.Get<DockerCli>();
        var dataDir = DataDir(host);

        Assert.Null((await RunMarkedAsync(host, docker, "before")).Environment);

        var saved = await registries.SaveAsync("ghcr.io", "bob", FakeToken, "admin");
        Assert.True(saved.Success, string.Join("; ", saved.Errors));
        Assert.True(File.Exists(DockerAuthFile.PathFor(dataDir)));
        var withLogin = await RunMarkedAsync(host, docker, "saved");
        Assert.Equal(DockerAuthFile.DirFor(dataDir), withLogin.Environment?["DOCKER_CONFIG"]);

        Assert.True((await registries.DeleteAsync(saved.Value!.Id, "admin")).Success);
        Assert.False(File.Exists(DockerAuthFile.PathFor(dataDir)));
        Assert.Null((await RunMarkedAsync(host, docker, "deleted")).Environment);

        Assert.DoesNotContain(host.Runner.CallsSnapshot(), c => c.Arguments.Any(a => a.Contains(FakeToken)));
    }

    [Fact]
    public async Task Startup_rebuilds_the_file()
    {
        await using var host = await ServiceTestHost.CreateAsync();
        Assert.True((await host.Get<RegistryCredentialService>().SaveAsync("ghcr.io", "bob", FakeToken, "admin")).Success);
        var path = DockerAuthFile.PathFor(DataDir(host));
        File.Delete(path);

        await VPanelInitializer.InitializeAsync(host.Services);

        Assert.Equal("bob:" + FakeToken, AuthFor(path, "ghcr.io"));
    }

    [Fact]
    public async Task Unreadable_password_does_not_break_startup()
    {
        await using var host = await ServiceTestHost.CreateAsync();
        var registries = host.Get<RegistryCredentialService>();
        Assert.True((await registries.SaveAsync("ghcr.io", "bob", FakeToken, "admin")).Success);
        Assert.True((await registries.SaveAsync("docker.io", "bob", FakeToken, "admin")).Success);
        await ExecuteSqlAsync(host, "UPDATE RegistryCredentials SET Password = 'dp1:broken' WHERE Server = 'ghcr.io'");

        await VPanelInitializer.InitializeAsync(host.Services);
        var path = DockerAuthFile.PathFor(DataDir(host));
        Assert.Null(AuthFor(path, "ghcr.io"));
        Assert.Equal("bob:" + FakeToken, AuthFor(path, "https://index.docker.io/v1/"));

        Assert.Equal(["docker.io", "ghcr.io"], (await registries.ListAsync()).Select(r => r.Server));
        var resaved = await registries.SaveAsync("ghcr.io", "bob", FakeToken + "-new", "admin");
        Assert.True(resaved.Success, string.Join("; ", resaved.Errors));
        Assert.Equal("bob:" + FakeToken + "-new", AuthFor(path, "ghcr.io"));
    }

    [Fact]
    public async Task Concurrent_saves_all_reach_the_file()
    {
        await using var host = await ServiceTestHost.CreateAsync();
        var registries = host.Get<RegistryCredentialService>();
        var results = await Task.WhenAll(Enumerable.Range(1, 8)
            .Select(i => Task.Run(() => registries.SaveAsync($"registry{i}.local", "bob", FakeToken, "admin"))));
        Assert.All(results, r => Assert.True(r.Success, string.Join("; ", r.Errors)));

        var path = DockerAuthFile.PathFor(DataDir(host));
        foreach (var i in Enumerable.Range(1, 8)) Assert.Equal("bob:" + FakeToken, AuthFor(path, $"registry{i}.local"));
    }

    [Fact]
    public async Task Test_image_runs_manifest_inspect()
    {
        await using var host = await ServiceTestHost.CreateAsync();
        var registries = host.Get<RegistryCredentialService>();
        host.Runner
            .Before(a => a is ["manifest", "inspect", "ghcr.io/a/b:1"], new ProcessResult(0, "{}", ""))
            .Before(a => a is ["manifest", "inspect", "ghcr.io/a/private:1"], new ProcessResult(1, "", "  error from registry: unauthorized\n"));

        var ok = await registries.TestImageAsync("  ghcr.io/a/b:1 ");
        Assert.True(ok.Success, string.Join("; ", ok.Errors));
        Assert.False(string.IsNullOrWhiteSpace(ok.Value));
        var call = host.Runner.CallsSnapshot().Single(c => c.Arguments.FirstOrDefault() == "manifest");
        Assert.Equal(["manifest", "inspect", "ghcr.io/a/b:1"], call.Arguments);
        Assert.Equal(TimeSpan.FromSeconds(30), call.Timeout);

        var refused = await registries.TestImageAsync("ghcr.io/a/private:1");
        Assert.False(refused.Success);
        Assert.Equal(["error from registry: unauthorized"], refused.Errors);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a b")]
    [InlineData("--help")]
    public async Task Test_image_rejects_options_and_blanks(string image)
    {
        await using var host = await ServiceTestHost.CreateAsync();
        var result = await host.Get<RegistryCredentialService>().TestImageAsync(image);
        Assert.False(result.Success);
        Assert.DoesNotContain(host.Runner.CallsSnapshot(), c => c.Arguments.FirstOrDefault() == "manifest");
    }

    private static string DataDir(ServiceTestHost host) => Path.Combine(host.Root, "data");

    /// <summary>Runs a docker command with a marker argument and returns that call (background workers also call docker).</summary>
    private static async Task<ProcessSpec> RunMarkedAsync(ServiceTestHost host, DockerCli docker, string marker)
    {
        var tag = $"registry-test-{marker}";
        await docker.RunAsync(["version", "--format", tag]);
        return host.Runner.CallsSnapshot().Single(c => c.Arguments.Contains(tag));
    }

    private static string? AuthFor(string configPath, string key) =>
        JsonDocument.Parse(File.ReadAllText(configPath)).RootElement.GetProperty("auths").TryGetProperty(key, out var e)
            ? DockerAuthFileTests.Decode(e)
            : null;

    private static async Task ExecuteSqlAsync(ServiceTestHost host, string sql)
    {
        await using var conn = new SqliteConnection($"Data Source={Path.Combine(DataDir(host), "vpanel.db")}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    internal static async Task<string> StoredPasswordAsync(ServiceTestHost host)
    {
        await using var db = await host.Get<IDbContextFactory<VPanelDbContext>>().CreateDbContextAsync();
        return (await db.RegistryCredentials.AsNoTracking().SingleAsync()).Password;
    }

    internal static async Task<string> RawPasswordAsync(ServiceTestHost host)
    {
        await using var conn = new SqliteConnection($"Data Source={Path.Combine(host.Root, "data", "vpanel.db")}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Password FROM RegistryCredentials";
        return (string)(await cmd.ExecuteScalarAsync())!;
    }
}
