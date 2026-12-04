using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Core;
using Xunit;

// T-FIE-18: durable approved memory. FileSkillStore is append-only; a candidate (plan + fingerprint)
// is approved only by a fieri review signed by a key different from the run's key; revocation is by
// fingerprint; reuse needs a matching fingerprint and a replay check against the current policy.
public sealed class SkillStoreTests : IDisposable
{
    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("fieri-skill-");

    public void Dispose()
    {
        try { dir.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static string RepoRoot()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "Fieri.slnx"))) return current.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    internal static string EchoPlanJson => File.ReadAllText(Path.Combine(RepoRoot(), "examples", "echo.json"));

    const string OtherPlanJson = """{"steps":[{"id":"two","capability":"echo","arguments":{"message":"a different plan"}}]}""";

    internal static SigningKey Key(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return SigningKey.Load(path);
    }

    // Signed run evidence for a plan, shaped like a fieri run manifest.
    internal static JsonObject SignedEvidence(string planJson, SigningKey runKey, bool succeeded = true)
    {
        var evidence = new JsonObject
        {
            ["schemaVersion"] = EvidenceManifest.SchemaVersion,
            ["plan"] = "examples/echo.json",
            ["planHash"] = FileSkillStore.FingerprintOf(PlanCodec.Parse(planJson)),
            ["commit"] = null,
            ["status"] = succeeded ? "Completed" : "StepFailed",
            ["succeeded"] = succeeded,
            ["steps"] = new JsonArray(),
        };
        EvidenceSigning.Sign(evidence, runKey);
        return evidence;
    }

    // A review in the shape `fieri review` writes (T-FIE-17), signed by any key, including the run's own.
    internal static JsonObject Review(JsonObject evidence, SigningKey reviewer)
    {
        Assert.True(EvidenceSigning.TryVerify(evidence, out _, out var evidenceSignature, out _));
        var review = new JsonObject
        {
            ["schemaVersion"] = EvidenceManifest.SchemaVersion,
            ["kind"] = "review",
            ["evidence"] = "evidence.json",
            ["evidencePlanHash"] = evidence["planHash"]?.GetValue<string>(),
            ["evidenceCommit"] = null,
            ["evidenceSignature"] = Convert.ToBase64String(evidenceSignature),
            ["reviewerPublicKey"] = reviewer.PublicKeyBase64,
        };
        var signature = reviewer.Sign(CanonicalJson.Utf8(review));
        review["signature"] = new JsonObject
        {
            ["algorithm"] = EvidenceSigning.Algorithm,
            ["publicKey"] = reviewer.PublicKeyBase64,
            ["signature"] = Convert.ToBase64String(signature),
        };
        return review;
    }

    FileSkillStore NewStore() => new(Path.Combine(dir.FullName, "skills.jsonl"));

    static RunPolicy Allow(string root, params string[] capabilities) => new(capabilities, [root], false);

    // Adds examples/echo.json and approves it with run key A and review key B.
    (FileSkillStore Store, string Fingerprint, SigningKey A, SigningKey B) ApprovedEcho()
    {
        var store = NewStore();
        var a = Key(dir.FullName, "a.key");
        var b = Key(dir.FullName, "b.key");
        var fingerprint = store.Add(EchoPlanJson).Fingerprint;
        var evidence = SignedEvidence(EchoPlanJson, a);
        var approval = store.Approve(fingerprint, evidence, Review(evidence, b));
        Assert.True(approval.Approved, approval.Error);
        return (store, fingerprint, a, b);
    }

    static (CapabilityRegistry Registry, Func<int> Calls) CountingEcho()
    {
        var calls = 0;
        var registry = new CapabilityRegistry();
        var schema = new ObjectSchema(new SchemaField("message", SchemaType.String));
        registry.Register("echo", schema, schema, CapabilityEffect.None, (value, _) =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult(value.Clone());
        });
        return (registry, () => Volatile.Read(ref calls));
    }

    [Fact]
    public void Add_IsPending_FingerprintIsThePlanHash()
    {
        var store = NewStore();
        var entry = store.Add(EchoPlanJson, out var added);
        Assert.True(added);
        Assert.Equal(SkillStatus.Pending, entry.Status);
        Assert.False(entry.Approved);
        Assert.Equal(PlanFingerprint.Compute(PlanCodec.Parse(EchoPlanJson)).ToLowerInvariant(), entry.Fingerprint);
        Assert.Equal(64, entry.Fingerprint.Length);
        Assert.Equal(["echo"], entry.Capabilities);
        Assert.Null(entry.ApprovingKey);
        var listed = Assert.Single(store.List());
        Assert.Equal(entry.Fingerprint, listed.Fingerprint);
        Assert.False(listed.Approved);
    }

    [Fact]
    public void Add_SamePlanTwice_AppendsNothing_AndReturnsTheEntry()
    {
        var store = NewStore();
        var first = store.Add(EchoPlanJson);
        var before = File.ReadAllBytes(store.Path);
        var second = store.Add(EchoPlanJson, out var added);
        Assert.False(added);
        Assert.Equal(first.Fingerprint, second.Fingerprint);
        Assert.Equal(before, File.ReadAllBytes(store.Path));
    }

    [Fact]
    public void Add_InvalidPlan_Refused()
    {
        var store = NewStore();
        Assert.Throws<SkillStoreException>(() => store.Add("not json"));
        Assert.Throws<SkillStoreException>(() => store.Add("""{"steps":[{"id":"a","capability":"echo","arguments":{}},{"id":"a","capability":"echo","arguments":{}}]}"""));
        Assert.Empty(store.List());
    }

    // AC2: a plan whose evidence is signed with key K, approved with a review signed by K, is not approved.
    [Fact]
    public void SelfApproval_IsRefused()
    {
        var store = NewStore();
        using var k = Key(dir.FullName, "k.key");
        var fingerprint = store.Add(EchoPlanJson).Fingerprint;
        var evidence = SignedEvidence(EchoPlanJson, k);
        var before = File.ReadAllBytes(store.Path);

        var result = store.Approve(fingerprint, evidence, Review(evidence, k));

        Assert.False(result.Approved);
        Assert.Contains("self-approval", result.Error);
        Assert.DoesNotContain(store.List(), e => e.Approved);
        Assert.Equal(SkillStatus.Pending, store.Find(fingerprint)!.Status);
        Assert.Null(store.Find(fingerprint)!.ApprovingKey);
        Assert.Equal(before, File.ReadAllBytes(store.Path));
        // A fresh reader of the same file sees no approval either.
        Assert.DoesNotContain(new FileSkillStore(store.Path).List(), e => e.Approved);
    }

    [Fact]
    public void Approve_CrossKey_Approves_AndRecordsBothKeys()
    {
        var (store, fingerprint, a, b) = ApprovedEcho();
        using (a) using (b)
        {
            var entry = new FileSkillStore(store.Path).Find(fingerprint);
            Assert.NotNull(entry);
            Assert.True(entry.Approved);
            Assert.Equal(a.PublicKeyBase64, entry.RunKey);
            Assert.Equal(b.PublicKeyBase64, entry.ApprovingKey);
        }
    }

    [Fact]
    public void Approve_ReviewOfOtherEvidence_OrOtherPlan_OrFailedRun_OrTampered_Refused()
    {
        var store = NewStore();
        using var a = Key(dir.FullName, "a.key");
        using var b = Key(dir.FullName, "b.key");
        var fingerprint = store.Add(EchoPlanJson).Fingerprint;
        var evidence = SignedEvidence(EchoPlanJson, a);
        var otherEvidence = SignedEvidence(OtherPlanJson, a);
        var failed = SignedEvidence(EchoPlanJson, a, succeeded: false);
        var tampered = Review(evidence, b);
        tampered["evidenceCommit"] = "0000000";

        Assert.False(store.Approve(fingerprint, evidence, Review(otherEvidence, b)).Approved);
        Assert.False(store.Approve(fingerprint, otherEvidence, Review(otherEvidence, b)).Approved);
        Assert.False(store.Approve(fingerprint, failed, Review(failed, b)).Approved);
        Assert.False(store.Approve(fingerprint, evidence, tampered).Approved);
        Assert.False(store.Approve(new string('0', 64), evidence, Review(evidence, b)).Approved);

        Assert.Equal(SkillStatus.Pending, store.Find(fingerprint)!.Status);
        Assert.Single(File.ReadAllLines(store.Path));
    }

    // AC3: approved with run key A and review key B, revoked by fingerprint, then a new run with the
    // same fingerprint does not match.
    [Fact]
    public void RevokedSkill_IsNotReused()
    {
        var (store, fingerprint, a, b) = ApprovedEcho();
        using (a) using (b)
        {
            var newRun = PlanCodec.Parse(EchoPlanJson);
            Assert.Equal(fingerprint, FileSkillStore.FingerprintOf(newRun));
            Assert.True(store.Matches(fingerprint, newRun));
            var before = File.ReadAllBytes(store.Path);

            var revoked = store.Revoke(fingerprint, "superseded");

            Assert.True(revoked.Revoked);
            Assert.False(store.Matches(fingerprint, newRun));
            Assert.False(store.CanReplay(fingerprint, Allow(dir.FullName, "echo")));
            Assert.Equal("superseded", Assert.Single(store.List()).RevokeReason);
            // Append-only: the earlier records are kept byte for byte and one line is added.
            var after = File.ReadAllBytes(store.Path);
            Assert.Equal(before, after[..before.Length]);
            Assert.Equal(3, File.ReadAllLines(store.Path).Length);
            // A revoked skill cannot be approved again.
            var evidence = SignedEvidence(EchoPlanJson, a);
            Assert.False(store.Approve(fingerprint, evidence, Review(evidence, b)).Approved);
            Assert.False(store.Matches(fingerprint, newRun));
        }
    }

    // AC4: an approved echo skill is refused under an allow-list of only noop, and no plan executes.
    [Fact]
    public async Task NarrowedPolicy_RefusesReuse()
    {
        var (store, fingerprint, a, b) = ApprovedEcho();
        using (a) using (b)
        {
            Assert.Contains("echo", store.Find(fingerprint)!.Capabilities);
            var (registry, calls) = CountingEcho();
            var noopOnly = Allow(dir.FullName, "noop");

            Assert.False(store.CanReplay(fingerprint, noopOnly));
            var replay = await store.ReplayAsync(fingerprint, noopOnly, new PlanExecutor(registry));

            Assert.False(replay.Allowed);
            Assert.Null(replay.Evidence);
            Assert.Contains("echo", replay.Reason);
            Assert.Equal(0, calls());
        }
    }

    [Fact]
    public async Task Replay_UnderTheOriginalPolicy_Runs()
    {
        var (store, fingerprint, a, b) = ApprovedEcho();
        using (a) using (b)
        {
            var (registry, calls) = CountingEcho();
            var echo = Allow(dir.FullName, "echo");
            Assert.True(store.CanReplay(fingerprint, echo));
            var replay = await store.ReplayAsync(fingerprint, echo, new PlanExecutor(registry));
            Assert.True(replay.Allowed);
            Assert.True(replay.Evidence!.Succeeded);
            Assert.Equal(1, calls());
        }
    }

    [Fact]
    public void Matches_DifferentPlanOrPending_False()
    {
        var store = NewStore();
        var fingerprint = store.Add(EchoPlanJson).Fingerprint;
        Assert.False(store.Matches(fingerprint, PlanCodec.Parse(EchoPlanJson)));
        Assert.False(store.CanReplay(fingerprint, Allow(dir.FullName, "echo")));

        var (approved, approvedFingerprint, a, b) = ApprovedEcho();
        using (a) using (b)
            Assert.False(approved.Matches(approvedFingerprint, PlanCodec.Parse(OtherPlanJson)));
    }

    // An approval written into the file by hand, with a self-signed review, is not trusted.
    [Fact]
    public void ForgedApprovalLine_MakesStoreInvalid_AndReuseFalse()
    {
        var store = NewStore();
        using var k = Key(dir.FullName, "k.key");
        var fingerprint = store.Add(EchoPlanJson).Fingerprint;
        var evidence = SignedEvidence(EchoPlanJson, k);
        var forged = new JsonObject
        {
            ["kind"] = "approved",
            ["fingerprint"] = fingerprint,
            ["evidence"] = evidence,
            ["review"] = Review(evidence, k),
            ["at"] = "2026-01-01T00:00:00.000Z",
        };
        File.AppendAllText(store.Path, forged.ToJsonString() + "\n");

        Assert.Throws<SkillStoreException>(() => store.List());
        Assert.False(store.Matches(fingerprint, PlanCodec.Parse(EchoPlanJson)));
        Assert.False(store.CanReplay(fingerprint, Allow(dir.FullName, "echo")));
    }

    [Fact]
    public void StoreThatIsASymlink_Refused()
    {
        if (OperatingSystem.IsWindows()) return;
        var target = Path.Combine(dir.FullName, "target.jsonl");
        File.WriteAllText(target, "");
        var link = Path.Combine(dir.FullName, "link.jsonl");
        File.CreateSymbolicLink(link, target);
        Assert.Throws<SkillStoreException>(() => new FileSkillStore(link).Add(EchoPlanJson));
        Assert.Equal("", File.ReadAllText(target));
    }
}
