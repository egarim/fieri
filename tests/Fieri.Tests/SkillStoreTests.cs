using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Core;
using Xunit;

// T-FIE-18: durable approved memory. The skill store (FileSkillStore, MemorySkillStore) is append-only; a candidate (plan + fingerprint)
// is approved only by a fieri review signed by a key different from the run's key; revocation is by
// fingerprint; reuse needs a matching fingerprint and a replay check against the current policy.
public sealed class SkillStoreTests : IDisposable
{
    readonly DirectoryInfo dir = PlatformFacts.CreateTempSubdirectory("fieri-skill-");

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

    // AC1: two Ed25519 keys, run key A and approver key B. The candidate (plan plus fingerprint) is signed
    // by B in a review of A's run; approve is called with A's signed evidence as the run; the candidate is
    // added as an approved record with its fingerprint.
    [Fact]
    public void Approve_CandidateSignedByOtherKey_IsAddedAsApprovedRecord()
    {
        var store = new MemorySkillStore();
        using var a = Key(dir.FullName, "a.key");
        using var b = Key(dir.FullName, "b.key");
        Assert.NotEqual(a.PublicKeyBase64, b.PublicKeyBase64);
        var fingerprint = SkillStore.FingerprintOf(PlanCodec.Parse(EchoPlanJson));
        var evidence = SignedEvidence(EchoPlanJson, a);
        var candidateReview = Review(evidence, b);
        Assert.Equal(fingerprint, candidateReview["evidencePlanHash"]!.GetValue<string>());

        Assert.True(store.TryApprove(EchoPlanJson, evidence, candidateReview, out var approval), approval.Error);

        Assert.True(approval.Approved);
        Assert.Equal(fingerprint, approval.Fingerprint);
        var record = Assert.Single(store.List());
        Assert.Equal(fingerprint, record.Fingerprint);
        Assert.Equal(SkillStatus.Approved, record.Status);
        Assert.True(record.Approved);
        Assert.Equal(a.PublicKeyBase64, record.RunKey);
        Assert.Equal(b.PublicKeyBase64, record.ApprovingKey);
        // One candidate record and one approval record, both under the fingerprint.
        Assert.Equal(["candidate", "approved"], store.Records.Select(r => JsonNode.Parse(r)!["kind"]!.GetValue<string>()));
        Assert.All(store.Records, r => Assert.Equal(fingerprint, JsonNode.Parse(r)!["fingerprint"]!.GetValue<string>()));
    }

    // AC2: the candidate is signed by the same run key A that signs the run; approve returns false and the
    // store remains empty.
    [Fact]
    public void SelfApproval_ReturnsFalse_AndStoreStaysEmpty()
    {
        var store = new MemorySkillStore();
        using var a = Key(dir.FullName, "a.key");
        var evidence = SignedEvidence(EchoPlanJson, a);

        var approved = store.TryApprove(EchoPlanJson, evidence, Review(evidence, a), out var approval);

        Assert.False(approved);
        Assert.False(approval.Approved);
        Assert.Contains("self-approval", approval.Error);
        Assert.Empty(store.List());
        Assert.Empty(store.Records);
        Assert.Null(store.Find(approval.Fingerprint));
        Assert.False(store.CanReplay(approval.Fingerprint, Allow(dir.FullName, "echo")));
    }

    // The same refusal against an existing Pending candidate in a file store writes nothing.
    [Fact]
    public void SelfApproval_OfPendingCandidate_WritesNothing()
    {
        var store = NewStore();
        using var k = Key(dir.FullName, "k.key");
        var fingerprint = store.Add(EchoPlanJson).Fingerprint;
        var evidence = SignedEvidence(EchoPlanJson, k);
        var before = File.ReadAllBytes(store.Path);

        var result = store.Approve(fingerprint, evidence, Review(evidence, k));

        Assert.False(result.Approved);
        Assert.Contains("self-approval", result.Error);
        Assert.False(store.TryApprove(EchoPlanJson, evidence, Review(evidence, k), out _));
        Assert.DoesNotContain(store.List(), e => e.Approved);
        Assert.Equal(SkillStatus.Pending, store.Find(fingerprint)!.Status);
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
            Assert.Equal(fingerprint, entry.Fingerprint);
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
        Assert.False(store.TryApprove(OtherPlanJson, evidence, Review(evidence, b), out _));
        Assert.False(store.TryApprove("not json", evidence, Review(evidence, b), out _));

        Assert.Equal(SkillStatus.Pending, store.Find(fingerprint)!.Status);
        Assert.Single(File.ReadAllLines(store.Path));
    }

