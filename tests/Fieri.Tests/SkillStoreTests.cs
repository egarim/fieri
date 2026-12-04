using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Fieri.Core;
using Xunit;

// T-FIE-18: durable approved memory. FileSkillStore is append-only; a candidate is approved only by a
// fieri review signed by a key different from the run's key; revocation is by fingerprint; reuse runs
// a replay check (status, plan hash, current policy).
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
        var plan = PlanCodec.Parse(planJson);
        var evidence = new JsonObject
        {
            ["schemaVersion"] = EvidenceManifest.SchemaVersion,
            ["plan"] = "examples/echo.json",
            ["planHash"] = PlanFingerprint.Compute(plan).ToLowerInvariant(),
            ["commit"] = null,
            ["status"] = succeeded ? "Completed" : "StepFailed",
            ["succeeded"] = succeeded,
            ["steps"] = new JsonArray(),
        };
        EvidenceSigning.Sign(evidence, runKey);
        return evidence;
    }

    FileSkillStore NewStore() => new(Path.Combine(dir.FullName, "skills.jsonl"));

    static RunPolicy EchoPolicy(string root) => new(["echo"], [root], false);

    (FileSkillStore Store, SigningKey Run, SigningKey Reviewer) ApprovedFp1()
    {
        var store = NewStore();
        var run = Key(dir.FullName, "run.key");
        var reviewer = Key(dir.FullName, "reviewer.key");
        store.Add("fp-1", EchoPlanJson);
        var evidence = SignedEvidence(EchoPlanJson, run);
        store.Approve("fp-1", evidence, EvidenceReview.Create(evidence, "evidence.json", reviewer));
        return (store, run, reviewer);
    }

    [Fact]
    public void Add_IsPending_WithPlanHashAndCapabilities()
    {
        var store = NewStore();
        var entry = store.Add("fp-1", EchoPlanJson);
        Assert.Equal(SkillStatus.Pending, entry.Status);
        Assert.Equal(PlanFingerprint.Compute(PlanCodec.Parse(EchoPlanJson)).ToLowerInvariant(), entry.PlanHash);
        Assert.Equal(["echo"], entry.Capabilities);
        Assert.Null(entry.ApprovingKey);
        Assert.Equal(SkillStatus.Pending, Assert.Single(store.List()).Status);
    }

    [Fact]
    public void Add_DuplicateFingerprint_Refused_AndFileUnchanged()
    {
        var store = NewStore();
        store.Add("fp-1", EchoPlanJson);
        var before = File.ReadAllBytes(store.Path);
        Assert.Throws<SkillStoreException>(() => store.Add("fp-1", OtherPlanJson));
        Assert.Equal(before, File.ReadAllBytes(store.Path));
    }

    // AC2: a review signed by a key different from the run's key approves; the approving key is stored.
    [Fact]
    public void Approve_CrossKey_Approves()
    {
        var (store, run, reviewer) = ApprovedFp1();
        using (run) using (reviewer)
        {
            var entry = store.Find("fp-1");
            Assert.NotNull(entry);
            Assert.Equal(SkillStatus.Approved, entry.Status);
            Assert.Equal(reviewer.PublicKeyBase64, entry.ApprovingKey);
            Assert.Equal(run.PublicKeyBase64, entry.RunKey);
            Assert.NotEqual(entry.RunKey, entry.ApprovingKey);
            // Durable: a fresh store object over the same file reads the same approval.
            var reread = new FileSkillStore(store.Path).Find("fp-1");
            Assert.Equal(SkillStatus.Approved, reread!.Status);
            Assert.Equal(reviewer.PublicKeyBase64, reread.ApprovingKey);
        }
    }

    // AC3: a review signed by the run's own key is refused and the entry stays Pending.
    [Fact]
    public void Approve_SelfSigned_Refused()
    {
        var store = NewStore();
        using var run = Key(dir.FullName, "run.key");
        store.Add("fp-1", EchoPlanJson);
        var evidence = SignedEvidence(EchoPlanJson, run);
        var selfReview = EvidenceReview.Create(evidence, "evidence.json", run);
        var before = File.ReadAllBytes(store.Path);

        var refused = Assert.Throws<SkillStoreException>(() => store.Approve("fp-1", evidence, selfReview));

        Assert.Contains("self-approval refused", refused.Message);
        Assert.Equal(SkillStatus.Pending, store.Find("fp-1")!.Status);
        Assert.Null(store.Find("fp-1")!.ApprovingKey);
        Assert.Equal(before, File.ReadAllBytes(store.Path));
    }

    [Fact]
    public void Approve_ReviewOfOtherEvidence_OrOtherPlan_OrFailedRun_Refused()
    {
        var store = NewStore();
        using var run = Key(dir.FullName, "run.key");
        using var reviewer = Key(dir.FullName, "reviewer.key");
        store.Add("fp-1", EchoPlanJson);
        var evidence = SignedEvidence(EchoPlanJson, run);

        // A valid review, but of a different run's evidence.
        var otherEvidence = SignedEvidence(OtherPlanJson, run);
        Assert.Throws<SkillStoreException>(() => store.Approve("fp-1", evidence, EvidenceReview.Create(otherEvidence, "other.json", reviewer)));
        // Evidence and review for a different plan than the candidate.
        Assert.Throws<SkillStoreException>(() => store.Approve("fp-1", otherEvidence, EvidenceReview.Create(otherEvidence, "other.json", reviewer)));
        // A failed run cannot be approved.
        var failed = SignedEvidence(EchoPlanJson, run, succeeded: false);
        Assert.Throws<SkillStoreException>(() => store.Approve("fp-1", failed, EvidenceReview.Create(failed, "failed.json", reviewer)));
        // A tampered review no longer verifies.
        var tampered = EvidenceReview.Create(evidence, "evidence.json", reviewer);
        tampered["evidenceCommit"] = "0000000";
        Assert.Throws<SkillStoreException>(() => store.Approve("fp-1", evidence, tampered));

        Assert.Equal(SkillStatus.Pending, store.Find("fp-1")!.Status);
    }

    // AC4: revoking an approved entry makes it Revoked, and list shows Revoked.
    [Fact]
    public void Revoke_MarksRevoked()
    {
        var (store, run, reviewer) = ApprovedFp1();
        using (run) using (reviewer)
        {
            var before = File.ReadAllBytes(store.Path);
            var entry = store.Revoke("fp-1", "superseded");
            Assert.Equal(SkillStatus.Revoked, entry.Status);
            var listed = Assert.Single(store.List());
            Assert.Equal("fp-1", listed.Fingerprint);
            Assert.Equal(SkillStatus.Revoked, listed.Status);
            Assert.Equal("superseded", listed.RevokeReason);
            // Append-only: the earlier records are kept byte for byte and one line is added.
            var after = File.ReadAllBytes(store.Path);
            Assert.Equal(before, after[..before.Length]);
            Assert.Equal(3, File.ReadAllLines(store.Path).Length);
            // A revoked entry cannot be approved again.
            var evidence = SignedEvidence(EchoPlanJson, run);
            Assert.Throws<SkillStoreException>(() => store.Approve("fp-1", evidence, EvidenceReview.Create(evidence, "e.json", reviewer)));
        }
    }

    // AC5: approved then revoked is not reusable.
    [Fact]
    public void CanReuse_Revoked_Refused()
    {
        var (store, run, reviewer) = ApprovedFp1();
        using (run) using (reviewer)
        {
            var plan = PlanCodec.Parse(EchoPlanJson);
            var policy = EchoPolicy(dir.FullName);
            Assert.True(store.CanReuse("fp-1", plan, policy));
            store.Revoke("fp-1");
            Assert.False(store.CanReuse("fp-1", plan, policy));
        }
    }

    // AC6: a different plan with fingerprint fp-2 is refused although echo is still allowed.
    [Fact]
    public void CanReuse_FingerprintMismatch_Refused()
    {
        var (store, run, reviewer) = ApprovedFp1();
        using (run) using (reviewer)
        {
            var policy = EchoPolicy(dir.FullName);
            var otherPlan = PlanCodec.Parse(OtherPlanJson);
            Assert.Null(policy.FirstViolation(otherPlan, new CapabilityRegistry(), dir.FullName));
            Assert.False(store.CanReuse("fp-2", otherPlan, policy));
            // Replaying the other plan under the approved name is refused too: the plan hash differs.
            Assert.False(store.CanReuse("fp-1", otherPlan, policy));
            Assert.True(store.CanReuse("fp-1", PlanCodec.Parse(EchoPlanJson), policy));
        }
    }

    // AC7: reuse is allowed under the original policy and refused under one that denies echo.
    [Fact]
    public void CanReuse_NarrowedPolicy_Refused()
    {
        var (store, run, reviewer) = ApprovedFp1();
        using (run) using (reviewer)
        {
            var plan = PlanCodec.Parse(EchoPlanJson);
            Assert.Contains("echo", store.Find("fp-1")!.Capabilities);
            Assert.True(store.CanReuse("fp-1", plan, EchoPolicy(dir.FullName)));
            var narrowed = new RunPolicy(["Fieri.Process.Run"], [dir.FullName], false);
            Assert.False(store.CanReuse("fp-1", plan, narrowed));
        }
    }

    [Fact]
    public void CanReuse_Pending_Refused()
    {
        var store = NewStore();
        store.Add("fp-1", EchoPlanJson);
        Assert.False(store.CanReuse("fp-1", PlanCodec.Parse(EchoPlanJson), EchoPolicy(dir.FullName)));
    }

    // An approval written into the file by hand, without a valid cross-key review, is not trusted.
    [Fact]
    public void ForgedApprovalLine_MakesStoreInvalid_AndReuseFalse()
    {
        var store = NewStore();
        using var run = Key(dir.FullName, "run.key");
        store.Add("fp-1", EchoPlanJson);
        var evidence = SignedEvidence(EchoPlanJson, run);
        var selfReview = EvidenceReview.Create(evidence, "evidence.json", run);
        var forged = new JsonObject
        {
            ["kind"] = "approved",
            ["fingerprint"] = "fp-1",
            ["evidence"] = evidence,
            ["review"] = selfReview,
            ["at"] = "2026-01-01T00:00:00.000Z",
        };
        File.AppendAllText(store.Path, forged.ToJsonString() + "\n");

        Assert.Throws<SkillStoreException>(() => store.List());
        Assert.False(store.CanReuse("fp-1", PlanCodec.Parse(EchoPlanJson), EchoPolicy(dir.FullName)));
    }

    [Fact]
    public void StoreThatIsASymlink_Refused()
    {
        if (OperatingSystem.IsWindows()) return;
        var target = Path.Combine(dir.FullName, "target.jsonl");
        File.WriteAllText(target, "");
        var link = Path.Combine(dir.FullName, "link.jsonl");
        File.CreateSymbolicLink(link, target);
        var store = new FileSkillStore(link);
        Assert.Throws<SkillStoreException>(() => store.Add("fp-1", EchoPlanJson));
        Assert.Equal("", File.ReadAllText(target));
    }
}
