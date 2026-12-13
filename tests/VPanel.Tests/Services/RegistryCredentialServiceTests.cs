using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VPanel.Infrastructure.Data;
using VPanel.Infrastructure.Services;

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
