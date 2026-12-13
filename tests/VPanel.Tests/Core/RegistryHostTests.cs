using VPanel.Core.Utilities;

namespace VPanel.Tests.Core;

public class RegistryHostTests
{
    [Theory]
    [InlineData("ghcr.io", "ghcr.io")]
    [InlineData("  https://GHCR.IO/ ", "ghcr.io")]
    [InlineData("https://index.docker.io/v1/", "docker.io")]
    [InlineData("registry-1.docker.io", "docker.io")]
    [InlineData("registry.local:5000", "registry.local:5000")]
    public void Normalizes(string input, string expected)
    {
        Assert.True(RegistryHost.TryNormalize(input, out var server));
        Assert.Equal(expected, server);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ghcr.io/lockerbill")]
    [InlineData("has space")]
    [InlineData("host:notaport")]
    public void Rejects(string? input) => Assert.False(RegistryHost.TryNormalize(input, out _));
}
