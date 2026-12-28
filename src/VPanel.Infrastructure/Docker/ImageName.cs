namespace VPanel.Infrastructure.Docker;

/// <summary>Parts of a docker image reference.</summary>
public static class ImageName
{
    /// <summary>Image name without registry, path and tag (e.g. "caddy" for docker.io/library/caddy:2).</summary>
    public static string? Base(string? image) => Repository(image)?.Split('/')[^1];

    /// <summary>Image repository without tag (e.g. "cloudflare/cloudflared").</summary>
    public static string? Repository(string? image)
    {
        if (string.IsNullOrWhiteSpace(image)) return null;
        var name = image.Split('@')[0];
        var colon = name.IndexOf(':', name.LastIndexOf('/') + 1);
        return (colon >= 0 ? name[..colon] : name).ToLowerInvariant();
    }
}
