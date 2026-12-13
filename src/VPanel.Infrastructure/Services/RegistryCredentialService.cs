using Microsoft.EntityFrameworkCore;
using VPanel.Core.Domain;
using VPanel.Core.Utilities;
using VPanel.Infrastructure.Data;

namespace VPanel.Infrastructure.Services;

/// <summary>A saved registry login as shown to users: never carries the password.</summary>
public sealed record RegistryCredentialInfo(int Id, string Server, string Username, DateTimeOffset UpdatedAt);

/// <summary>
/// Container registry logins (one per host) used to pull private images. Passwords are encrypted at rest and never
/// returned, logged or audited. Reads avoid the password column so the list still works when it cannot be decrypted.
/// </summary>
public sealed class RegistryCredentialService(IDbContextFactory<VPanelDbContext> dbFactory, AuditService audit)
{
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

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var existing = await db.RegistryCredentials.AsNoTracking()
            .Where(x => x.Server == host)
            .Select(x => new { x.Id, x.CreatedAt })
            .FirstOrDefaultAsync(ct);

        RegistryCredential entity;
        if (existing is null)
        {
            if (password.Length == 0) return Result<RegistryCredentialInfo>.Fail("Password or token is required.");
            entity = new RegistryCredential { Server = host, Username = username, Password = password };
            db.RegistryCredentials.Add(entity);
        }
        else
        {
            // Update without loading the row: the stored password may not be decryptable (lost Data Protection keys).
            entity = new RegistryCredential { Id = existing.Id, CreatedAt = existing.CreatedAt, Server = host, Username = username, Password = password };
            var entry = db.RegistryCredentials.Attach(entity);
            entry.Property(x => x.Username).IsModified = true;
            if (password.Length > 0) entry.Property(x => x.Password).IsModified = true;
        }
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(user, "registry.save", host, username, ct);
        return Result<RegistryCredentialInfo>.Ok(Info(entity));
    }

    public async Task<Result<RegistryCredentialInfo>> DeleteAsync(int id, string? user, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var info = await db.RegistryCredentials.AsNoTracking()
            .Where(x => x.Id == id)
            .Select(x => new RegistryCredentialInfo(x.Id, x.Server, x.Username, x.UpdatedAt))
            .FirstOrDefaultAsync(ct);
        if (info is null) return Result<RegistryCredentialInfo>.Fail("Registry login not found.");
        await db.RegistryCredentials.Where(x => x.Id == id).ExecuteDeleteAsync(ct);
        await audit.LogAsync(user, "registry.delete", info.Server, info.Username, ct);
        return Result<RegistryCredentialInfo>.Ok(info);
    }

    private static RegistryCredentialInfo Info(RegistryCredential c) => new(c.Id, c.Server, c.Username, c.UpdatedAt);
}
