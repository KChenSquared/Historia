namespace Historia.Tests;

/// <summary>Skips a test when <c>ssh-keygen</c> is not on PATH.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SshKeygenFactAttribute : FactAttribute
{
    public SshKeygenFactAttribute()
    {
        var names = OperatingSystem.IsWindows() ? new[] { "ssh-keygen.exe" } : new[] { "ssh-keygen" };
        var onPath = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => names.Any(n => File.Exists(Path.Combine(dir, n))));
        if (!onPath)
            Skip = "No ssh-keygen on PATH.";
    }
}

/// <summary>Where a profile's SSH key is found and where a new one is written: the machine
/// root, with a key from an earlier version still found in the portable root.</summary>
[Trait("tier", "unit")]
public sealed class SshKeyServiceTests : IDisposable
{
    private readonly string _root = TestScratch.NewDirectory("historia-sshkeys-");
    private readonly string _machine;
    private readonly string _portable;
    private readonly Guid _id = Guid.NewGuid();

    public SshKeyServiceTests()
    {
        _machine = Path.Combine(_root, "machine", "keys");
        _portable = Path.Combine(_root, "portable", "keys");
    }

    public void Dispose() => TestScratch.Delete(_root);

    private SshKeyService NewService() => new(_machine, _portable);

    private string WritePair(string keysDirectory, string publicKey)
    {
        var dir = Path.Combine(keysDirectory, _id.ToString("N"));
        Directory.CreateDirectory(dir);
        var priv = Path.Combine(dir, "id_ed25519");
        File.WriteAllText(priv, "private " + publicKey);
        File.WriteAllText(priv + ".pub", publicKey);
        return priv;
    }

    [Fact]
    public void PathsFor_prefers_a_machine_root_key()
    {
        var machinePriv = WritePair(_machine, "ssh-ed25519 MACHINE");
        WritePair(_portable, "ssh-ed25519 PORTABLE");

        var info = NewService().PathsFor(_id);

        Assert.Equal(machinePriv, info.PrivatePath);
        Assert.Equal("ssh-ed25519 MACHINE", info.PublicKey);
    }

    [Fact]
    public void PathsFor_falls_back_to_a_key_in_the_portable_root()
    {
        var portablePriv = WritePair(_portable, "ssh-ed25519 PORTABLE");

        var info = NewService().PathsFor(_id);

        Assert.True(info.Exists);
        Assert.Equal(portablePriv, info.PrivatePath);
        Assert.Equal("ssh-ed25519 PORTABLE", info.PublicKey);
    }

    [Fact]
    public void PathsFor_names_the_machine_root_when_no_key_exists()
    {
        var info = NewService().PathsFor(_id);

        Assert.False(info.Exists);
        Assert.Equal(Path.Combine(_machine, _id.ToString("N"), "id_ed25519"), info.PrivatePath);
    }

    [SshKeygenFact]
    public async Task Generate_writes_to_the_machine_root_and_leaves_a_portable_key_in_place()
    {
        var portablePriv = WritePair(_portable, "ssh-ed25519 PORTABLE");

        var info = await NewService().GenerateEd25519Async(_id, "test");

        Assert.StartsWith(_machine, info.PrivatePath);
        Assert.True(info.Exists);
        Assert.True(File.Exists(info.PrivatePath));
        Assert.True(File.Exists(portablePriv));
        Assert.Equal("private ssh-ed25519 PORTABLE", File.ReadAllText(portablePriv));
        Assert.Equal("ssh-ed25519 PORTABLE", File.ReadAllText(portablePriv + ".pub"));
        Assert.Equal(info.PrivatePath, NewService().PathsFor(_id).PrivatePath);
    }
}
