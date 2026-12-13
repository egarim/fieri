using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// T-FIE-17: signed run evidence and independent reviews.
// AC1  run --sign adds a verifiable Ed25519 signature over the canonical unsigned evidence.
// AC2  verify-evidence accepts valid signed evidence and confirms signature and plan fingerprint.
// AC3  tampering with planHash is a signature mismatch.
// AC4  a signature from a different key is rejected.
// AC5  a changed commit is an environment mismatch.
// AC6  review with a different key writes a signed review without printing the private key.
// AC7  review with the run's own key is refused as self-review and writes nothing.
// AC8  a key file that is not mode 600 is refused before the plan runs.
public sealed class SignedEvidenceTests : IDisposable
{
    readonly DirectoryInfo dir = PlatformFacts.CreateTempSubdirectory("fieri-signed-");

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

    sealed class CountingRunner : IProcessRunner
    {
        public int Calls;
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new ProcessRunResult(0));
        }
    }

    sealed record CliResult(int Exit, string Out, string Err, int ProcessCalls);

    static async Task<CliResult> Cli(string workingDirectory, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new CountingRunner();
        var exit = await Program.RunAsync(args, stdout, stderr, workingDirectory, runner);
        return new(exit, stdout.ToString(), stderr.ToString(), runner.Calls);
    }

    static (string Path, byte[] Seed) WriteKey(string directory, string name, UnixFileMode? mode = null)
    {
        var seed = RandomNumberGenerator.GetBytes(32);
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, Convert.ToBase64String(seed) + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, mode ?? (UnixFileMode.UserRead | UnixFileMode.UserWrite));
        return (path, seed);
    }

    static void AssertNoKeyMaterial(CliResult result, byte[] seed)
    {
        var base64 = Convert.ToBase64String(seed);
        var hex = Convert.ToHexString(seed);
        foreach (var text in new[] { result.Out, result.Err })
        {
            Assert.DoesNotContain(base64, text, StringComparison.Ordinal);
            Assert.DoesNotContain(hex, text, StringComparison.Ordinal);
            Assert.DoesNotContain(hex.ToLowerInvariant(), text, StringComparison.Ordinal);
        }
    }

    static readonly JsonSerializerOptions CanonicalStringJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static string Canonical(JsonNode? node) => node switch
    {
        JsonObject obj => "{" + string.Join(",", obj.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => JsonSerializer.Serialize(p.Key, CanonicalStringJson) + ":" + Canonical(p.Value))) + "}",
        JsonArray array => "[" + string.Join(",", array.Select(Canonical)) + "]",
        JsonValue value => value.GetValueKind() switch
        {
            JsonValueKind.String => JsonSerializer.Serialize(value.GetValue<string>(), CanonicalStringJson),
            JsonValueKind.Number => value.ToJsonString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => "null",
            _ => value.ToJsonString(),
        },
        null => "null",
        _ => throw new InvalidOperationException("Unexpected JSON node."),
    };

    static byte[] CanonicalUnsigned(JsonObject evidence)
    {
        var unsigned = evidence.DeepClone().AsObject();
        unsigned.Remove("signature");
        return Encoding.UTF8.GetBytes(Canonical(unsigned));
    }

    static string WriteEvidence(DirectoryInfo directory, string name, JsonObject evidence)
    {
        var path = Path.Combine(directory.FullName, name);
        File.WriteAllText(path, evidence.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        return path;
    }

    sealed record SignedRun(JsonObject Evidence, string EvidencePath, string KeyPath, byte[] Seed, byte[] PublicKey);

    async Task<SignedRun> RunSigned(string evidenceName)
    {
        var (keyPath, seed) = WriteKey(dir.FullName, "run.key");
        var result = await Cli(RepoRoot(), "run", "--sign", keyPath, "examples/echo.json");
        Assert.True(result.Exit == 0, result.Err);
        var evidence = JsonNode.Parse(result.Out)!.AsObject();
        var path = WriteEvidence(dir, evidenceName, evidence);
        var publicKey = Ed25519.PublicKeyFromSeed(seed);
        AssertNoKeyMaterial(result, seed);
        return new(evidence, path, keyPath, seed, publicKey);
    }

    // AC1: the run prints a top-level signature object holding the public key and a base64
    // Ed25519 signature; the signature verifies against the canonical JSON of the other fields.
    [Fact]
    public async Task RunWithSign_EmitsVerifiableSignatureOverCanonicalUnsignedEvidence()
    {
        var (keyPath, seed) = WriteKey(dir.FullName, "run.key");
        var result = await Cli(RepoRoot(), "run", "--sign", keyPath, "examples/echo.json");

        Assert.Equal(0, result.Exit);
        var evidence = JsonNode.Parse(result.Out)!.AsObject();
        var signatureObject = Assert.IsType<JsonObject>(evidence["signature"]);
        Assert.Equal("Ed25519", signatureObject["algorithm"]!.GetValue<string>());

        var publicKey = Convert.FromBase64String(signatureObject["publicKey"]!.GetValue<string>());
        var signature = Convert.FromBase64String(signatureObject["signature"]!.GetValue<string>());
        Assert.Equal(Ed25519.PublicKeyFromSeed(seed), publicKey);
        Assert.Equal(Convert.ToBase64String(publicKey), evidence["signer"]!.GetValue<string>());
        Assert.Equal(Ed25519.SignatureSize, signature.Length);
        Assert.True(Ed25519.Verify(CanonicalUnsigned(evidence), signature, publicKey));

        // The signature covers the evidence: one changed byte breaks it.
        var changed = CanonicalUnsigned(evidence);
        changed[0] ^= 0x01;
        Assert.False(Ed25519.Verify(changed, signature, publicKey));
        AssertNoKeyMaterial(result, seed);
    }

    // AC2: valid signed evidence verifies; the private key material is not printed.
    [Fact]
    public async Task VerifyEvidence_OnValidSignedEvidence_PrintsSignatureAndFingerprintOk()
    {
        var signed = await RunSigned("signed.json");
        var result = await Cli(RepoRoot(), "verify-evidence", signed.EvidencePath);

        Assert.True(result.Exit == 0, result.Err);
        Assert.Contains("signature OK", result.Out, StringComparison.Ordinal);
        Assert.Contains("plan fingerprint OK", result.Out, StringComparison.Ordinal);
        AssertNoKeyMaterial(result, signed.Seed);
    }

    // AC3: changing one byte of planHash invalidates the signature and no OK line is printed.
    [Fact]
    public async Task VerifyEvidence_WhenPlanHashIsTampered_ReportsSignatureMismatch()
    {
        var signed = await RunSigned("signed.json");
        var original = signed.Evidence["planHash"]!.GetValue<string>();
        signed.Evidence["planHash"] = (original[0] == 'a' ? 'b' : 'a') + original[1..];
        var tampered = WriteEvidence(dir, "tampered.json", signed.Evidence);

        var result = await Cli(RepoRoot(), "verify-evidence", tampered);

        Assert.Equal(1, result.Exit);
        Assert.Contains("signature mismatch", result.Err, StringComparison.Ordinal);
        var combined = result.Out + result.Err;
        Assert.DoesNotContain("signature OK", combined, StringComparison.Ordinal);
        Assert.DoesNotContain("plan fingerprint OK", combined, StringComparison.Ordinal);
    }

    // AC4: a signature made by a different Ed25519 key (with the original public key still present)
    // is rejected and the diagnostic names the invalid signature or the mismatched public key.
    [Fact]
    public async Task VerifyEvidence_WhenSignatureComesFromAnotherKey_ReportsInvalidSignatureOrPublicKey()
    {
        var signed = await RunSigned("signed.json");
        var otherSeed = RandomNumberGenerator.GetBytes(32);
        var otherPublicKey = Ed25519.PublicKeyFromSeed(otherSeed);

        // (a) The signature value comes from another key while the original public key stays.
        var wrongSignature = Ed25519.Sign(CanonicalUnsigned(signed.Evidence), otherSeed);
        signed.Evidence["signature"]!.AsObject()["signature"] = Convert.ToBase64String(wrongSignature);
        var wrongKeyEvidence = WriteEvidence(dir, "wrong-key.json", signed.Evidence);

        var result = await Cli(RepoRoot(), "verify-evidence", wrongKeyEvidence);

        Assert.Equal(1, result.Exit);
        Assert.Contains("signature mismatch", result.Err, StringComparison.Ordinal);
        Assert.Contains("public key", result.Err, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("signature OK", result.Out + result.Err, StringComparison.Ordinal);

        // (b) The whole signature object is another key's self-consistent signature over the same
        // unsigned content. The signed `signer` field still names the original key, so it is refused.
        var swapped = JsonNode.Parse(File.ReadAllText(signed.EvidencePath))!.AsObject();
        var swappedSignature = Ed25519.Sign(CanonicalUnsigned(swapped), otherSeed);
        swapped["signature"] = new JsonObject
        {
            ["algorithm"] = "Ed25519",
            ["publicKey"] = Convert.ToBase64String(otherPublicKey),
            ["signature"] = Convert.ToBase64String(swappedSignature),
        };
        var swappedEvidence = WriteEvidence(dir, "swapped-signature.json", swapped);

        var swappedResult = await Cli(RepoRoot(), "verify-evidence", swappedEvidence);

        Assert.Equal(1, swappedResult.Exit);
        Assert.Contains("signature mismatch", swappedResult.Err, StringComparison.Ordinal);
        Assert.Contains("public key", swappedResult.Err, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("signature OK", swappedResult.Out + swappedResult.Err, StringComparison.Ordinal);
    }

    // AC5: the recorded commit is part of the environment; a changed commit is an environment mismatch.
    [Fact]
    public async Task VerifyEvidence_WhenCommitIsChanged_ReportsEnvironmentMismatch()
    {
        var signed = await RunSigned("signed.json");
        signed.Evidence["commit"] = new string('0', 40);
        var mismatch = WriteEvidence(dir, "environment-mismatch.json", signed.Evidence);

        var result = await Cli(RepoRoot(), "verify-evidence", mismatch);

        Assert.Equal(1, result.Exit);
        Assert.Contains("environment mismatch", result.Err, StringComparison.Ordinal);
        Assert.DoesNotContain("signature OK", result.Out + result.Err, StringComparison.Ordinal);
    }

    // AC6: a different key signs a review over canonical review content and writes it next to the
    // evidence; the review carries the reviewer's public key and no private key is printed.
    [Fact]
    public async Task Review_WithDifferentKey_WritesSignedReviewWithoutPrintingPrivateKey()
    {
        var signed = await RunSigned("signed.json");
        var (reviewerPath, reviewerSeed) = WriteKey(dir.FullName, "reviewer.key");
        var result = await Cli(RepoRoot(), "review", signed.EvidencePath, "--key", reviewerPath);

        Assert.True(result.Exit == 0, result.Err);
        var reviewPath = Path.Combine(dir.FullName, "signed.review.json");
        Assert.True(File.Exists(reviewPath));
        var review = JsonNode.Parse(File.ReadAllText(reviewPath))!.AsObject();

        var reviewerPublicKey = Ed25519.PublicKeyFromSeed(reviewerSeed);
        Assert.Equal(Convert.ToBase64String(reviewerPublicKey), review["reviewerPublicKey"]!.GetValue<string>());
        Assert.Equal(signed.Evidence["planHash"]!.GetValue<string>(), review["evidencePlanHash"]!.GetValue<string>());

        var signatureObject = review["signature"]!.AsObject();
        Assert.Equal(Convert.ToBase64String(reviewerPublicKey), signatureObject["publicKey"]!.GetValue<string>());
        var signature = Convert.FromBase64String(signatureObject["signature"]!.GetValue<string>());
        Assert.True(Ed25519.Verify(CanonicalUnsigned(review), signature, reviewerPublicKey));

        AssertNoKeyMaterial(result, reviewerSeed);
        AssertNoKeyMaterial(result, signed.Seed);
    }

    // AC7: the key that signed the run cannot review it; no review file is created or modified.
    [Fact]
    public async Task Review_WithRunKey_RefusesSelfReviewAndWritesNothing()
    {
        var signed = await RunSigned("signed.json");
        var reviewPath = Path.Combine(dir.FullName, "signed.review.json");

        var result = await Cli(RepoRoot(), "review", signed.EvidencePath, "--key", signed.KeyPath);
        Assert.Equal(1, result.Exit);
        Assert.Contains("self-review refused", result.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(reviewPath));

        // An existing review file is left exactly as it was.
        File.WriteAllText(reviewPath, "sentinel\n");
        var again = await Cli(RepoRoot(), "review", signed.EvidencePath, "--key", signed.KeyPath);
        Assert.Equal(1, again.Exit);
        Assert.Contains("self-review refused", again.Err, StringComparison.Ordinal);
        Assert.Equal("sentinel\n", File.ReadAllText(reviewPath));
    }

    // AC8: a key with mode 644 is refused before the plan is read or executed.
    [Fact]
    public async Task RunWithSign_WhenKeyIsNotMode600_IsRefusedAndRunsNoStep()
    {
        if (OperatingSystem.IsWindows()) return;

        var (keyPath, seed) = WriteKey(dir.FullName, "unsafe.key",
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        var planPath = Path.Combine(dir.FullName, "plan.json");
        File.WriteAllText(planPath,
            """{"steps":[{"id":"build","capability":"Fieri.Process.Run","arguments":{"command":"dotnet","argv":["build","Fieri.slnx"]}}]}""");

        var result = await Cli(RepoRoot(), "run", "--sign", keyPath, planPath);

        Assert.Equal(1, result.Exit);
        Assert.Contains("600", result.Err, StringComparison.Ordinal);
        Assert.Equal("", result.Out.Trim());
        Assert.Equal(0, result.ProcessCalls);
        AssertNoKeyMaterial(result, seed);
    }

    // AC8 (documentation): the signed evidence contract is written down in README and docs/.
    [Fact]
    public void ReadmeAndDocs_DescribeTheSignedEvidenceContract()
    {
        var readme = File.ReadAllText(Path.Combine(RepoRoot(), "README.md"));
        foreach (var token in new[] { "--sign", "verify-evidence", "review", "mode 600", "self-review" })
            Assert.Contains(token, readme, StringComparison.OrdinalIgnoreCase);

        var docPath = Path.Combine(RepoRoot(), "docs", "SIGNED-EVIDENCE.md");
        Assert.True(File.Exists(docPath));
        var doc = File.ReadAllText(docPath);
        foreach (var token in new[] { "--sign", "verify-evidence", "review", "canonical", "mode 600", "self-review" })
            Assert.Contains(token, doc, StringComparison.OrdinalIgnoreCase);
    }
}
