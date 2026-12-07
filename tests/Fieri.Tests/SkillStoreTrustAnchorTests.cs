using System.Text.Json.Nodes;
using Fieri.Core;
using Xunit;

// T-FIE-37: trust anchor for approved memory. TrustedKeys carry roles (Runner by default, Reviewer when
// listed); with SkillStore.Reviewers set, only a listed reviewer of a different owner approves a skill, and
// replay checks the approval against the anchor again. With no anchor, the T-FIE-18 rules are unchanged.
public sealed class SkillStoreTrustAnchorTests : IDisposable
{
    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("fieri-anchor-");

    public void Dispose()
    {
        try { dir.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static string Echo => SkillStoreTests.EchoPlanJson;

    SigningKey Key(string name) => SkillStoreTests.Key(dir.FullName, name + ".key");

    static TrustedKey Listed(string id, SigningKey key, string owner, TrustedKeyRole? roles = null) =>
        roles is { } r
            ? new TrustedKey(id, Convert.FromBase64String(key.PublicKeyBase64), owner, r)
            : new TrustedKey(id, Convert.FromBase64String(key.PublicKeyBase64), owner);

    RunPolicy AllowEcho() => new(["echo"], [dir.FullName], false);

    // Adds the echo plan, signs its run with runKey and its review with reviewKey, and approves it.
    static (string Fingerprint, SkillApproval Approval) Approve(SkillStore store, SigningKey runKey, SigningKey reviewKey)
    {
        var fingerprint = store.Add(Echo).Fingerprint;
        var evidence = SkillStoreTests.SignedEvidence(Echo, runKey);
        return (fingerprint, store.Approve(fingerprint, evidence, SkillStoreTests.Review(evidence, reviewKey)));
    }

    static void AssertRefused(MemorySkillStore store, string fingerprint, SkillApproval approval, string error)
    {
        Assert.False(approval.Approved);
        Assert.NotNull(approval.Error);
        Assert.Contains(error, approval.Error, StringComparison.Ordinal);
        var entry = store.Find(fingerprint);
        Assert.NotNull(entry);
        Assert.Equal(SkillStatus.Pending, entry.Status);
        Assert.False(entry.Approved);
        Assert.DoesNotContain(store.Records, line => line.Contains("\"approved\"", StringComparison.Ordinal));
    }

    [Fact]
    public void RolesDefaultToRunner()
    {
        var k = Key("k");
        var inCode = Listed("k", k, "Ana");
        Assert.Equal(TrustedKeyRole.Runner, inCode.Roles);
        Assert.True(inCode.HasRole(TrustedKeyRole.Runner));
        Assert.False(inCode.HasRole(TrustedKeyRole.Reviewer));

        var created = Assert.Single(TrustedKeys.Create([inCode]).Keys);
        Assert.Equal(TrustedKeyRole.Runner, created.Roles);
        Assert.False(created.HasRole(TrustedKeyRole.Reviewer));

        var parsed = TrustedKeys.Parse($$"""{"keys":[{"keyId":"k","publicKey":"{{k.PublicKeyBase64}}","owner":"Ana"}]}""", "t");
        var fromFile = Assert.Single(parsed.Keys);
        Assert.Equal(TrustedKeyRole.Runner, fromFile.Roles);
        Assert.False(fromFile.HasRole(TrustedKeyRole.Reviewer));

        var reviewer = Assert.Single(TrustedKeys.Parse(
            $$"""[{"keyId":"k","publicKey":"{{k.PublicKeyBase64}}","owner":"Ana","roles":["runner","reviewer"]}]""", "t").Keys);
        Assert.True(reviewer.HasRole(TrustedKeyRole.Reviewer));
        Assert.True(reviewer.HasRole(TrustedKeyRole.Runner));

        Assert.Contains("unknown role", Assert.Throws<TrustedKeysException>(() => TrustedKeys.Parse(
            $$"""[{"keyId":"k","publicKey":"{{k.PublicKeyBase64}}","owner":"Ana","roles":["admin"]}]""", "t")).Message);
        Assert.Contains("non-empty", Assert.Throws<TrustedKeysException>(() => TrustedKeys.Parse(
            $$"""[{"keyId":"k","publicKey":"{{k.PublicKeyBase64}}","owner":"Ana","roles":[]}]""", "t")).Message);
        Assert.Throws<TrustedKeysException>(() => TrustedKeys.Create([Listed("k", k, "Ana", TrustedKeyRole.None)]));
    }

    [Fact]
    public void ListedReviewerApproves()
    {
        var run = Key("run");
        var k = Key("k");
        var store = new MemorySkillStore
        {
            Reviewers = TrustedKeys.Create([Listed("run", run, "Ana"), Listed("k", k, "Bea", TrustedKeyRole.Reviewer)]),
        };
        var (fingerprint, approval) = Approve(store, run, k);
        Assert.True(approval.Approved, approval.Error);
        var entry = store.Find(fingerprint)!;
        Assert.True(entry.Approved);
        Assert.Equal(k.PublicKeyBase64, entry.ApprovingKey);
        Assert.True(store.CanReplay(fingerprint, AllowEcho()));
        Assert.True(store.Matches(fingerprint, PlanCodec.Parse(Echo)));
    }

    [Fact]
    public void UnlistedReviewerRefused()
    {
        var run = Key("run");
        var stranger = Key("stranger");
        var store = new MemorySkillStore
        {
            Reviewers = TrustedKeys.Create([Listed("run", run, "Ana"), Listed("k", Key("k"), "Bea", TrustedKeyRole.Reviewer)]),
        };
        var (fingerprint, approval) = Approve(store, run, stranger);
        AssertRefused(store, fingerprint, approval, "not a listed reviewer");
        Assert.False(store.CanReplay(fingerprint, AllowEcho()));
    }

    [Fact]
    public void RunnerOnlyKeyCannotReview()
    {
        var run = Key("run");
        var runnerOnly = Key("runner");
        var store = new MemorySkillStore
        {
            Reviewers = TrustedKeys.Create([Listed("run", run, "Ana"), Listed("runner", runnerOnly, "Bea")]),
        };
        var (fingerprint, approval) = Approve(store, run, runnerOnly);
        AssertRefused(store, fingerprint, approval, "is not a reviewer");

        // TryApprove refuses too and leaves an empty store empty.
        var empty = new MemorySkillStore { Reviewers = store.Reviewers };
        var evidence = SkillStoreTests.SignedEvidence(Echo, run);
        Assert.False(empty.TryApprove(Echo, evidence, SkillStoreTests.Review(evidence, runnerOnly), out var tried));
        Assert.Contains("is not a reviewer", tried.Error, StringComparison.Ordinal);
        Assert.Empty(empty.Records);
    }

    [Fact]
    public void UnlistedRunKeyRefused()
    {
        var unlistedRun = Key("unlisted");
        var k = Key("k");
        var store = new MemorySkillStore
        {
            Reviewers = TrustedKeys.Create([Listed("other", Key("other"), "Ana"), Listed("k", k, "Bea", TrustedKeyRole.Reviewer)]),
        };
        var (fingerprint, approval) = Approve(store, unlistedRun, k);
        AssertRefused(store, fingerprint, approval, "the run key is not in the trusted keys");

        var empty = new MemorySkillStore { Reviewers = store.Reviewers };
        var evidence = SkillStoreTests.SignedEvidence(Echo, unlistedRun);
        Assert.False(empty.TryApprove(Echo, evidence, SkillStoreTests.Review(evidence, k), out var tried));
        Assert.Contains("the run key is not in the trusted keys", tried.Error, StringComparison.Ordinal);
        Assert.Empty(empty.Records);

        // An approval made before the anchor whose run key is not listed is not replayed under the anchor.
        var plain = new MemorySkillStore();
        var (approvedBefore, before) = Approve(plain, unlistedRun, k);
        Assert.True(before.Approved, before.Error);
        plain.Reviewers = store.Reviewers;
        Assert.False(plain.TryReplay(approvedBefore, AllowEcho(), out var skill, out var plan));
        Assert.Null(skill);
        Assert.Null(plan);
        Assert.False(plain.Matches(approvedBefore, PlanCodec.Parse(Echo)));
    }

    [Fact]
    public void SameOwnerRefused()
    {
        // The same key, listed as runner and reviewer, signs the run and the review.
        var k = Key("k");
        var store = new MemorySkillStore
        {
            Reviewers = TrustedKeys.Create([Listed("k", k, "Ana", TrustedKeyRole.Runner | TrustedKeyRole.Reviewer)]),
        };
        var (fingerprint, approval) = Approve(store, k, k);
        AssertRefused(store, fingerprint, approval, "refused");

        // Two different keys with the same owner: the reviewer is listed, but the owner approves itself.
        var run = Key("run");
        var sameOwner = Key("same");
        var owned = new MemorySkillStore
        {
            Reviewers = TrustedKeys.Create([Listed("run", run, "Ana"), Listed("same", sameOwner, "Ana", TrustedKeyRole.Reviewer)]),
        };
        var (ownedFingerprint, ownedApproval) = Approve(owned, run, sameOwner);
        AssertRefused(owned, ownedFingerprint, ownedApproval, "has the same owner");
    }

    [Fact]
    public async Task ReplayRefusedAfterReviewerDelisted()
    {
        var run = Key("run");
        var k = Key("k");
        var anchor = TrustedKeys.Create([Listed("run", run, "Ana"), Listed("k", k, "Bea", TrustedKeyRole.Reviewer)]);
        var store = new MemorySkillStore { Reviewers = anchor };
        var (fingerprint, approval) = Approve(store, run, k);
        Assert.True(approval.Approved, approval.Error);

        var registry = new CapabilityRegistry();
        var schema = new ObjectSchema(new SchemaField("message", SchemaType.String));
        var calls = 0;
        registry.Register("echo", schema, schema, CapabilityEffect.None, (value, _) =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult(value.Clone());
        });

        var ran = await store.ReplayAsync(fingerprint, AllowEcho(), new PlanExecutor(registry));
        Assert.True(ran.Allowed, ran.Reason);
        Assert.NotNull(ran.Evidence);
        var callsWhileListed = Volatile.Read(ref calls);
        Assert.True(callsWhileListed > 0);

        store.Reviewers = anchor.Without("k");
        var refused = await store.ReplayAsync(fingerprint, AllowEcho(), new PlanExecutor(registry));
        Assert.False(refused.Allowed);
        Assert.Null(refused.Evidence);
        Assert.Contains("replay refused", refused.Reason, StringComparison.Ordinal);
        Assert.Equal(callsWhileListed, Volatile.Read(ref calls));
        Assert.False(store.CanReplay(fingerprint, AllowEcho()));
        Assert.False(store.Matches(fingerprint, PlanCodec.Parse(Echo)));

        // Keeping the key but dropping its Reviewer role is refused the same way.
        store.Reviewers = anchor.Without("k").With(Listed("k", k, "Bea"));
        Assert.False(store.CanReplay(fingerprint, AllowEcho()));

        // The record itself is untouched: listing K again allows the replay again.
        store.Reviewers = anchor;
        Assert.True(store.CanReplay(fingerprint, AllowEcho()));
    }

    [Fact]
    public void NoAnchorBehavesAsBefore()
    {
        var run = Key("run");
        var other = Key("other");
        var store = new MemorySkillStore();
        Assert.Null(store.Reviewers);

        // Any two different keys approve, none of them listed anywhere.
        var (fingerprint, approval) = Approve(store, run, other);
        Assert.True(approval.Approved, approval.Error);
        Assert.True(store.CanReplay(fingerprint, AllowEcho()));
        Assert.True(store.Matches(fingerprint, PlanCodec.Parse(Echo)));

        // Self-approval is still refused with the T-FIE-18 message.
        var self = new MemorySkillStore();
        var (selfFingerprint, selfApproval) = Approve(self, run, run);
        Assert.False(selfApproval.Approved);
        Assert.Contains("self-approval refused", selfApproval.Error, StringComparison.Ordinal);
        Assert.False(self.Find(selfFingerprint)!.Approved);

        // The approval record has the same shape as before: no anchor data is written.
        var line = JsonNode.Parse(store.Records[^1])!.AsObject();
        Assert.Equal(["kind", "fingerprint", "evidence", "review", "at", "runKey", "approvingKey"], line.Select(p => p.Key));
    }
}
