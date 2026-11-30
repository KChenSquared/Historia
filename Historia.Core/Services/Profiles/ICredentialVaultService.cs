namespace Historia.Services.Profiles;

/// <summary>
/// Secure credential storage in the operating system's credential store: Windows Credential
/// Manager (DPAPI-backed) on Windows, unavailable elsewhere, where git's own credential helper is
/// used and Historia keeps no token. All methods are async to avoid blocking the UI thread during
/// vault access, which can be slow on first call or while Defender scans the vault. Registered as
/// a singleton.
/// </summary>
public interface ICredentialVaultService
{
    /// <summary>Stores a secret under <c>Historia/&lt;key&gt;</c>, overwriting any existing value.
    /// Throws <see cref="PlatformNotSupportedException"/> where there is no credential store, so a
    /// token is never dropped silently.</summary>
    Task StoreTokenAsync(string key, string token, CancellationToken ct = default);

    /// <summary>Returns the secret for <paramref name="key"/>, or null when absent (always null
    /// where there is no credential store).</summary>
    Task<string?> RetrieveTokenAsync(string key, CancellationToken ct = default);

    /// <summary>Deletes the secret for <paramref name="key"/>. A missing key is not an error, and
    /// where there is no credential store this does nothing.</summary>
    Task DeleteTokenAsync(string key, CancellationToken ct = default);
}
