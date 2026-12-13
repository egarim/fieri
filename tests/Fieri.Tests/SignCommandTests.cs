using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// T-FIE-31: "fieri sign" signs evidence produced elsewhere after checking it, and runs nothing.
// AC1  checked unsigned evidence signs and verify-evidence accepts it, with and without --trusted-keys.
// AC2  the signed payload records "host-checked" / "checker", never "host-run"; verify prints the
//      attestation kind; --require host-run refuses host-checked evidence with a reason.
// AC3  schema-invalid evidence, a planHash mismatch and an output-hash mismatch are refused, named,
//      and write no output.
// AC4  already-signed evidence and evidence altered after signing are refused and write no output.
// AC5  a key file that is not mode 600 is refused before any signing; nothing is written.
// AC6  signing executes no plan step: a would-be marker file never appears and no process runs.
// AC7  docs/SIGNED-EVIDENCE.md describes the command, both attestations and what the signature asserts.
public sealed class SignCommandTests : IDisposable
{
    readonly DirectoryInfo dir = PlatformFacts.CreateTempSubdirectory("fieri-sign-");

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

    (string Path, byte[] Seed) WriteKey(string name, UnixFileMode? mode = null)
    {
        var seed = RandomNumberGenerator.GetBytes(32);
        var path = Path.Combine(dir.FullName, name);
        File.WriteAllText(path, Convert.ToBase64String(seed) + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, mode ?? (UnixFileMode.UserRead | UnixFileMode.UserWrite));
        return (path, seed);
    }

    static string WriteTrustedKeys(DirectoryInfo directory, string name, string keyId, byte[] publicKey, string owner)
    {
        var path = Path.Combine(directory.FullName, name);
        File.WriteAllText(path, new JsonObject
        {
            ["keys"] = new JsonArray(new JsonObject
            {
                ["keyId"] = keyId,
                ["publicKey"] = Convert.ToBase64String(publicKey),
                ["owner"] = owner,
            }),
        }.ToJsonString());
        return path;
    }

    static string WriteText(DirectoryInfo directory, string name, string text)
    {
        var path = Path.Combine(directory.FullName, name);
        File.WriteAllText(path, text);
        return path;
    }

    const string EchoPlan = """{"steps":[{"id":"one","capability":"echo","arguments":{"message":"hello"}}]}""";

    // A plan that would create a marker file if any step were executed.
    const string MarkerPlan =
        """{"steps":[{"id":"touch","capability":"Fieri.Process.Run","arguments":{"command":"sh","argv":["-c","touch marker.txt"]}}]}""";

    static string PlanHash(string planJson) => PlanFingerprint.Compute(PlanCodec.Parse(planJson)).ToLowerInvariant();

    // A minimal but schema-valid manifest, as evidence made elsewhere would arrive.
    static JsonObject Evidence(string plan, string planHash, JsonArray? outputs = null, string stepName = "one")
    {
        var evidence = new JsonObject
        {
            ["schemaVersion"] = EvidenceManifest.SchemaVersion,
            ["executor"] = "Fieri.Core.PlanExecutor",
            ["plan"] = plan,
            ["commit"] = null,
            ["planHash"] = planHash,
            ["status"] = "Completed",
            ["succeeded"] = true,
            ["error"] = null,
            ["capabilities"] = new JsonArray(),
            ["steps"] = new JsonArray(new JsonObject
            {
                ["name"] = stepName,
                ["capability"] = "echo",
                ["command"] = null,
                ["argv"] = null,
                ["result"] = "passed",
                ["exitCode"] = null,
                ["error"] = null,
            }),
        };
        if (outputs is not null) evidence["outputs"] = outputs;
        return evidence;
    }

