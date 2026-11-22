namespace Historia.Services.Profiles;

/// <inheritdoc cref="ICredentialVaultService"/>
public sealed class CredentialVaultService : ICredentialVaultService
{
    private const string TargetPrefix = "Historia/";
    private const int CRED_TYPE_GENERIC = 1;
    private const int CRED_PERSIST_LOCAL_MACHINE = 2;
    private const int ERROR_NOT_FOUND = 1168;

    private readonly Func<bool> _isWindows;

    public CredentialVaultService() : this(OperatingSystem.IsWindows)
    {
    }

    /// <summary>Lets a test reach the unsupported-platform branch on any machine.</summary>
    internal CredentialVaultService(Func<bool> isWindows) => _isWindows = isWindows;

    /// <summary>Throws <see cref="PlatformNotSupportedException"/> off Windows: a token that cannot
    /// be stored must never be dropped silently.</summary>
    public Task StoreTokenAsync(string key, string token, CancellationToken ct = default)
    {
        if (!_isWindows() || !OperatingSystem.IsWindows())
        {
            return Task.FromException(new PlatformNotSupportedException(
                "Historia stores tokens only on Windows. On this system, git's own credential helper is used."));
        }
        return Task.Run(() => { if (OperatingSystem.IsWindows()) Write(FullTarget(key), token); }, ct);
    }

    /// <summary>Off Windows there is no store to read, so no token is found.</summary>
    public Task<string?> RetrieveTokenAsync(string key, CancellationToken ct = default)
    {
        if (!_isWindows() || !OperatingSystem.IsWindows())
            return Task.FromResult<string?>(null);
        return Task.Run(() => OperatingSystem.IsWindows() ? Read(FullTarget(key)) : null, ct);
    }

    /// <summary>Off Windows there is no store, so there is nothing to delete.</summary>
    public Task DeleteTokenAsync(string key, CancellationToken ct = default)
    {
        if (!_isWindows() || !OperatingSystem.IsWindows())
            return Task.CompletedTask;
        return Task.Run(() => { if (OperatingSystem.IsWindows()) Delete(FullTarget(key)); }, ct);
    }

    private static string FullTarget(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return TargetPrefix + key;
    }

    [SupportedOSPlatform("windows")]
    private static void Write(string target, string secret)
    {
        var blob = Encoding.UTF8.GetBytes(secret);
        var blobHandle = Marshal.AllocHGlobal(blob.Length);
        var targetPtr = Marshal.StringToCoTaskMemUni(target);
        try
        {
            Marshal.Copy(blob, 0, blobHandle, blob.Length);
            var cred = new CREDENTIAL
            {
                Type = CRED_TYPE_GENERIC,
                TargetName = targetPtr,
                CredentialBlob = blobHandle,
                CredentialBlobSize = blob.Length,
                Persist = CRED_PERSIST_LOCAL_MACHINE,
            };

            if (!CredWrite(ref cred, 0))
                throw new InvalidOperationException($"CredWrite failed: {Marshal.GetLastWin32Error()}");
        }
        finally
        {
            Marshal.FreeHGlobal(blobHandle);
            Marshal.FreeCoTaskMem(targetPtr);
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? Read(string target)
    {
        if (!CredRead(target, CRED_TYPE_GENERIC, 0, out var handle))
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ERROR_NOT_FOUND)
                return null;
            throw new InvalidOperationException($"CredRead failed: {err}");
        }

        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIAL>(handle);
            if (cred.CredentialBlobSize == 0 || cred.CredentialBlob == IntPtr.Zero)
                return string.Empty;

            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, cred.CredentialBlobSize);
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            CredFree(handle);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void Delete(string target)
    {
        if (!CredDelete(target, CRED_TYPE_GENERIC, 0))
        {
            var err = Marshal.GetLastWin32Error();
            if (err != ERROR_NOT_FOUND)
                throw new InvalidOperationException($"CredDelete failed: {err}");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CREDENTIAL
    {
        public int Flags;
        public int Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CredWriteW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref CREDENTIAL credential, int flags);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CredReadW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, int type, int reservedFlag, out IntPtr credentialPtr);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CredDeleteW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, int type, int flags);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