    // AC3: approved through a review signed by other key B, then revoked by fingerprint: the candidate is
    // absent from the store's list and cannot be reused.
    [Fact]
    public void Revoke_ByFingerprint_RemovesFromList_AndCannotBeReused()
    {
        var store = new MemorySkillStore();
        using var a = Key(dir.FullName, "a.key");
        using var b = Key(dir.FullName, "b.key");
        var evidence = SignedEvidence(EchoPlanJson, a);
        Assert.True(store.TryApprove(EchoPlanJson, evidence, Review(evidence, b), out var approval), approval.Error);
        var fingerprint = approval.Fingerprint;
        var newRun = PlanCodec.Parse(EchoPlanJson);
        Assert.Contains(store.List(), e => e.Fingerprint == fingerprint);
        Assert.True(store.Matches(fingerprint, newRun));

        var revoked = store.Revoke(fingerprint, "superseded");

        Assert.True(revoked.Revoked);
        Assert.DoesNotContain(store.List(), e => e.Fingerprint == fingerprint);
        Assert.Empty(store.List());
        // Cannot be reused: no match, no replay, and no second approval of the same fingerprint.
        Assert.False(store.Matches(fingerprint, newRun));
        Assert.False(store.CanReplay(fingerprint, Allow(dir.FullName, "echo")));
        var again = SignedEvidence(EchoPlanJson, a);
        Assert.False(store.TryApprove(EchoPlanJson, again, Review(again, b), out _));
        Assert.False(store.Approve(fingerprint, again, Review(again, b)).Approved);
        Assert.Throws<SkillStoreException>(() => store.Revoke(fingerprint));
        Assert.DoesNotContain(store.List(), e => e.Fingerprint == fingerprint);
        Assert.Equal(SkillStatus.Revoked, store.Find(fingerprint)!.Status);
    }

    // Revocation in the file store is an appended line; earlier records are kept byte for byte.
    [Fact]
    public void Revoke_InFileStore_IsAppendOnly_AndHiddenFromAFreshReader()
    {
        var (store, fingerprint, a, b) = ApprovedEcho();
        using (a) using (b)
        {
            var before = File.ReadAllBytes(store.Path);
            store.Revoke(fingerprint, "superseded");
            var after = File.ReadAllBytes(store.Path);
            Assert.Equal(before, after[..before.Length]);
            Assert.Equal(3, File.ReadAllLines(store.Path).Length);
            var fresh = new FileSkillStore(store.Path);
            Assert.DoesNotContain(fresh.List(), e => e.Fingerprint == fingerprint);
            Assert.Equal("superseded", fresh.Find(fingerprint)!.RevokeReason);
            Assert.False(fresh.Matches(fingerprint, PlanCodec.Parse(EchoPlanJson)));
        }
    }

    // AC4: reuse is attempted after the fingerprint was revoked: the replay check returns false and no
    // executable plan is produced (nothing runs).
    [Fact]
    public async Task RevokedFingerprint_ReplayCheckFalse_NoExecutablePlan()
    {
        var store = new MemorySkillStore();
        using var a = Key(dir.FullName, "a.key");
        using var b = Key(dir.FullName, "b.key");
        var evidence = SignedEvidence(EchoPlanJson, a);
        Assert.True(store.TryApprove(EchoPlanJson, evidence, Review(evidence, b), out var approval), approval.Error);
        var fingerprint = approval.Fingerprint;
        var echo = Allow(dir.FullName, "echo");
        Assert.True(store.CanReplay(fingerprint, echo));
        store.Revoke(fingerprint);
        var (registry, calls) = CountingEcho();

        var allowed = store.TryReplay(fingerprint, echo, out var skill, out var plan);
        var replay = await store.ReplayAsync(fingerprint, echo, new PlanExecutor(registry));

        Assert.False(allowed);
        Assert.Null(skill);
        Assert.Null(plan);
        Assert.False(store.CanReplay(fingerprint, echo));
        Assert.False(replay.Allowed);
        Assert.Null(replay.Evidence);
        Assert.Contains("revoked", replay.Reason);
        Assert.Equal(0, calls());
    }

    // AC5: after approval, the replay check with the exact matching fingerprint under a policy that allows
    // the capability returns the candidate; the same check under a narrowed policy that denies it is false.
    [Fact]
    public async Task ReplayCheck_ExactFingerprint_AllowedPolicyReturnsCandidate_NarrowedPolicyFalse()
    {
        var (store, fingerprint, a, b) = ApprovedEcho();
        using (a) using (b)
        {
            Assert.Equal(["echo"], store.Find(fingerprint)!.Capabilities);
            var allowsEcho = Allow(dir.FullName, "echo");

            Assert.True(store.TryReplay(fingerprint, allowsEcho, out var skill, out var plan));
            Assert.NotNull(skill);
            Assert.Equal(fingerprint, skill.Fingerprint);
            Assert.True(skill.Approved);
            Assert.NotNull(plan);
            Assert.Equal(fingerprint, SkillStore.FingerprintOf(plan));
            var (registry, calls) = CountingEcho();
            var ran = await store.ReplayAsync(fingerprint, allowsEcho, new PlanExecutor(registry));
            Assert.True(ran.Allowed);
            Assert.True(ran.Evidence!.Succeeded);
            Assert.Equal(1, calls());

            var narrowed = Allow(dir.FullName, "noop");

            Assert.False(store.TryReplay(fingerprint, narrowed, out var narrowedSkill, out var narrowedPlan));
            Assert.Null(narrowedSkill);
            Assert.Null(narrowedPlan);
            Assert.False(store.CanReplay(fingerprint, narrowed));
            var refused = await store.ReplayAsync(fingerprint, narrowed, new PlanExecutor(registry));
            Assert.False(refused.Allowed);
            Assert.Null(refused.Evidence);
            Assert.Contains("echo", refused.Reason);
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
