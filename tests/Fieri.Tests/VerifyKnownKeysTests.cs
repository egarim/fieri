using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// T-FIE-28: evidence is accepted only when it is signed by a key in a local trusted-keys file.
// AC1  evidence signed by listed key 'alpha' is accepted and the output names 'alpha' and its owner.
// AC2  evidence signed by an unlisted key is refused: no listed key matches, no signer named.
// AC3  evidence altered by one byte after signing is refused: the signature does not verify.
// AC4  a missing, non-JSON or wrong-size-key trusted-keys file is refused with a plain reason.
// AC5  public-key prints only the base64 public half of a private key file.
// AC6  public-key on a missing file or a file with no key refuses and prints no key material.
public sealed class VerifyKnownKeysTests : IDisposable
{
    readonly DirectoryInfo dir = PlatformFacts.CreateTempSubdirectory("fieri-known-keys-");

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

    static string RepoRoot()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "Fieri.slnx"))) return current.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    sealed class NoProcessRunner : IProcessRunner
    {
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No process may run in these tests.");
    }

    sealed record CliResult(int Exit, string Out, string Err);

    static async Task<CliResult> Cli(string workingDirectory, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(args, stdout, stderr, workingDirectory, new NoProcessRunner());
        return new(exit, stdout.ToString(), stderr.ToString());
    }

    (string Path, byte[] Seed) WriteKey(string name, string? content = null, byte[]? seed = null)
    {
        seed ??= RandomNumberGenerator.GetBytes(32);
        var path = Path.Combine(dir.FullName, name);
        File.WriteAllText(path, content ?? Convert.ToBase64String(seed) + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return (path, seed);
    }

    string WriteTrustedKeys(string name, string content)
    {
        var path = Path.Combine(dir.FullName, name);
        File.WriteAllText(path, content);
        return path;
    }

    string WriteTrustedKeys(string name, params (string KeyId, byte[] PublicKey, string Owner)[] keys)
    {
        var array = new JsonArray();
        foreach (var (keyId, publicKey, owner) in keys)
            array.Add(new JsonObject { ["keyId"] = keyId, ["publicKey"] = Convert.ToBase64String(publicKey), ["owner"] = owner });
        return WriteTrustedKeys(name, new JsonObject { ["keys"] = array }.ToJsonString());
    }

    // Signed evidence of the echo example, produced by the real "run --sign" path.
    async Task<(string EvidencePath, byte[] Seed, byte[] PublicKey)> SignedEvidence(string keyName)
    {
        var (keyPath, seed) = WriteKey(keyName);
        var result = await Cli(RepoRoot(), "run", "--sign", keyPath, "examples/echo.json");
        Assert.True(result.Exit == 0, result.Err);
        var evidencePath = Path.Combine(dir.FullName, keyName + ".evidence.json");
        File.WriteAllText(evidencePath, result.Out);
        return (evidencePath, seed, Ed25519.PublicKeyFromSeed(seed));
    }

    static void AssertNoKeyMaterial(CliResult result, byte[] seed)
    {
        var base64 = Convert.ToBase64String(seed);
        var hex = Convert.ToHexString(seed);
        foreach (var text in new[] { result.Out, result.Err })
        {
            Assert.DoesNotContain(base64, text, StringComparison.Ordinal);
            Assert.DoesNotContain(hex, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    static void AssertNotAccepted(CliResult result)
    {
        Assert.Equal(1, result.Exit);
        var combined = result.Out + result.Err;
        Assert.DoesNotContain("signature OK", combined, StringComparison.Ordinal);
        Assert.DoesNotContain("signed by", combined, StringComparison.Ordinal);
        Assert.DoesNotContain("plan fingerprint OK", combined, StringComparison.Ordinal);
    }

    // AC1
    [Fact]
    public async Task VerifiesEvidenceSignedByListedKey()
    {
        var signed = await SignedEvidence("alpha.key");
        var other = Ed25519.PublicKeyFromSeed(RandomNumberGenerator.GetBytes(32));
        var keys = WriteTrustedKeys("keys.json",
            ("beta", other, "Build Server"),
            ("alpha", signed.PublicKey, "Ada Lovelace"));

        var result = await Cli(RepoRoot(), "verify-evidence", "--trusted-keys", keys, signed.EvidencePath);

        Assert.True(result.Exit == 0, result.Err);
        Assert.Contains("signature OK", result.Out, StringComparison.Ordinal);
        Assert.Contains("signed by known key 'alpha' (owner: Ada Lovelace)", result.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("'beta'", result.Out, StringComparison.Ordinal);
        Assert.Contains("plan fingerprint OK", result.Out, StringComparison.Ordinal);
        AssertNoKeyMaterial(result, signed.Seed);

        // The option may also follow the evidence path.
        var after = await Cli(RepoRoot(), "verify-evidence", signed.EvidencePath, "--trusted-keys", keys);
        Assert.True(after.Exit == 0, after.Err);
        Assert.Contains("'alpha'", after.Out, StringComparison.Ordinal);
    }

    // AC2
    [Fact]
    public async Task UnknownKeyIsRefused()
    {
        var signed = await SignedEvidence("stranger.key");
        var listed = Ed25519.PublicKeyFromSeed(RandomNumberGenerator.GetBytes(32));
        var keys = WriteTrustedKeys("keys.json", ("alpha", listed, "Ada Lovelace"));

        var result = await Cli(RepoRoot(), "verify-evidence", "--trusted-keys", keys, signed.EvidencePath);

        AssertNotAccepted(result);
        Assert.Contains("no listed key", result.Err, StringComparison.Ordinal);
        Assert.Contains("matches", result.Err, StringComparison.Ordinal);
        Assert.DoesNotContain("alpha", result.Out + result.Err, StringComparison.Ordinal);
        Assert.DoesNotContain("Ada Lovelace", result.Out + result.Err, StringComparison.Ordinal);
        AssertNoKeyMaterial(result, signed.Seed);
    }

    // AC3
    [Fact]
    public async Task TamperedEvidenceIsRefused()
    {
        var signed = await SignedEvidence("alpha.key");
        var keys = WriteTrustedKeys("keys.json", ("alpha", signed.PublicKey, "Ada Lovelace"));

        // Change exactly one byte of the file: one hex digit of the signed planHash value.
        var bytes = File.ReadAllBytes(signed.EvidencePath);
        var marker = Encoding.UTF8.GetBytes("\"planHash\": \"");
        var at = bytes.AsSpan().IndexOf(marker) + marker.Length;
        Assert.True(at >= marker.Length);
        bytes[at] = bytes[at] == (byte)'a' ? (byte)'b' : (byte)'a';
        var tampered = Path.Combine(dir.FullName, "tampered.json");
        File.WriteAllBytes(tampered, bytes);
        Assert.Equal(1, File.ReadAllBytes(signed.EvidencePath).Zip(bytes).Count(pair => pair.First != pair.Second));

        var result = await Cli(RepoRoot(), "verify-evidence", "--trusted-keys", keys, tampered);

        AssertNotAccepted(result);
        Assert.Contains("signature does not verify", result.Err, StringComparison.Ordinal);
        Assert.DoesNotContain("alpha", result.Out + result.Err, StringComparison.Ordinal);
    }

    // AC4
    [Fact]
    public async Task MissingOrMalformedKeyListIsRefused()
    {
        var signed = await SignedEvidence("alpha.key");

        var missing = Path.Combine(dir.FullName, "no-such-keys.json");
        var missingResult = await Cli(RepoRoot(), "verify-evidence", "--trusted-keys", missing, signed.EvidencePath);
        AssertNotAccepted(missingResult);
        Assert.Contains("was not found", missingResult.Err, StringComparison.Ordinal);

        var notJson = WriteTrustedKeys("not-json.json", "alpha = " + Convert.ToBase64String(signed.PublicKey));
        var notJsonResult = await Cli(RepoRoot(), "verify-evidence", "--trusted-keys", notJson, signed.EvidencePath);
        AssertNotAccepted(notJsonResult);
        Assert.Contains("is not valid JSON", notJsonResult.Err, StringComparison.Ordinal);

        // A valid listing of the real signer next to an entry whose key is 31 bytes: the whole list is refused.
        var shortKey = WriteTrustedKeys("short-key.json",
            ("alpha", signed.PublicKey, "Ada Lovelace"),
            ("broken", signed.PublicKey[..31], "Somebody"));
        var shortResult = await Cli(RepoRoot(), "verify-evidence", "--trusted-keys", shortKey, signed.EvidencePath);
        AssertNotAccepted(shortResult);
        Assert.Contains("'broken' is not a base64 32-byte Ed25519 key", shortResult.Err, StringComparison.Ordinal);

        var notBase64 = WriteTrustedKeys("not-base64.json",
            """{"keys":[{"keyId":"alpha","publicKey":"not base64!","owner":"Ada Lovelace"}]}""");
        var notBase64Result = await Cli(RepoRoot(), "verify-evidence", "--trusted-keys", notBase64, signed.EvidencePath);
        AssertNotAccepted(notBase64Result);
        Assert.Contains("32-byte Ed25519 key", notBase64Result.Err, StringComparison.Ordinal);

        // Directly against the parser: each failure throws with its reason.
        Assert.Contains("not valid JSON", Assert.Throws<TrustedKeysException>(() => TrustedKeys.Parse("{", "k")).Message);
        Assert.Contains("lists no keys", Assert.Throws<TrustedKeysException>(() => TrustedKeys.Parse("""{"keys":[]}""", "k")).Message);
        Assert.Contains("32-byte", Assert.Throws<TrustedKeysException>(() => TrustedKeys.Parse(
            $$"""[{"keyId":"a","publicKey":"{{Convert.ToBase64String(new byte[64])}}","owner":"o"}]""", "k")).Message);
    }

    // AC5
    [Fact]
    public async Task PublicKeyCommandPrintsOnlyPublicHalf()
    {
        var (keyPath, seed) = WriteKey("alpha.key");
        var result = await Cli(dir.FullName, "public-key", keyPath);

        Assert.True(result.Exit == 0, result.Err);
        var printed = result.Out.Trim();
        var decoded = Convert.FromBase64String(printed);
        Assert.Equal(Ed25519.PublicKeySize, decoded.Length);
        Assert.Equal(Ed25519.PublicKeyFromSeed(seed), decoded);
        Assert.Equal(printed + Environment.NewLine, result.Out);
        AssertNoKeyMaterial(result, seed);

        // A hex seed file gives the same public key and still prints no private material.
        var (hexPath, _) = WriteKey("alpha.hex.key", Convert.ToHexString(seed) + "\n", seed);
        var hex = await Cli(dir.FullName, "public-key", hexPath);
        Assert.True(hex.Exit == 0, hex.Err);
        Assert.Equal(printed, hex.Out.Trim());
        AssertNoKeyMaterial(hex, seed);
    }

    // AC6
    [Fact]
    public async Task PublicKeyCommandRefusesMissingFile()
    {
        var missing = await Cli(dir.FullName, "public-key", Path.Combine(dir.FullName, "absent.key"));
        Assert.Equal(1, missing.Exit);
        Assert.Equal("", missing.Out);
        Assert.Contains("was not found", missing.Err, StringComparison.Ordinal);

        var (emptyPath, _) = WriteKey("empty.key", "");
        var empty = await Cli(dir.FullName, "public-key", emptyPath);
        Assert.Equal(1, empty.Exit);
        Assert.Equal("", empty.Out);
        Assert.Contains("is not a supported Ed25519 private key", empty.Err, StringComparison.Ordinal);

        var (junkPath, _) = WriteKey("junk.key", "this is not a key\n");
        var junk = await Cli(dir.FullName, "public-key", junkPath);
        Assert.Equal(1, junk.Exit);
        Assert.Equal("", junk.Out);
        Assert.Contains("is not a supported Ed25519 private key", junk.Err, StringComparison.Ordinal);
    }
}