    static string WriteEvidence(DirectoryInfo directory, string name, JsonObject evidence)
    {
        var path = Path.Combine(directory.FullName, name);
        File.WriteAllText(path, evidence.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        return path;
    }

    static string Sha256Of(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    static JsonArray Outputs(string path, string sha256) =>
        new JsonArray(new JsonObject { ["path"] = path, ["sha256"] = sha256 });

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

    // AC1: well-formed evidence whose planHash and listed output hash match signs, and the signature
    // is accepted by verify-evidence both without and with a trusted-keys list naming the key.
    [Fact]
    public async Task SignedEvidenceVerifiesWithAndWithoutTrustedKeys()
    {
        WriteText(dir, "plan.json", EchoPlan);
        var artifact = WriteText(dir, "artifact.txt", "the built artifact\n");
        var evidence = Evidence("plan.json", PlanHash(EchoPlan), Outputs("artifact.txt", Sha256Of(artifact)));
        WriteEvidence(dir, "unsigned.json", evidence);
        var (keyPath, seed) = WriteKey("checker.key");
        var publicKey = Ed25519.PublicKeyFromSeed(seed);

        var signed = await Cli(dir.FullName, "sign", "unsigned.json", "--key", keyPath, "--out", "signed.json");
        Assert.True(signed.Exit == 0, signed.Err);
        Assert.True(File.Exists(Path.Combine(dir.FullName, "signed.json")));
        AssertNoKeyMaterial(signed, seed);

        var plain = await Cli(dir.FullName, "verify-evidence", "signed.json");
        Assert.True(plain.Exit == 0, plain.Err);
        Assert.Contains("signature OK", plain.Out, StringComparison.Ordinal);
        Assert.Contains("plan fingerprint OK", plain.Out, StringComparison.Ordinal);

        var keys = WriteTrustedKeys(dir, "keys.json", "checker", publicKey, "Host Checker");
        var withKeys = await Cli(dir.FullName, "verify-evidence", "--trusted-keys", keys, "signed.json");
        Assert.True(withKeys.Exit == 0, withKeys.Err);
        Assert.Contains("signature OK", withKeys.Out, StringComparison.Ordinal);
        Assert.Contains("signed by known key 'checker' (owner: Host Checker)", withKeys.Out, StringComparison.Ordinal);
        Assert.Contains("plan fingerprint OK", withKeys.Out, StringComparison.Ordinal);
        AssertNoKeyMaterial(withKeys, seed);
    }

    // AC2: the signed bytes carry attestation "host-checked" and signerRole "checker", never
    // "host-run", and verify-evidence prints the attestation kind.
    [Fact]
    public async Task HostCheckedAttestationIsRecorded()
    {
        WriteText(dir, "plan.json", EchoPlan);
        var evidence = Evidence("plan.json", PlanHash(EchoPlan));
        WriteEvidence(dir, "unsigned.json", evidence);
        var (keyPath, _) = WriteKey("checker.key");

        var signed = await Cli(dir.FullName, "sign", "unsigned.json", "--key", keyPath, "--out", "signed.json");
        Assert.True(signed.Exit == 0, signed.Err);

        var text = File.ReadAllText(Path.Combine(dir.FullName, "signed.json"));
        var signedEvidence = JsonNode.Parse(text)!.AsObject();
        Assert.Equal(Attestation.HostChecked, signedEvidence["attestation"]!.GetValue<string>());
        Assert.Equal(Attestation.CheckerRole, signedEvidence["signerRole"]!.GetValue<string>());
        Assert.DoesNotContain(Attestation.HostRun, text, StringComparison.Ordinal);

        // The attestation fields are inside the signed bytes: the signature still verifies.
        Assert.True(EvidenceSigning.TryVerify(signedEvidence, out _, out _, out var error), error);

        var verify = await Cli(dir.FullName, "verify-evidence", "signed.json");
        Assert.True(verify.Exit == 0, verify.Err);
        Assert.Contains("attestation: host-checked", verify.Out, StringComparison.Ordinal);
    }

    // AC2: --require host-run accepts the legacy run path (no attestation means host-run) and refuses
    // host-checked evidence with a stated reason and no OK lines.
    [Fact]
    public async Task RequireHostRunRefusesHostChecked()
    {
        WriteText(dir, "plan.json", EchoPlan);
        var evidence = Evidence("plan.json", PlanHash(EchoPlan));
        WriteEvidence(dir, "unsigned.json", evidence);
        var (keyPath, _) = WriteKey("checker.key");

        var signed = await Cli(dir.FullName, "sign", "unsigned.json", "--key", keyPath, "--out", "signed.json");
        Assert.True(signed.Exit == 0, signed.Err);

        var refused = await Cli(dir.FullName, "verify-evidence", "--require", "host-run", "signed.json");
        Assert.Equal(1, refused.Exit);
        Assert.Contains("attestation required host-run", refused.Err, StringComparison.Ordinal);
        Assert.Contains("host-checked", refused.Err, StringComparison.Ordinal);
        Assert.Contains("did not run", refused.Err, StringComparison.Ordinal);
        Assert.DoesNotContain("signature OK", refused.Out + refused.Err, StringComparison.Ordinal);

        // Evidence signed by the run path carries no attestation field; it is host-run and is accepted.
        var run = await Cli(dir.FullName, "run", "--sign", keyPath, "plan.json");
        Assert.True(run.Exit == 0, run.Err);
        WriteText(dir, "run-evidence.json", run.Out);
        var runCheck = await Cli(dir.FullName, "verify-evidence", "--require", "host-run", "run-evidence.json");
        Assert.True(runCheck.Exit == 0, runCheck.Err);
        Assert.Contains("attestation: host-run", runCheck.Out, StringComparison.Ordinal);
    }

    // AC3: evidence that fails the published schema is refused, the reason names the check, no output.
    [Fact]
    public async Task RejectsMalformedEvidence()
    {
        WriteText(dir, "plan.json", EchoPlan);
        var evidence = Evidence("plan.json", PlanHash(EchoPlan));
        evidence.Remove("steps");
        WriteEvidence(dir, "malformed.json", evidence);
        var (keyPath, _) = WriteKey("checker.key");

        var result = await Cli(dir.FullName, "sign", "malformed.json", "--key", keyPath, "--out", "out.json");

        Assert.Equal(1, result.Exit);
        Assert.Contains("schema", result.Err, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("steps", result.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(dir.FullName, "out.json")));

        // A step that loses its required result field is refused too.
        var badStep = Evidence("plan.json", PlanHash(EchoPlan));
        badStep["steps"]!.AsArray()[0]!.AsObject().Remove("result");
        WriteEvidence(dir, "bad-step.json", badStep);
        var stepResult = await Cli(dir.FullName, "sign", "bad-step.json", "--key", keyPath, "--out", "out2.json");
        Assert.Equal(1, stepResult.Exit);
        Assert.Contains("schema", stepResult.Err, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("result", stepResult.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(dir.FullName, "out2.json")));
    }

    // AC3: a planHash that does not match the plan it names is refused and writes nothing.
    [Fact]
    public async Task RejectsPlanHashMismatch()
    {
        WriteText(dir, "plan.json", EchoPlan);
        var wrongHash = new string('0', 64);
        var evidence = Evidence("plan.json", wrongHash);
        WriteEvidence(dir, "bad-plan-hash.json", evidence);
        var (keyPath, _) = WriteKey("checker.key");

        var result = await Cli(dir.FullName, "sign", "bad-plan-hash.json", "--key", keyPath, "--out", "out.json");

        Assert.Equal(1, result.Exit);
        Assert.Contains("planHash", result.Err, StringComparison.Ordinal);
        Assert.Contains("does not match", result.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(dir.FullName, "out.json")));
    }

    // AC3: a listed output file whose content changed after the hash was recorded is refused.
    [Fact]
    public async Task RejectsOutputHashMismatch()
    {
        WriteText(dir, "plan.json", EchoPlan);
        var artifact = WriteText(dir, "artifact.txt", "the built artifact\n");
        var recorded = Sha256Of(artifact);
        var evidence = Evidence("plan.json", PlanHash(EchoPlan), Outputs("artifact.txt", recorded));
        WriteEvidence(dir, "bad-output.json", evidence);
        var (keyPath, _) = WriteKey("checker.key");

        // The file changed after its hash was recorded.
        File.WriteAllText(artifact, "a different artifact\n");

        var result = await Cli(dir.FullName, "sign", "bad-output.json", "--key", keyPath, "--out", "out.json");

        Assert.Equal(1, result.Exit);
        Assert.Contains("output hash mismatch", result.Err, StringComparison.Ordinal);
        Assert.Contains("artifact.txt", result.Err, StringComparison.Ordinal);
        Assert.Contains(recorded, result.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(dir.FullName, "out.json")));
    }

