using System.Text;
using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// T-FIE-48: "fieri key new" and "fieri key entry".
// AC1  key new creates a 32-byte file with no group/other bits and prints exactly the public key, never the seed.
// AC2  key new on an existing path refuses (nonzero) and leaves the file's bytes unchanged.
// AC3  key entry prints one line that TrustedKeys parses back to the given id, owner, role and the file's
//      public key, and creates no file.
// AC4  a KeyGeneration.CreateNew key signs evidence that verifies, and its review approves under TrustedKeys.
// Every key is written into a temporary folder this class creates and deletes; no key file is ever in the repository.
public sealed class KeyCommandTests : IDisposable
{
    readonly DirectoryInfo dir = PlatformFacts.CreateTempSubdirectory("fieri-key-");

    // T-FIE-65: the fixture sits under the realpath-resolved temp root, so paths that production code resolves
    // (macOS: /var -> /private/var) compare equal to the ones this class builds.
    [Fact]
    public void Fixture_is_under_resolved_temp_root()
    {
        var fixture = dir.FullName;
        Assert.StartsWith(PlatformFacts.ResolvedTempRoot, fixture, StringComparison.Ordinal);
        Assert.Equal(fixture, PlatformFacts.RealPath(fixture));
        if (OperatingSystem.IsMacOS() && Path.GetTempPath().StartsWith("/var/folders/", StringComparison.Ordinal))
            Assert.StartsWith("/private/var/folders/", fixture, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        try { dir.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    sealed record CliResult(int Exit, string Out, string Err);

    static async Task<CliResult> Key(string workingDirectory, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await KeyCommand.RunAsync(["key", .. args], stdout, stderr, workingDirectory);
        return new(exit, stdout.ToString(), stderr.ToString());
    }

    static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();

    static string[] Listing(DirectoryInfo directory) =>
        [.. directory.EnumerateFileSystemInfos("*", SearchOption.AllDirectories).Select(f => f.FullName).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task KeyNewWritesSeedAndPrintsOnlyPublicKey()
    {
        var path = Path.Combine(dir.FullName, "dev.key");
        var result = await Key(dir.FullName, "new", path);

        Assert.Equal(0, result.Exit);
        Assert.Equal("", result.Err);
        Assert.True(File.Exists(path));
        var seed = File.ReadAllBytes(path);
        Assert.Equal(32, seed.Length);
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            const UnixFileMode groupOrOther =
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            Assert.Equal(UnixFileMode.None, mode & groupOrOther);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }

        var publicKey = Convert.ToBase64String(Ed25519.PublicKeyFromSeed(seed));
        var line = Assert.Single(Lines(result.Out));
        Assert.Equal(publicKey, line);
        Assert.Equal(publicKey + Environment.NewLine, result.Out);

        // The seed appears in no form: base64, hex (either case) or the raw bytes.
        Assert.DoesNotContain(Convert.ToBase64String(seed), result.Out, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(seed), result.Out, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Encoding.Latin1.GetString(seed), result.Out, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(seed), result.Err, StringComparison.Ordinal);

        // The file is a key the rest of fieri loads: public-key prints the same line.
        var stdout = new StringWriter();
        Assert.Equal(0, await Program.RunAsync(["public-key", path], stdout, new StringWriter(), dir.FullName));
        Assert.Equal(publicKey, stdout.ToString().Trim());

        // Two runs give two different keys.
        var other = await Key(dir.FullName, "new", "second.key");
        Assert.Equal(0, other.Exit);
        Assert.NotEqual(seed, File.ReadAllBytes(Path.Combine(dir.FullName, "second.key")));
    }

    [Fact]
    public async Task KeyNewRefusesToOverwriteExistingFile()
    {
        var path = Path.Combine(dir.FullName, "existing.key");
        var original = Encoding.UTF8.GetBytes("not a key, but it must survive\n");
        File.WriteAllBytes(path, original);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);

        var result = await Key(dir.FullName, "new", path);
        Assert.NotEqual(0, result.Exit);
        Assert.Equal("", result.Out);
        Assert.Contains("already exists", result.Err, StringComparison.Ordinal);
        Assert.Equal(original, File.ReadAllBytes(path));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(path));

        // An existing generated key is refused the same way, through the CLI entry point too.
        var made = await Key(dir.FullName, "new", "made.key");
        Assert.Equal(0, made.Exit);
        var madeBytes = File.ReadAllBytes(Path.Combine(dir.FullName, "made.key"));
        var stderr = new StringWriter();
        Assert.Equal(1, await Program.RunAsync(["key", "new", "made.key"], new StringWriter(), stderr, dir.FullName));
        Assert.Contains("already exists", stderr.ToString(), StringComparison.Ordinal);
        Assert.Equal(madeBytes, File.ReadAllBytes(Path.Combine(dir.FullName, "made.key")));

        // A symbolic link is never followed: its target is not created or changed.
        if (!OperatingSystem.IsWindows())
        {
            var target = Path.Combine(dir.FullName, "target.txt");
            var link = Path.Combine(dir.FullName, "link.key");
            File.CreateSymbolicLink(link, target);
            var linked = await Key(dir.FullName, "new", link);
            Assert.NotEqual(0, linked.Exit);
            Assert.Equal("", linked.Out);
            Assert.False(File.Exists(target));
        }
    }

    [Fact]
    public async Task KeyEntryPrintsOneParsableEntry()
    {
        var keyPath = Path.Combine(dir.FullName, "dev.key");
        Assert.Equal(0, (await Key(dir.FullName, "new", keyPath)).Exit);
        var seed = File.ReadAllBytes(keyPath);
        var before = Listing(dir);

        var result = await Key(dir.FullName, "entry", keyPath, "--key-id", "dev-1", "--owner", "ana", "--role", "reviewer");

        Assert.Equal(0, result.Exit);
        Assert.Equal("", result.Err);
        var line = Assert.Single(Lines(result.Out));
        var parsed = Assert.Single(TrustedKeys.Parse(line, "stdout").Keys);
        Assert.Equal("dev-1", parsed.KeyId);
        Assert.Equal("ana", parsed.Owner);
        Assert.Equal(TrustedKeyRole.Reviewer, parsed.Roles);
        Assert.Equal(Ed25519.PublicKeyFromSeed(seed), parsed.PublicKey);
        Assert.DoesNotContain(Convert.ToBase64String(seed), result.Out, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(seed), result.Out, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, Listing(dir));
        Assert.Equal(seed, File.ReadAllBytes(keyPath));

        // The element alone is the entry to add to an existing "keys" list.
        var element = Assert.IsType<JsonObject>(Assert.IsType<JsonArray>(JsonNode.Parse(line)).Single());
        var wrapped = Assert.Single(TrustedKeys.Parse(new JsonObject { ["keys"] = new JsonArray(element.DeepClone()) }.ToJsonString(), "wrapped").Keys);
        Assert.Equal("dev-1", wrapped.KeyId);

        // Without --role the entry is a runner, as TrustedKeys reads an entry with no roles.
        var runner = await Key(dir.FullName, "entry", keyPath, "--key-id", "dev-2", "--owner", "ana");
        Assert.Equal(0, runner.Exit);
        Assert.Equal(TrustedKeyRole.Runner, Assert.Single(TrustedKeys.Parse(runner.Out, "stdout").Keys).Roles);

        // Bad input prints nothing on stdout and writes nothing.
        var unknownRole = await Key(dir.FullName, "entry", keyPath, "--key-id", "x", "--owner", "ana", "--role", "admin");
        Assert.Equal(2, unknownRole.Exit);
        Assert.Equal("", unknownRole.Out);
        var noOwner = await Key(dir.FullName, "entry", keyPath, "--key-id", "x");
        Assert.Equal(2, noOwner.Exit);
        Assert.Equal("", noOwner.Out);
        var missing = await Key(dir.FullName, "entry", "absent.key", "--key-id", "x", "--owner", "ana");
        Assert.Equal(1, missing.Exit);
        Assert.Equal("", missing.Out);
        Assert.Equal(before, Listing(dir));
    }

    [Fact]
    public void GeneratedKeySignsReviewAndApproves()
    {
        using var runKey = KeyGeneration.CreateNew(Path.Combine(dir.FullName, "run.key"));
        using var reviewKey = KeyGeneration.CreateNew(Path.Combine(dir.FullName, "review.key"));

        // The generated key signs an evidence record, and the signature verifies with its public key.
        var plan = SkillStoreTests.EchoPlanJson;
        var evidence = SkillStoreTests.SignedEvidence(plan, runKey);
        Assert.True(EvidenceSigning.TryVerify(evidence, out var signer, out var signature, out var error), error);
        Assert.Equal(runKey.PublicKey, signer);
        var unsigned = evidence.DeepClone().AsObject();
        unsigned.Remove("signature");
        Assert.True(Ed25519.Verify(CanonicalJson.Utf8(unsigned), signature, runKey.PublicKey));

        // A review signed by a second generated key approves the skill under a TrustedKeys anchor that lists
        // it as a reviewer (from the line "fieri key entry" would print).
        var reviewer = new TrustedKey("dev-1", reviewKey.PublicKey, "ana", TrustedKeyRole.Reviewer);
        var runner = new TrustedKey("run-1", runKey.PublicKey, "bea");
        var store = new MemorySkillStore { Reviewers = TrustedKeys.Create([runner, reviewer]) };
        var fingerprint = store.Add(plan).Fingerprint;
        var approval = store.Approve(fingerprint, evidence, SkillStoreTests.Review(evidence, reviewKey));
        Assert.True(approval.Approved, approval.Error);
        Assert.Equal(reviewKey.PublicKeyBase64, store.Find(fingerprint)!.ApprovingKey);
        Assert.Equal("dev-1", store.Reviewers.Find(reviewKey.PublicKey)!.KeyId);
    }
}
