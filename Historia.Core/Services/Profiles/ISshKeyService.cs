namespace Historia.Services.Profiles;

/// <summary>The private + public key paths for a profile, and the public key text if present.</summary>
public sealed record SshKeyInfo(string PrivatePath, string PublicPath, string? PublicKey)
{
    public bool Exists => PublicKey is not null;
}

/// <summary>
/// Generates and reads the <c>ed25519</c> SSH key Historia can create for a profile. The
/// key is <b>always</b> generated with an empty passphrase — Historia never collects a key
/// passphrase (safety rules); a user who wants one runs <c>ssh-keygen</c> themselves.
/// </summary>
public interface ISshKeyService
{
    /// <summary>Where this profile's Historia-managed key pair lives (may not exist yet): the
    /// machine data root, or the portable root for a key an earlier version generated there.</summary>
    SshKeyInfo PathsFor(Guid profileId);

    /// <summary>Generate <c>id_ed25519</c> (+ <c>.pub</c>) under the profile's folder in the
    /// machine data root, overwriting any existing pair there. A pair an earlier version left in
    /// the portable root is never changed. Returns the new key info. Throws if <c>ssh-keygen</c>
    /// is not on PATH.</summary>
    Task<SshKeyInfo> GenerateEd25519Async(Guid profileId, string comment, CancellationToken ct = default);

    /// <summary>Read the <c>.pub</c> contents for this profile's key, or null if absent.</summary>
    Task<string?> ReadPublicKeyAsync(Guid profileId, CancellationToken ct = default);
}

/// <inheritdoc cref="ISshKeyService"/>
public sealed class SshKeyService : ISshKeyService
{
    private readonly Func<string> _machineKeys;
    private readonly Func<string> _portableKeys;

    public SshKeyService() : this(() => AppPaths.KeysDirectory, () => AppPaths.PortableKeysDirectory)
    {
    }

    /// <summary>Keys are generated under <paramref name="machineKeysDirectory"/>; a key an earlier
    /// version generated under <paramref name="portableKeysDirectory"/> is still found there.</summary>
    internal SshKeyService(string machineKeysDirectory, string portableKeysDirectory)
        : this(() => machineKeysDirectory, () => portableKeysDirectory)
    {
    }

    private SshKeyService(Func<string> machineKeys, Func<string> portableKeys)
    {
        _machineKeys = machineKeys;
        _portableKeys = portableKeys;
    }

    private static SshKeyInfo Read(string keysDirectory, Guid profileId)
    {
        var priv = Path.Combine(keysDirectory, profileId.ToString("N"), "id_ed25519");
        var pub = priv + ".pub";
        string? pubText = null;
        try { if (File.Exists(pub)) pubText = File.ReadAllText(pub).Trim(); }
        catch { /* unreadable — treat as absent */ }
        return new SshKeyInfo(priv, pub, pubText);
    }

    /// <summary>The machine-root pair when it exists, else a pair an earlier version left in the
    /// portable root, else the machine-root location a new key would be written to.</summary>
    public SshKeyInfo PathsFor(Guid profileId)
    {
        var machine = Read(_machineKeys(), profileId);
        if (machine.Exists)
            return machine;
        var portable = Read(_portableKeys(), profileId);
        return portable.Exists ? portable : machine;
    }

    public async Task<SshKeyInfo> GenerateEd25519Async(Guid profileId, string comment, CancellationToken ct = default)
    {
        // Always the machine root: a key in the portable root (which may be a synced folder) is
        // left where it is, and only a pair in the machine root is replaced.
        var info = Read(_machineKeys(), profileId);
        var dir = Path.GetDirectoryName(info.PrivatePath)!;
        Directory.CreateDirectory(dir);

        // Overwrite: ssh-keygen refuses to clobber, so remove first.
        foreach (var f in new[] { info.PrivatePath, info.PublicPath })
            try { if (File.Exists(f)) File.Delete(f); } catch { /* best effort */ }

        var psi = new ProcessStartInfo("ssh-keygen")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-t"); psi.ArgumentList.Add("ed25519");
        psi.ArgumentList.Add("-f"); psi.ArgumentList.Add(info.PrivatePath);
        psi.ArgumentList.Add("-C"); psi.ArgumentList.Add(string.IsNullOrWhiteSpace(comment) ? "Historia" : comment);
        psi.ArgumentList.Add("-N"); psi.ArgumentList.Add("");     // empty passphrase (by design)
        psi.ArgumentList.Add("-q");

        Process proc;
        try { proc = Process.Start(psi) ?? throw new InvalidOperationException(); }
        catch
        {
            throw new InvalidOperationException(
                "ssh-keygen was not found. Install OpenSSH (or Git for Windows) and try again, " +
                "or generate the key yourself and point the profile at it.");
        }

        using var owned = proc;
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        if (proc.ExitCode != 0)
        {
            var err = (await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false)).Trim();
            throw new InvalidOperationException($"ssh-keygen failed: {(err.Length > 0 ? err : "exit " + proc.ExitCode)}");
        }

        return PathsFor(profileId);
    }

    public Task<string?> ReadPublicKeyAsync(Guid profileId, CancellationToken ct = default)
        => Task.FromResult(PathsFor(profileId).PublicKey);
}