    // AC4: evidence that already carries a valid signature is refused and no second file is written.
    [Fact]
    public async Task RejectsAlreadySignedEvidence()
    {
        WriteText(dir, "plan.json", EchoPlan);
        WriteEvidence(dir, "unsigned.json", Evidence("plan.json", PlanHash(EchoPlan)));
        var (keyPath, _) = WriteKey("checker.key");

        var first = await Cli(dir.FullName, "sign", "unsigned.json", "--key", keyPath, "--out", "signed.json");
        Assert.True(first.Exit == 0, first.Err);

        var again = await Cli(dir.FullName, "sign", "signed.json", "--key", keyPath, "--out", "again.json");

        Assert.Equal(1, again.Exit);
        Assert.Contains("already signed", again.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(dir.FullName, "again.json")));
    }

    // AC4: evidence altered after signing no longer verifies and is refused; nothing is written.
    [Fact]
    public async Task RejectsTamperedEvidence()
    {
        WriteText(dir, "plan.json", EchoPlan);
        WriteEvidence(dir, "unsigned.json", Evidence("plan.json", PlanHash(EchoPlan)));
        var (keyPath, _) = WriteKey("checker.key");

        var first = await Cli(dir.FullName, "sign", "unsigned.json", "--key", keyPath, "--out", "signed.json");
        Assert.True(first.Exit == 0, first.Err);

        var tampered = JsonNode.Parse(File.ReadAllText(Path.Combine(dir.FullName, "signed.json")))!.AsObject();
        tampered["status"] = "Someone changed this after signing";
        WriteEvidence(dir, "tampered.json", tampered);

        var result = await Cli(dir.FullName, "sign", "tampered.json", "--key", keyPath, "--out", "out.json");

        Assert.Equal(1, result.Exit);
        Assert.Contains("signature", result.Err, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("altered after signing", result.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(dir.FullName, "out.json")));
    }

    // AC5: a key file that is not mode 600 is refused before any signing; no output appears.
    [Fact]
    public async Task RejectsKeyNotMode600()
    {
        if (OperatingSystem.IsWindows()) return;

        WriteText(dir, "plan.json", EchoPlan);
        WriteEvidence(dir, "unsigned.json", Evidence("plan.json", PlanHash(EchoPlan)));
        var (keyPath, seed) = WriteKey("unsafe.key",
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        var result = await Cli(dir.FullName, "sign", "unsigned.json", "--key", keyPath, "--out", "out.json");

        Assert.Equal(1, result.Exit);
        Assert.Contains("600", result.Err, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(dir.FullName, "out.json")));
        AssertNoKeyMaterial(result, seed);
    }

    // AC6: signing runs nothing. The named plan's step would create a marker file, but the marker
    // never appears and no process runner is called.
    [Fact]
    public async Task SignDoesNotExecutePlanSteps()
    {
        WriteText(dir, "touch-plan.json", MarkerPlan);
        var evidence = Evidence("touch-plan.json", PlanHash(MarkerPlan), stepName: "touch");
        evidence["steps"]!.AsArray()[0]!.AsObject()["capability"] = "Fieri.Process.Run";
        WriteEvidence(dir, "unsigned.json", evidence);
        var (keyPath, _) = WriteKey("checker.key");

        var marker = Path.Combine(dir.FullName, "marker.txt");
        Assert.False(File.Exists(marker));

        var result = await Cli(dir.FullName, "sign", "unsigned.json", "--key", keyPath, "--out", "signed.json");

        Assert.True(result.Exit == 0, result.Err);
        Assert.Equal(0, result.ProcessCalls);
        Assert.False(File.Exists(marker), "the plan step ran: its marker file exists.");
        Assert.True(File.Exists(Path.Combine(dir.FullName, "signed.json")));

        var verify = await Cli(dir.FullName, "verify-evidence", "signed.json");
        Assert.True(verify.Exit == 0, verify.Err);
    }

    // Security: a present but malformed attestation must fail closed. It is a number, not a string,
    // so it cannot be accepted and specifically must not fall back to "host-run" under --require.
    [Fact]
    public async Task RefusesMalformedAttestation()
    {
        WriteText(dir, "plan.json", EchoPlan);
        WriteEvidence(dir, "unsigned.json", Evidence("plan.json", PlanHash(EchoPlan)));
        var (keyPath, _) = WriteKey("checker.key");

        var signed = await Cli(dir.FullName, "sign", "unsigned.json", "--key", keyPath, "--out", "signed.json");
        Assert.True(signed.Exit == 0, signed.Err);

        var evidence = JsonNode.Parse(File.ReadAllText(Path.Combine(dir.FullName, "signed.json")))!.AsObject();
        evidence["attestation"] = 42;
        using (var key = SigningKey.Load(keyPath))
            EvidenceSigning.Sign(evidence, key);
        WriteEvidence(dir, "malformed-attestation.json", evidence);

        foreach (var args in new[]
                 {
                     new[] { "verify-evidence", "malformed-attestation.json" },
                     new[] { "verify-evidence", "--require", "host-run", "malformed-attestation.json" },
                 })
        {
            var result = await Cli(dir.FullName, args);
            Assert.Equal(1, result.Exit);
            Assert.Contains("attestation malformed", result.Err, StringComparison.Ordinal);
            Assert.Contains("42", result.Err, StringComparison.Ordinal);
            Assert.DoesNotContain("signature OK", result.Out + result.Err, StringComparison.Ordinal);
        }
    }

    // Security: the schema validator must fail closed. A schema that uses a keyword outside the
    // enforced subset cannot be checked, so validation is refused instead of asserting the check.
    // T-FIE-35: sign no longer reads a schema from the working folder, so the validator is given the
    // schema directly; the schema built into Fieri.Core passes the same check.
    [Fact]
    public void RefusesSchemaWithUnsupportedKeyword()
    {
        var schema = JsonNode.Parse("""
            {
              "type": "object",
              "required": ["schemaVersion", "steps"],
              "properties": {
                "schemaVersion": { "type": "string", "const": "1.0" },
                "steps": { "type": "array", "items": { "type": "object" }, "enum": [] }
              }
            }
            """);

        var ex = Assert.Throws<HostSigningException>(() =>
            EvidenceSchema.Validate(schema, Evidence("plan.json", PlanHash(EchoPlan))));

        Assert.Contains("unsupported keyword", ex.Message, StringComparison.Ordinal);
        Assert.Contains("enum", ex.Message, StringComparison.Ordinal);
        Assert.Empty(EvidenceSchema.Validate(EvidenceSchema.Embedded(), Evidence("plan.json", PlanHash(EchoPlan))));
    }

    // T-FIE-35: a schema file that accepts everything. If sign read it, any evidence would pass.
    const string HostileSchema = "{}";

    static JsonObject EvidenceWithoutSteps()
    {
        var evidence = Evidence("plan.json", PlanHash(EchoPlan));
        evidence.Remove("steps");
        return evidence;
    }

    // Signs the given evidence inside workDirectory with a fresh key kept outside it.
    async Task<CliResult> SignIn(DirectoryInfo workDirectory, JsonObject evidence, string keyName)
    {
        WriteText(workDirectory, "plan.json", EchoPlan);
        WriteEvidence(workDirectory, "unsigned.json", evidence);
        var (keyPath, _) = WriteKey(keyName);
        return await Cli(workDirectory.FullName, "sign", "unsigned.json", "--key", keyPath, "--out", "out.json");
    }

    // T-FIE-35 AC3: a hostile docs/evidence-schema.json in the working folder is ignored; evidence the
    // built-in schema rejects is still refused with the same exit code and message as without it.
    [Fact]
    public async Task HostileSchemaInWorkingFolderIsIgnored()
    {
        Assert.Empty(EvidenceSchema.Validate(JsonNode.Parse(HostileSchema), EvidenceWithoutSteps()));
        Assert.NotEmpty(EvidenceSchema.Validate(EvidenceSchema.Embedded(), EvidenceWithoutSteps()));

        var clean = dir.CreateSubdirectory("clean");
        var baseline = await SignIn(clean, EvidenceWithoutSteps(), "clean-checker.key");

        var hostile = dir.CreateSubdirectory("hostile");
        hostile.CreateSubdirectory("docs");
        WriteText(hostile, "docs/evidence-schema.json", HostileSchema);
        var result = await SignIn(hostile, EvidenceWithoutSteps(), "hostile-checker.key");

        Assert.Equal(1, baseline.Exit);
        Assert.Contains("schema", baseline.Err, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("steps", baseline.Err, StringComparison.Ordinal);
        Assert.Equal(baseline.Exit, result.Exit);
        Assert.Equal(baseline.Err, result.Err);
        Assert.Equal(baseline.Out, result.Out);
        Assert.False(File.Exists(Path.Combine(hostile.FullName, "out.json")));
    }

    // T-FIE-35 AC4: the same hostile file in a parent folder of the working folder changes nothing:
    // rejected evidence is refused identically, and valid evidence still signs.
    [Fact]
    public async Task HostileSchemaInParentFolderIsIgnored()
    {
        var cleanWork = dir.CreateSubdirectory("clean").CreateSubdirectory("work");
        var hostileRoot = dir.CreateSubdirectory("hostile");
        hostileRoot.CreateSubdirectory("docs");
        WriteText(hostileRoot, "docs/evidence-schema.json", HostileSchema);
        var hostileWork = hostileRoot.CreateSubdirectory("work");

        var baseline = await SignIn(cleanWork, EvidenceWithoutSteps(), "clean-checker.key");
        var result = await SignIn(hostileWork, EvidenceWithoutSteps(), "hostile-checker.key");

        Assert.Equal(1, baseline.Exit);
        Assert.Contains("steps", baseline.Err, StringComparison.Ordinal);
        Assert.Equal(baseline.Exit, result.Exit);
        Assert.Equal(baseline.Err, result.Err);
        Assert.Equal(baseline.Out, result.Out);
        Assert.False(File.Exists(Path.Combine(hostileWork.FullName, "out.json")));

        var validBaseline = await SignIn(cleanWork, Evidence("plan.json", PlanHash(EchoPlan)), "clean-valid.key");
        var valid = await SignIn(hostileWork, Evidence("plan.json", PlanHash(EchoPlan)), "hostile-valid.key");
        Assert.True(validBaseline.Exit == 0, validBaseline.Err);
        Assert.True(valid.Exit == 0, valid.Err);
        Assert.Equal(validBaseline.Err, valid.Err);
        Assert.True(File.Exists(Path.Combine(hostileWork.FullName, "out.json")));
    }

    // AC7: the reviewer-facing document names the command, both attestation kinds, the checks the
    // signature asserts and the fact that nothing runs; the README lists the command.
    [Fact]
    public void DocsDescribeSignSubcommandAndAttestations()
    {
        var readme = File.ReadAllText(Path.Combine(RepoRoot(), "README.md"));
        Assert.Contains("fieri sign", readme, StringComparison.OrdinalIgnoreCase);

        var doc = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "SIGNED-EVIDENCE.md"));
        foreach (var token in new[]
                 {
                     "fieri sign", "host-checked", "host-run", "--require host-run", "evidence-schema.json",
                     "planHash", "output hash", "nothing run",
                 })
            Assert.Contains(token, doc, StringComparison.OrdinalIgnoreCase);
    }
}
