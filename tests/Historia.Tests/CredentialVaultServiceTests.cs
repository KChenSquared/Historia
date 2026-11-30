namespace Historia.Tests;

/// <summary>The vault on a system with no credential store. The Windows path is unchanged and is
/// not exercised here, so no test touches the developer's own credential store.</summary>
[Trait("tier", "unit")]
public sealed class CredentialVaultServiceTests
{
    private static CredentialVaultService Unsupported() => new(isWindows: () => false);

    [Fact]
    public async Task Retrieve_returns_null()
    {
        Assert.Null(await Unsupported().RetrieveTokenAsync("github/profile-x"));
    }

    [Fact]
    public async Task Delete_does_nothing()
    {
        await Unsupported().DeleteTokenAsync("github/profile-x");
    }

    [Fact]
    public async Task Store_throws_platform_not_supported()
    {
        var ex = await Assert.ThrowsAsync<PlatformNotSupportedException>(
            () => Unsupported().StoreTokenAsync("github/profile-x", "secret-token"));

        Assert.Contains("only on Windows", ex.Message);
        Assert.Contains("credential helper", ex.Message);
        Assert.DoesNotContain("secret-token", ex.Message);
    }
}
