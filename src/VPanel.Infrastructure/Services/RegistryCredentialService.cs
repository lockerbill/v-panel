using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VPanel.Core.Configuration;
using VPanel.Core.Domain;
using VPanel.Core.Utilities;
using VPanel.Infrastructure.Data;
using VPanel.Infrastructure.Docker;

namespace VPanel.Infrastructure.Services;

/// <summary>A saved registry login as shown to users: never carries the password.</summary>
public sealed record RegistryCredentialInfo(int Id, string Server, string Username, DateTimeOffset UpdatedAt);

/// <summary>
/// Container registry logins (one per host) used to pull private images. Passwords are encrypted at rest and never
/// returned, logged or audited. Reads avoid the password column so the list still works when it cannot be decrypted.
/// Every change rewrites the docker config file (<see cref="DockerAuthFile"/>) that the docker CLI reads.
/// </summary>
public sealed class RegistryCredentialService(
    IDbContextFactory<VPanelDbContext> dbFactory,
    AuditService audit,
    DockerCli docker,
    IOptions<VPanelOptions> options,
    ILogger<RegistryCredentialService> logger)
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Serializes database changes and file writes, so concurrent saves cannot leave a stale file behind.</summary>
    private readonly SemaphoreSlim _lock = new(1, 1);

    public async Task<List<RegistryCredentialInfo>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.RegistryCredentials.AsNoTracking()
            .OrderBy(x => x.Server)
            .Select(x => new RegistryCredentialInfo(x.Id, x.Server, x.Username, x.UpdatedAt))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Adds or updates the login for <paramref name="server"/>. A blank <paramref name="password"/> keeps the stored one
    /// (and is an error for a new registry).
    /// </summary>
    public async Task<Result<RegistryCredentialInfo>> SaveAsync(string server, string username, string? password, string? user,
        CancellationToken ct = default)
    {
        if (!RegistryHost.TryNormalize(server, out var host))
            return Result<RegistryCredentialInfo>.Fail("Registry must be a host name such as ghcr.io or registry.example.com:5000, without a path.");
        username = username?.Trim() ?? "";
        if (username.Length == 0) return Result<RegistryCredentialInfo>.Fail("Username is required.");
        if (username.Contains(':')) return Result<RegistryCredentialInfo>.Fail("Username cannot contain ':'.");
        if (username.Length > 255) return Result<RegistryCredentialInfo>.Fail("Username is too long.");
        password = password?.Trim() ?? "";

        await _lock.WaitAsync(ct);
        try
        {
            RegistryCredential entity;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                var existing = await db.RegistryCredentials.AsNoTracking()
                    .Where(x => x.Server == host)
                    .Select(x => new { x.Id, x.CreatedAt })
                    .FirstOrDefaultAsync(ct);

                if (existing is null)
                {
                    if (password.Length == 0) return Result<RegistryCredentialInfo>.Fail("Password or token is required.");
                    entity = new RegistryCredential { Server = host, Username = username, Password = password };
                    db.RegistryCredentials.Add(entity);
                }
                else
                {
                    // Update without loading the row: the stored password may not be decryptable (lost Data Protection keys).
                    entity = new RegistryCredential
                    {
                        Id = existing.Id, CreatedAt = existing.CreatedAt, Server = host, Username = username, Password = password,
                    };
                    var entry = db.RegistryCredentials.Attach(entity);
                    entry.Property(x => x.Username).IsModified = true;
                    if (password.Length > 0) entry.Property(x => x.Password).IsModified = true;
                }
                await db.SaveChangesAsync(ct);
            }
            await audit.LogAsync(user, "registry.save", host, username, ct);
            var info = new RegistryCredentialInfo(entity.Id, entity.Server, entity.Username, entity.UpdatedAt);
            return await TrySyncAsync($"Saved the login for '{host}'", ct) is { } error
                ? Result<RegistryCredentialInfo>.Fail(error)
                : Result<RegistryCredentialInfo>.Ok(info);
        }
        finally { _lock.Release(); }
    }

    public async Task<Result<RegistryCredentialInfo>> DeleteAsync(int id, string? user, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            RegistryCredentialInfo? info;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                info = await db.RegistryCredentials.AsNoTracking()
                    .Where(x => x.Id == id)
                    .Select(x => new RegistryCredentialInfo(x.Id, x.Server, x.Username, x.UpdatedAt))
                    .FirstOrDefaultAsync(ct);
                if (info is null) return Result<RegistryCredentialInfo>.Fail("Registry login not found.");
                await db.RegistryCredentials.Where(x => x.Id == id).ExecuteDeleteAsync(ct);
            }
            await audit.LogAsync(user, "registry.delete", info.Server, info.Username, ct);
            return await TrySyncAsync($"Deleted the login for '{info.Server}'", ct) is { } error
                ? Result<RegistryCredentialInfo>.Fail(error)
                : Result<RegistryCredentialInfo>.Ok(info);
        }
        finally { _lock.Release(); }
    }

    /// <summary>
    /// Checks that <paramref name="image"/> can be read from its registry with the saved logins, the same way deploys pull it
    /// (<c>docker manifest inspect</c>). The value on success is a message for the user; errors carry docker's output.
    /// </summary>
    public async Task<Result<string>> TestImageAsync(string image, CancellationToken ct = default)
    {
        image = image?.Trim() ?? "";
        if (image.Length == 0) return Result<string>.Fail("Enter an image, e.g. ghcr.io/owner/app:1.0.");
        if (image.Any(char.IsWhiteSpace)) return Result<string>.Fail("An image reference cannot contain spaces.");
        if (image.StartsWith('-')) return Result<string>.Fail("An image reference cannot start with '-'.");

        var r = await docker.RunAsync(["manifest", "inspect", image], timeout: TestTimeout, ct: ct);
        if (r.Success) return Result<string>.Ok($"Access to {image} works.");
        var error = r.StdErr.Trim();
        return Result<string>.Fail(error.Length > 0 ? error : $"docker manifest inspect failed (exit {r.ExitCode}).");
    }

    /// <summary>
    /// Rewrites the docker config file from the database (deletes it when no login is saved). Logins whose password
    /// cannot be decrypted are left out with a warning.
    /// </summary>
    public async Task SyncAuthFileAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try { await SyncCoreAsync(ct); }
        finally { _lock.Release(); }
    }

    /// <returns>Null on success, otherwise an error saying the database change was kept but the file was not written.</returns>
    private async Task<string?> TrySyncAsync(string done, CancellationToken ct)
    {
        try
        {
            await SyncCoreAsync(ct);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not write the docker registry logins file: {Message}", ex.Message);
            return $"{done}, but could not write the docker config file: {ex.Message}";
        }
    }

    private async Task SyncCoreAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.RegistryCredentials.AsNoTracking().OrderBy(x => x.Server).Select(x => new { x.Id, x.Server }).ToListAsync(ct);
        var credentials = new List<RegistryCredential>(rows.Count);
        foreach (var row in rows)
        {
            // One row at a time, so a password that cannot be decrypted only drops that login.
            try { credentials.Add(await db.RegistryCredentials.AsNoTracking().SingleAsync(x => x.Id == row.Id, ct)); }
            catch (Exception ex) when (ex is CryptographicException || ex.InnerException is CryptographicException)
            {
                logger.LogWarning("Skipping the login for registry {Server}: its password cannot be decrypted. Save it again on the Registries page.",
                    row.Server);
            }
        }
        DockerAuthFile.Write(options.Value.DataDir, credentials);
    }
}
