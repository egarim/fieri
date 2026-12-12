using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Core;

// T-FIE-18: durable approved memory. An append-only skill store: one JSON object per record line, each
// a "candidate", "approved" or "revoked" record. Nothing is ever rewritten or deleted; an entry's status
// is the fold of its records. A candidate is a plan and its fingerprint (the canonical plan hash). It
// becomes Approved only through a fieri review (T-FIE-17) signed by a key different from the key that
// signed the run's evidence (R-NOREG1: no improvement approves itself). Every approval is verified again
// each time the store is read, so an approval line written by hand without valid signatures makes the
// store refuse to load. FileSkillStore keeps the lines in a file; MemorySkillStore keeps them in memory.
// T-FIE-37: an optional trust anchor (SkillStore.Reviewers). When it is set, the run key must be listed
// there, the approving key must be listed with the Reviewer role and belong to a different owner, and
// matching and replay check the approval against the anchor again. Without an anchor nothing changes.
// T-FIE-51: a hash chain, opt-in with HashChain. Every chained record carries "prev", the SHA-256 of the record
// line before it (64 zeros for the first), and every read checks the chain from its first record, so a record
// removed, edited or moved anywhere but at the end makes the store refuse to load. A store without "prev"
// records reads as before. Head() is the hash of the last record; pinning it (fieri skill head
// --expect) also catches a change to the last record or a truncated tail.
// T-FIE-58: signed revocations. A "revoked" record may carry "revokedBy" (the reviewer's key id), "revokerKey"
// (its base64 Ed25519 public key) and "signature" over the record's canonical JSON without "signature" and
// "prev". Every read checks it: a signature that does not verify, or (when Reviewers is set) a key that is not
// a listed reviewer under that key id, does not revoke anything. With RequireSignedRevocations an unsigned
// revocation does not count either; without it, legacy unsigned revocations load as before.

/// <summary>Status of a skill store entry.</summary>
public enum SkillStatus { Pending, Approved, Revoked }

/// <summary>A store that is malformed, or an operation on a fingerprint the store cannot accept.</summary>
public sealed class SkillStoreException(string message) : Exception(message);

/// <summary>The current state of one fingerprint in the store.</summary>
/// <param name="Fingerprint">The canonical plan hash (<see cref="PlanFingerprint.Compute"/>), lower-case hex.</param>
/// <param name="Plan">The candidate plan JSON as it was added.</param>
/// <param name="Capabilities">The distinct capabilities the plan's steps use, in first-use order.</param>
/// <param name="RunKey">Base64 public key that signed the approved run's evidence; null until approved.</param>
/// <param name="ApprovingKey">Base64 public key that signed the approving review; null until approved.</param>
public sealed record SkillEntry(
    string Fingerprint,
    string Plan,
    IReadOnlyList<string> Capabilities,
    SkillStatus Status,
    string AddedAt,
    string? RunKey = null,
    string? ApprovingKey = null,
    string? ApprovedAt = null,
    string? RevokedAt = null,
    string? RevokeReason = null,
    string? RevokedBy = null,
    string? RevokerKey = null,
    string? RevocationSignature = null)
{
    /// <summary>T-FIE-58: the decoded Ed25519 signature of a signed revocation; null for an unsigned one.</summary>
    public byte[]? RevocationSignatureBytes => RevocationSignature is null ? null : Convert.FromBase64String(RevocationSignature);

    /// <summary>True only while the entry is Approved; a revoked entry is no longer approved.</summary>
    public bool Approved => Status == SkillStatus.Approved;

    /// <summary>True once the entry has been revoked.</summary>
    public bool Revoked => Status == SkillStatus.Revoked;
}

/// <summary>The outcome of an approval. When refused, nothing was written.</summary>
public sealed record SkillApproval(string Fingerprint, bool Approved, string? Error, SkillEntry? Entry);

/// <summary>The outcome of <see cref="SkillStore.ReplayAsync"/>. <see cref="Evidence"/> is null when nothing ran.</summary>
public sealed record SkillReplay(string Fingerprint, bool Allowed, string? Reason, ExecutionEvidence? Evidence);

/// <summary>
/// T-FIE-18: an append-only skill store of JSON-line records. Use <see cref="Add(string, out bool)"/> for a
/// candidate, <see cref="Approve"/> or <see cref="TryApprove"/> with signed run evidence and an independent
/// review, <see cref="Revoke"/> to withdraw it, <see cref="Matches"/> to recognise a new run of an approved
/// skill and <see cref="TryReplay"/> / <see cref="CanReplay"/> (or <see cref="ReplayAsync"/>) as the replay
/// check before reuse. <see cref="FileSkillStore"/> keeps the records in a file; <see cref="MemorySkillStore"/>
/// keeps them only in memory. Both share every rule here.
/// </summary>
public abstract class SkillStore
{
    static readonly JsonSerializerOptions LineJson = new() { WriteIndented = false };

    readonly TimeProvider clock;

    protected SkillStore(TimeProvider? clock) => this.clock = clock ?? TimeProvider.System;

    /// <summary>
    /// T-FIE-37: the trust anchor for approvals. Null (the default) keeps the T-FIE-18 rules only. When set,
    /// an approval is accepted only when the run key is listed here (any role), the approving key is listed
    /// with <see cref="TrustedKeyRole.Reviewer"/>, and the two keys have different owners. <see cref="Matches"/>
    /// and the replay check apply the same rule to an approved entry each time, so an approval whose reviewer
    /// is later removed from the list (or loses the Reviewer role) is no longer reused.
    /// </summary>
    public TrustedKeys? Reviewers { get; set; }

    /// <summary>
    /// T-FIE-51: the trusted start of the hash chain. False (the default) writes records exactly as before, so a
    /// store without it reads and writes as it did. When true, every appended record carries <c>prev</c>, the hash
    /// of the record before it (<see cref="GenesisHash"/> for the first). Once any record carries <c>prev</c>, the
    /// store is chained: later appends link too, whatever this is set to, and every read checks the chain.
    /// </summary>
    public bool HashChain { get; set; }

    /// <summary>
    /// T-FIE-58: false (the default) loads a legacy unsigned revocation as before. When true, only a signed
    /// revocation counts, and only when <see cref="Reviewers"/> is set and lists its key with the Reviewer role
    /// under its <c>revokedBy</c> key id; any other revocation record is read but revokes nothing, and
    /// <see cref="Revoke(string, string?)"/> without a key is refused. A signed revocation is checked on every
    /// read whatever this is set to.
    /// </summary>
    public bool RequireSignedRevocations { get; set; }

    string? replayRefusal;

    /// <summary>
    /// T-FIE-47: why the most recent replay check on this instance (<see cref="TryReplay"/>, <see cref="CanReplay"/>
    /// or <see cref="ReplayAsync"/>) refused, or null when it allowed the replay or none has run. Read-only: only
    /// the replay check sets it, and reading it runs nothing.
    /// </summary>
    public string? ReplayRefusal => Volatile.Read(ref replayRefusal);

    /// <summary>Where the records live: an absolute file path, or <c>memory</c>.</summary>
    public abstract string Location { get; }

    /// <summary>Reads every record line. A store with no records returns an empty list.</summary>
    protected abstract List<string> ReadRecords();

    /// <summary>
    /// Under exclusive access, passes the existing record lines to <paramref name="decide"/> and appends the
    /// lines it returns, in order; an empty result writes nothing. Existing lines are never rewritten.
    /// </summary>
    protected abstract void AppendRecords(Func<List<string>, IReadOnlyList<string>> decide);

    /// <summary>T-FIE-51: the <c>prev</c> of the first record, and the head of a store with no records.</summary>
    public const string GenesisHash = "0000000000000000000000000000000000000000000000000000000000000000";

    /// <summary>
    /// T-FIE-51: the chain head, the SHA-256 (lower-case hex) of the last record line exactly as stored, or
    /// <see cref="GenesisHash"/> for a store with no records. Throws <see cref="SkillStoreException"/> when the
    /// store or its chain is invalid.
    /// </summary>
    public string Head() => Load(ReadRecords(), Rule).Head;

    /// <summary>
    /// T-FIE-51: true when <paramref name="head"/> is the hash of a record in this store's valid chain (or
    /// <see cref="GenesisHash"/>), that is, the store is that pinned state or has only grown from it by
    /// appending. False for any other hash. Throws <see cref="SkillStoreException"/> when the chain is invalid.
    /// </summary>
    public bool ContainsHead(string head)
    {
        var value = (head ?? "").Trim().ToLowerInvariant();
        return value == GenesisHash || Load(ReadRecords(), Rule).Hashes.Contains(value, StringComparer.Ordinal);
    }

    /// <summary>T-FIE-51: the chain hash of one record line: SHA-256 of its UTF-8 bytes, lower-case hex.</summary>
    public static string RecordHash(string line) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(line ?? throw new ArgumentNullException(nameof(line)))));

    /// <summary>The fingerprint of a plan: its canonical plan hash in lower-case hex.</summary>
    public static string FingerprintOf(Plan plan) => PlanFingerprint.Compute(plan).ToLowerInvariant();

    /// <summary>
    /// Adds the plan as a Pending candidate under its fingerprint. Refuses an invalid plan or a missing or
    /// duplicate step id. Adding a plan whose fingerprint is already stored appends nothing and returns the
    /// existing entry (<paramref name="added"/> is false), so an entry is never replaced.
    /// </summary>
    public SkillEntry Add(string planJson, out bool added)
    {
        var record = CandidateRecord(planJson, out var fingerprint);
        var write = true;
        Append([record], entries => write = !entries.ContainsKey(fingerprint));
        added = write;
        return Find(fingerprint)!;
    }

    /// <summary>Adds a candidate; see <see cref="Add(string, out bool)"/>.</summary>
    public SkillEntry Add(string planJson) => Add(planJson, out _);

    /// <summary>
    /// Approves a Pending candidate. <paramref name="evidence"/> is the run's signed evidence for the
    /// candidate plan; <paramref name="review"/> is a fieri review of exactly that evidence. The review
    /// must be signed by a key different from the run's key. A refusal (self-approval, a review of other
    /// evidence, a failed run, an entry that is not Pending) returns <c>Approved: false</c> and writes nothing.
    /// </summary>
    public SkillApproval Approve(string fingerprint, JsonObject evidence, JsonObject review)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(review);
        fingerprint = Normalize(fingerprint);
        var record = ApprovalRecord(fingerprint, evidence, review);
        var anchor = Reviewers;
        string? refused = null;
        Append([record], entries =>
        {
            refused = entries.TryGetValue(fingerprint, out var entry)
                ? CheckPending(entry, evidence, review, record, anchor)
                : $"skill '{fingerprint}' is not in the store.";
            return refused is null;
        });
        var current = Find(fingerprint);
        return new SkillApproval(fingerprint, refused is null && current?.Approved == true, refused, current);
    }

    /// <summary>
    /// Approves a skill candidate given as its plan JSON (the fingerprint is computed from the plan). The
    /// candidate is recorded only together with its approval: when the run key that signed
    /// <paramref name="evidence"/> and the key that signed <paramref name="review"/> are the same, or any other
    /// check fails, this returns false and nothing is written, so a store that was empty stays empty. A plan
    /// that is already a Pending candidate gets only the approval record.
    /// </summary>
    public bool TryApprove(string planJson, JsonObject evidence, JsonObject review, out SkillApproval approval)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(review);
        JsonObject candidate;
        string fingerprint;
        try { candidate = CandidateRecord(planJson, out fingerprint); }
        catch (SkillStoreException ex)
        {
            approval = new SkillApproval("", false, ex.Message, null);
            return false;
        }
        var record = ApprovalRecord(fingerprint, evidence, review);
        var anchor = Reviewers;
        string? refused = null;
        var addCandidate = false;
        try
        {
            Append([candidate, record], entries =>
            {
                if (entries.TryGetValue(fingerprint, out var existing))
                {
                    refused = CheckPending(existing, evidence, review, record, anchor);
                    return refused is null;
                }
                var pending = new Dictionary<string, SkillEntry>(StringComparer.Ordinal);
                Apply(pending, candidate.ToJsonString(LineJson));
                refused = CheckPending(pending[fingerprint], evidence, review, record, anchor);
                addCandidate = refused is null;
                return refused is null;
            }, skipFirst: () => !addCandidate);
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            refused = ex.Message;
        }
        SkillEntry? current = null;
        try { current = Find(fingerprint); }
        catch (Exception ex) when (IsStoreFailure(ex)) { refused ??= ex.Message; }
        approval = new SkillApproval(fingerprint, refused is null && current?.Approved == true, refused, current);
        return approval.Approved;
    }

    /// <summary>
    /// Revokes an entry by fingerprint. Its earlier records stay, but it leaves <see cref="List"/> and is
    /// never matched, replayed or approved again. The record is unsigned; with
    /// <see cref="RequireSignedRevocations"/> set it is refused and nothing is written.
    /// </summary>
    public SkillEntry Revoke(string fingerprint, string? reason = null) => Revoke(RevocationRecord(fingerprint, reason));

    /// <summary>
    /// T-FIE-58: revokes an entry with a revocation signed by <paramref name="revoker"/>, recorded as revoked by
    /// <paramref name="revokedBy"/> (the reviewer's key id). When <see cref="Reviewers"/> is set the key must be
    /// listed there with the Reviewer role under that key id; a refusal writes nothing.
    /// </summary>
    public SkillEntry Revoke(string fingerprint, string? reason, SigningKey revoker, string revokedBy)
    {
        ArgumentNullException.ThrowIfNull(revoker);
        if (string.IsNullOrWhiteSpace(revokedBy)) throw new SkillStoreException("a signed revocation needs the reviewer's key id (revokedBy).");
        var record = RevocationRecord(fingerprint, reason);
        record["revokedBy"] = revokedBy;
        record["revokerKey"] = revoker.PublicKeyBase64;
        record["signature"] = Convert.ToBase64String(revoker.Sign(RevocationPayload(record)));
        return Revoke(record);
    }

    SkillEntry Revoke(JsonObject record)
    {
        var fingerprint = StringField(record, "fingerprint")!;
        var rule = Rule;
        Append([record], entries =>
        {
            if (!entries.TryGetValue(fingerprint, out var entry))
                throw new SkillStoreException($"skill '{fingerprint}' is not in the store.");
            if (entry.Status == SkillStatus.Revoked)
                throw new SkillStoreException($"skill '{fingerprint}' is already revoked.");
            if (RevocationRefusal(record, rule) is { } refused)
                throw new SkillStoreException($"revocation refused: {refused}");
            return true;
        });
        return Find(fingerprint)!;
    }

    JsonObject RevocationRecord(string fingerprint, string? reason)
    {
        var record = new JsonObject { ["kind"] = "revoked", ["fingerprint"] = Normalize(fingerprint), ["at"] = Now() };
        if (!string.IsNullOrWhiteSpace(reason)) record["reason"] = reason;
        return record;
    }

    /// <summary>
    /// T-FIE-58: the bytes a revocation signature covers: the canonical JSON (<see cref="CanonicalJson"/>) of the
    /// record without its <c>signature</c> and <c>prev</c> members.
    /// </summary>
    public static byte[] RevocationPayload(JsonObject record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var payload = record.DeepClone().AsObject();
        payload.Remove("signature");
        payload.Remove("prev");
        return CanonicalJson.Utf8(payload);
    }

    // ---- T-FIE-58: revocation check, shared by Revoke and by every load ----

    // The reviewers and the flag a read applies to revocation records.
    sealed record RevocationRule(TrustedKeys? Anchor, bool RequireSigned);

    RevocationRule Rule => new(Reviewers, RequireSignedRevocations);

    // Null when the revocation record counts under rule; otherwise why it revokes nothing.
    static string? RevocationRefusal(JsonObject record, RevocationRule rule)
    {
        if (!record.ContainsKey("signature") && !record.ContainsKey("revokedBy") && !record.ContainsKey("revokerKey"))
            return rule.RequireSigned ? "the revocation is not signed and signed revocations are required." : null;
        var revokedBy = StringField(record, "revokedBy");
        if (string.IsNullOrWhiteSpace(revokedBy)) return "the signed revocation does not name who revoked (revokedBy).";
        byte[] key, signature;
        try
        {
            key = Convert.FromBase64String(StringField(record, "revokerKey") ?? "");
            signature = Convert.FromBase64String(StringField(record, "signature") ?? "");
        }
        catch (FormatException) { return "the revocation does not carry a base64 key and signature."; }
        if (key.Length != Ed25519.PublicKeySize || signature.Length != Ed25519.SignatureSize)
            return "the revocation key or signature has the wrong length.";
        if (!Ed25519.Verify(RevocationPayload(record), signature, key))
            return "the revocation's Ed25519 signature does not verify.";
        if (rule.Anchor is null)
            return rule.RequireSigned ? "no reviewers are set, so no revoking key is listed." : null;
        var listed = rule.Anchor.Find(key);
        if (listed is null) return "the revoking key is not a listed reviewer.";
        if (!listed.HasRole(TrustedKeyRole.Reviewer))
            return $"key '{listed.KeyId}' is not a reviewer (it holds only the {listed.Roles} role).";
        if (!string.Equals(listed.KeyId, revokedBy, StringComparison.Ordinal))
            return $"the revocation names '{revokedBy}' but its key is listed as '{listed.KeyId}'.";
        return null;
    }

    /// <summary>
    /// The live entries (pending and approved) in the order their candidates were added. A revoked entry is
    /// not listed; <see cref="Find"/> still reports it as Revoked. A store with no records is empty.
    /// </summary>
    public IReadOnlyList<SkillEntry> List() => [.. Load(ReadRecords(), Rule).Entries.Values.Where(e => !e.Revoked)];

    /// <summary>The entry for <paramref name="fingerprint"/> in any status (including revoked), or null.</summary>
    public SkillEntry? Find(string fingerprint) =>
        Load(ReadRecords(), Rule).Entries.TryGetValue((fingerprint ?? "").Trim().ToLowerInvariant(), out var entry) ? entry : null;

    /// <summary>
    /// True when a new run of <paramref name="plan"/> is an approved skill: the plan's fingerprint equals
    /// <paramref name="fingerprint"/> and that entry is Approved (not pending, not revoked) and, when
    /// <see cref="Reviewers"/> is set, its approval still satisfies that anchor. Fails closed.
    /// </summary>
    public bool Matches(string fingerprint, Plan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        try
        {
            var entry = Find(fingerprint);
            return entry is { Approved: true } && AnchorCheck(entry, Reviewers) is null && string.Equals(FingerprintOf(plan), entry.Fingerprint, StringComparison.Ordinal);
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// The replay check before a stored skill is reused. True only when the fingerprint names an Approved
    /// entry whose stored plan still has that fingerprint and every step is still within the current
    /// <paramref name="policy"/> (capabilities, network and declared writes, relative writes resolved
    /// against <paramref name="writeBase"/>). Then <paramref name="skill"/> is the approved candidate and
    /// <paramref name="plan"/> its executable plan; otherwise both are null. Fails closed: any error is false.
    /// When <see cref="Reviewers"/> is set, the approval's run and reviewer keys are checked against it again.
    /// </summary>
    public bool TryReplay(string fingerprint, RunPolicy policy, out SkillEntry? skill, out Plan? plan, string? writeBase = null) =>
        ReplayCheck(fingerprint, policy, writeBase, out skill, out plan) is null;

    /// <summary>The replay check without its outputs; see <see cref="TryReplay"/>.</summary>
    public bool CanReplay(string fingerprint, RunPolicy policy, string? writeBase = null) =>
        TryReplay(fingerprint, policy, out _, out _, writeBase);

    /// <summary>
    /// Runs the stored plan of an approved skill on <paramref name="executor"/> under <paramref name="policy"/>,
    /// but only when the replay check allows it. When it does not, no step runs and the result is not allowed.
    /// </summary>
    public async Task<SkillReplay> ReplayAsync(
        string fingerprint, RunPolicy policy, PlanExecutor executor, string? writeBase = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(executor);
        var refused = ReplayCheck(fingerprint, policy, writeBase, out _, out var plan);
        if (refused is not null || plan is null) return new SkillReplay(fingerprint ?? "", false, refused, null);
        var evidence = await executor.ExecuteAsync(plan, null, null, policy, cancellationToken);
        return new SkillReplay(fingerprint!, true, null, evidence);
    }

    // Null when the replay is allowed (skill and plan are then set); otherwise the reason, with both null.
    // The outcome is kept in ReplayRefusal.
    string? ReplayCheck(string fingerprint, RunPolicy policy, string? writeBase, out SkillEntry? skill, out Plan? plan)
    {
        var refused = Check(fingerprint, policy, writeBase, out skill, out plan);
        Volatile.Write(ref replayRefusal, refused);
        return refused;
    }

    string? Check(string fingerprint, RunPolicy policy, string? writeBase, out SkillEntry? skill, out Plan? plan)
    {
        ArgumentNullException.ThrowIfNull(policy);
        skill = null;
        plan = null;
        try
        {
            var entry = Find(fingerprint);
            if (entry is null) return "the fingerprint is not in the store.";
            if (!entry.Approved) return $"the skill is {entry.Status.ToString().ToLowerInvariant()}, not approved.";
            if (AnchorCheck(entry, Reviewers) is { } untrusted) return $"replay refused: {untrusted}";
            var stored = PlanCodec.Parse(entry.Plan);
            if (!string.Equals(FingerprintOf(stored), entry.Fingerprint, StringComparison.Ordinal)) return "the stored plan does not match its fingerprint.";
            if (stored.Rights?.Network == true && !policy.Network) return "the plan asks for network access and the policy disables it.";
            foreach (var step in stored.Steps)
            {
                if (step is null) return "the plan has an empty step.";
                if (policy.Violation(step, null, writeBase) is { } denied) return denied;
            }
            skill = entry;
            plan = stored;
            return null;
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            return ex.Message;
        }
    }

    static bool IsStoreFailure(Exception ex) =>
        ex is SkillStoreException or IOException or UnauthorizedAccessException or ArgumentException or JsonException;

    JsonObject CandidateRecord(string planJson, out string fingerprint)
    {
        ArgumentNullException.ThrowIfNull(planJson);
        Plan plan;
        JsonNode? planNode;
        try
        {
            plan = PlanCodec.Parse(planJson);
            planNode = JsonNode.Parse(planJson);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException)
        {
            throw new SkillStoreException($"the candidate plan is not a valid plan: {ex.Message}");
        }
        if (new DuplicateIdAnalyzer().Analyze(plan).Any(f => f.Blocking))
            throw new SkillStoreException("the candidate plan has a missing or duplicate step id.");
        fingerprint = FingerprintOf(plan);
        return new JsonObject
        {
            ["kind"] = "candidate",
            ["fingerprint"] = fingerprint,
            ["plan"] = planNode,
            ["at"] = Now(),
        };
    }

    JsonObject ApprovalRecord(string fingerprint, JsonObject evidence, JsonObject review) => new()
    {
        ["kind"] = "approved",
        ["fingerprint"] = fingerprint,
        ["evidence"] = evidence.DeepClone(),
        ["review"] = review.DeepClone(),
        ["at"] = Now(),
    };

    // Null when the entry is Pending and the approval verifies; the keys are then written into record.
    static string? CheckPending(SkillEntry entry, JsonObject evidence, JsonObject review, JsonObject record, TrustedKeys? anchor)
    {
        if (entry.Status != SkillStatus.Pending)
            return $"skill '{entry.Fingerprint}' is {entry.Status.ToString().ToLowerInvariant()}; only a pending candidate can be approved.";
        try
        {
            var (runKey, approvingKey) = CheckApproval(entry, evidence, review);
            if (anchor is not null && CheckAnchor(anchor, Convert.FromBase64String(runKey), Convert.FromBase64String(approvingKey)) is { } untrusted)
                return $"approval refused: {untrusted}";
            record["runKey"] = runKey;
            record["approvingKey"] = approvingKey;
            return null;
        }
        catch (SkillStoreException ex) { return ex.Message; }
    }

    // ---- approval check, shared by approval and by every load ----

    static (string RunKey, string ApprovingKey) CheckApproval(SkillEntry entry, JsonObject evidence, JsonObject review)
    {
        if (!EvidenceSigning.TryVerify(evidence, out var runKey, out var evidenceSignature, out var evidenceError))
            throw new SkillStoreException($"approval refused: the run evidence signature does not verify: {evidenceError}");
        var evidenceHash = StringField(evidence, "planHash")?.Trim().ToLowerInvariant();
        if (!string.Equals(evidenceHash, entry.Fingerprint, StringComparison.Ordinal))
            throw new SkillStoreException($"approval refused: the run evidence is for a different plan than skill '{entry.Fingerprint}'.");
        if (evidence["succeeded"] is not JsonValue succeeded || succeeded.GetValueKind() != JsonValueKind.True)
            throw new SkillStoreException("approval refused: the run evidence does not record a successful run.");
        if (!TryVerifyReview(review, out var approvingKey, out var reviewError))
            throw new SkillStoreException($"approval refused: the review does not verify: {reviewError}");
        byte[] reviewed;
        try { reviewed = Convert.FromBase64String(StringField(review, "evidenceSignature") ?? ""); }
        catch (FormatException) { reviewed = []; }
        if (reviewed.Length != evidenceSignature.Length || !CryptographicOperations.FixedTimeEquals(reviewed, evidenceSignature))
            throw new SkillStoreException("approval refused: the review is not a review of this run evidence.");
        if (!string.Equals(StringField(review, "evidencePlanHash")?.Trim().ToLowerInvariant(), entry.Fingerprint, StringComparison.Ordinal))
            throw new SkillStoreException("approval refused: the review names a different plan hash.");
        if (CryptographicOperations.FixedTimeEquals(runKey, approvingKey))
            throw new SkillStoreException("self-approval refused: the review is signed by the same key that signed the run.");
        return (Convert.ToBase64String(runKey), Convert.ToBase64String(approvingKey));
    }

    // ---- T-FIE-37: trust anchor ----

    /// <summary>
    /// T-FIE-38: why the approval of <paramref name="entry"/> does not satisfy <see cref="Reviewers"/>, or null
    /// when it does. Null also when no anchor is set, or when the entry is not Approved (there is no approval to
    /// refuse; it is not reusable anyway). An approval whose reviewer has been delisted, lost the Reviewer role or
    /// shares the run key's owner returns the reason, so it no longer counts.
    /// </summary>
    public string? AnchorRefusal(SkillEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Approved ? AnchorCheck(entry, Reviewers) : null;
    }

    // Null when the approved entry's keys satisfy the anchor (or there is no anchor); otherwise the reason.
    static string? AnchorCheck(SkillEntry entry, TrustedKeys? anchor)
    {
        if (anchor is null) return null;
        byte[] runKey, approvingKey;
        try
        {
            runKey = Convert.FromBase64String(entry.RunKey ?? "");
            approvingKey = Convert.FromBase64String(entry.ApprovingKey ?? "");
        }
        catch (FormatException) { return "the approval does not record its keys."; }
        return CheckAnchor(anchor, runKey, approvingKey);
    }

    // Null when the run key is listed, the approving key is listed with the Reviewer role, and the two are
    // different keys with different owners; otherwise the reason.
    static string? CheckAnchor(TrustedKeys anchor, byte[] runKey, byte[] approvingKey)
    {
        if (runKey.Length != Ed25519.PublicKeySize || approvingKey.Length != Ed25519.PublicKeySize)
            return "the approval does not record its keys.";
        var runner = anchor.Find(runKey);
        if (runner is null) return "the run key is not in the trusted keys.";
        var reviewer = anchor.Find(approvingKey);
        if (reviewer is null) return "the review key is not a listed reviewer.";
        if (!reviewer.HasRole(TrustedKeyRole.Reviewer))
            return $"key '{reviewer.KeyId}' is not a reviewer (it holds only the {reviewer.Roles} role).";
        if (CryptographicOperations.FixedTimeEquals(runKey, approvingKey))
            return "the reviewer key is the same as the skill's owner key.";
        if (string.Equals(runner.Owner.Trim(), reviewer.Owner.Trim(), StringComparison.OrdinalIgnoreCase))
            return $"reviewer '{reviewer.KeyId}' has the same owner ('{reviewer.Owner}') as run key '{runner.KeyId}'.";
        return null;
    }

    // Verifies a T-FIE-17 review file's own signature with the existing primitives: it must be a "review",
    // its reviewerPublicKey must equal the signing public key, and the Ed25519 signature must cover the
    // canonical form of every other member (the shape `fieri review` writes).
    static bool TryVerifyReview(JsonObject review, out byte[] reviewerPublicKey, out string error)
    {
        reviewerPublicKey = [];
        error = "";
        if (StringField(review, "kind") != "review")
        {
            error = "the review is not a fieri review (kind is not 'review').";
            return false;
        }
        if (review["signature"] is not JsonObject signatureObject)
        {
            error = "the review has no 'signature' object.";
            return false;
        }
        if (StringField(signatureObject, "algorithm") != EvidenceSigning.Algorithm)
        {
            error = "the review signature algorithm is not Ed25519.";
            return false;
        }
        byte[] publicKey, signature, named;
        try
        {
            publicKey = Convert.FromBase64String(StringField(signatureObject, "publicKey") ?? "");
            signature = Convert.FromBase64String(StringField(signatureObject, "signature") ?? "");
            named = Convert.FromBase64String(StringField(review, "reviewerPublicKey") ?? "");
        }
        catch (FormatException)
        {
            error = "the review does not contain base64 keys and signature.";
            return false;
        }
        if (publicKey.Length != Ed25519.PublicKeySize || named.Length != Ed25519.PublicKeySize || signature.Length != Ed25519.SignatureSize)
        {
            error = "the review keys or signature have the wrong length.";
            return false;
        }
        if (!CryptographicOperations.FixedTimeEquals(publicKey, named))
        {
            error = "the review's signing key does not match its reviewerPublicKey.";
            return false;
        }
        var unsigned = review.DeepClone().AsObject();
        unsigned.Remove("signature");
        if (!Ed25519.Verify(CanonicalJson.Utf8(unsigned), signature, publicKey))
        {
            error = "the review's Ed25519 signature does not verify.";
            return false;
        }
        reviewerPublicKey = publicKey;
        return true;
    }

    static string? StringField(JsonObject value, string name)
    {
        try
        {
            return value[name] is JsonValue field && field.GetValueKind() == JsonValueKind.String ? field.GetValue<string>() : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    // ---- records ----

    string Now() => clock.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);

    static string Normalize(string fingerprint)
    {
        var value = (fingerprint ?? "").Trim().ToLowerInvariant();
        RequireFingerprint(value);
        return value;
    }

    static void RequireFingerprint(string fingerprint)
    {
        if (fingerprint.Length != 64 || !fingerprint.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new SkillStoreException($"'{fingerprint}' is not a fingerprint (64 hex characters, the plan hash printed by 'skill add').");
    }

    // Folds and validates the existing records, lets the caller check the new records (false: write
    // nothing), then appends them. The new lines must load exactly as a reader will load them later, or
    // nothing is written. skipFirst, asked after a passing check, drops the first record from the write.
    // T-FIE-51: when HashChain is on or the store is already chained, each new record gets "prev", the hash
    // of the line before it, under the same exclusive access that read the existing lines, so concurrent
    // appends form one chain. Otherwise the records are written exactly as before.
    void Append(IReadOnlyList<JsonObject> records, Func<IReadOnlyDictionary<string, SkillEntry>, bool> check, Func<bool>? skipFirst = null)
    {
        var chain = HashChain;
        var rule = Rule;
        AppendRecords(existing =>
        {
            var loaded = Load(existing, rule);
            if (!check(loaded.Entries)) return [];
            var link = chain || loaded.Chained;
            var head = loaded.Head;
            var lines = new List<string>();
            foreach (var record in records.Skip(skipFirst?.Invoke() == true ? 1 : 0))
            {
                if (link) record["prev"] = head;
                var line = record.ToJsonString(LineJson);
                lines.Add(line);
                head = RecordHash(line);
            }
            Load(lines, rule, loaded);
            return lines;
        });
    }

    // The folded entries, the hash of every record line (oldest first), and whether the chain has started.
    sealed record Loaded(Dictionary<string, SkillEntry> Entries, List<string> Hashes, bool Chained)
    {
        public string Head => Hashes.Count == 0 ? GenesisHash : Hashes[^1];
    }

    // Folds the lines (continuing from start when given) and checks the hash chain: the first record with a
    // "prev" starts it, and from there every record's "prev" must be the hash of the record before it (the
    // genesis hash for the first record). Records before the chain starts are read as before T-FIE-51.
    // Blank lines are skipped and are not part of the chain. T-FIE-58: rule decides which revocations count.
    static Loaded Load(List<string> lines, RevocationRule rule, Loaded? start = null)
    {
        // Insertion order of a Dictionary without removals is preserved, so List() keeps add order.
        var entries = start is null ? new Dictionary<string, SkillEntry>(StringComparer.Ordinal) : new Dictionary<string, SkillEntry>(start.Entries, StringComparer.Ordinal);
        var hashes = start is null ? new List<string>() : new List<string>(start.Hashes);
        var chained = start?.Chained ?? false;
        for (var i = 0; i < lines.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i])) continue;
            var expected = hashes.Count == 0 ? GenesisHash : hashes[^1];
            chained |= CheckLink(lines[i], expected, chained, i + 1);
            hashes.Add(RecordHash(lines[i]));
            try { Apply(entries, lines[i], rule); }
            catch (Exception ex) when (ex is SkillStoreException or JsonException or InvalidOperationException or FormatException or ArgumentException)
            {
                throw new SkillStoreException($"the skill store is invalid at line {i + 1}: {ex.Message}");
            }
        }
        return new Loaded(entries, hashes, chained);
    }

    // T-FIE-51: once the chain has started, the record must have a "prev" equal to the hash of the record before
    // it. Returns whether the record carries a "prev" (and so is part of the chain).
    static bool CheckLink(string line, string expected, bool chained, int number)
    {
        JsonObject? record;
        try { record = JsonNode.Parse(line) as JsonObject; }
        catch (JsonException ex)
        {
            throw new SkillStoreException($"the skill store is invalid at line {number}: {ex.Message}");
        }
        if (record is null || !record.ContainsKey("prev"))
        {
            if (chained)
                throw new SkillStoreException($"the skill store hash chain is invalid at line {number}: the record has no 'prev' hash.");
            return false;
        }
        var prev = StringField(record, "prev");
        if (!string.Equals(prev, expected, StringComparison.Ordinal))
            throw new SkillStoreException(
                $"the skill store hash chain is invalid at line {number}: its 'prev' is {prev ?? "not a string"} but the record before it hashes to {expected}; a record was removed, edited or reordered.");
        return true;
    }

    static void Apply(Dictionary<string, SkillEntry> entries, string line, RevocationRule? rule = null)
    {
        if (JsonNode.Parse(line) is not JsonObject record) throw new SkillStoreException("a record must be a JSON object.");
        var kind = StringField(record, "kind");
        var fingerprint = StringField(record, "fingerprint") ?? throw new SkillStoreException("a record has no fingerprint.");
        var at = StringField(record, "at") ?? "";
        RequireFingerprint(fingerprint);
        switch (kind)
        {
            case "candidate":
            {
                if (entries.ContainsKey(fingerprint)) throw new SkillStoreException($"skill '{fingerprint}' is added twice.");
                var planText = record["plan"]?.ToJsonString() ?? throw new SkillStoreException("a candidate has no plan.");
                var plan = PlanCodec.Parse(planText);
                if (!string.Equals(FingerprintOf(plan), fingerprint, StringComparison.Ordinal))
                    throw new SkillStoreException($"the fingerprint recorded for skill '{fingerprint}' does not match its plan.");
                var capabilities = plan.Steps.Select(s => s.Capability).Distinct(StringComparer.Ordinal).ToArray();
                entries[fingerprint] = new SkillEntry(fingerprint, planText, capabilities, SkillStatus.Pending, at);
                break;
            }
            case "approved":
            {
                if (!entries.TryGetValue(fingerprint, out var entry)) throw new SkillStoreException($"skill '{fingerprint}' is approved before it is added.");
                if (entry.Status != SkillStatus.Pending) throw new SkillStoreException($"skill '{fingerprint}' is approved while {entry.Status}.");
                if (record["evidence"] is not JsonObject evidence || record["review"] is not JsonObject review)
                    throw new SkillStoreException($"the approval of skill '{fingerprint}' does not carry its evidence and review.");
                var (runKey, approvingKey) = CheckApproval(entry, evidence, review);
                if (StringField(record, "runKey") is { } recordedRun && recordedRun != runKey ||
                    StringField(record, "approvingKey") is { } recordedApprover && recordedApprover != approvingKey)
                    throw new SkillStoreException($"the keys recorded for the approval of skill '{fingerprint}' do not match its signatures.");
                entries[fingerprint] = entry with { Status = SkillStatus.Approved, RunKey = runKey, ApprovingKey = approvingKey, ApprovedAt = at };
                break;
            }
            case "revoked":
            {
                if (!entries.TryGetValue(fingerprint, out var entry)) throw new SkillStoreException($"skill '{fingerprint}' is revoked before it is added.");
                // T-FIE-58: a revocation that does not count under the rule revokes nothing; once an entry is
                // revoked, a later revocation record leaves the first one in place.
                if (RevocationRefusal(record, rule ?? new RevocationRule(null, false)) is not null || entry.Status == SkillStatus.Revoked) break;
                entries[fingerprint] = entry with
                {
                    Status = SkillStatus.Revoked,
                    RevokedAt = at,
                    RevokeReason = StringField(record, "reason"),
                    RevokedBy = StringField(record, "revokedBy"),
                    RevokerKey = StringField(record, "revokerKey"),
                    RevocationSignature = StringField(record, "signature"),
                };
                break;
            }
            default:
                throw new SkillStoreException($"unknown record kind '{kind}'.");
        }
    }
}

/// <summary>T-FIE-18: the skill store in a single append-only file of JSON lines.</summary>
public sealed class FileSkillStore : SkillStore
{
    /// <summary>Environment variable that names the default store file.</summary>
    public const string StoreVariable = "FIERI_SKILL_STORE";

    public FileSkillStore(string path, TimeProvider? clock = null) : base(clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = System.IO.Path.GetFullPath(path);
    }

    /// <summary>Absolute path of the store file.</summary>
    public string Path { get; }

    /// <inheritdoc />
    public override string Location => Path;

    /// <summary>
    /// The default store file: <c>$FIERI_SKILL_STORE</c> when set, otherwise <c>fieri/skills.jsonl</c> in the
    /// user's local application data directory (on Linux <c>~/.local/share</c>), so a checkout is not modified.
    /// </summary>
    public static string DefaultPath()
    {
        var configured = Environment.GetEnvironmentVariable(StoreVariable);
        if (!string.IsNullOrWhiteSpace(configured)) return System.IO.Path.GetFullPath(configured);
        var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrWhiteSpace(data))
            throw new SkillStoreException($"no local application data directory; set {StoreVariable} or pass --store.");
        return System.IO.Path.Combine(data, "fieri", "skills.jsonl");
    }

    void RefuseLink()
    {
        var info = new FileInfo(Path);
        if (info.Exists && info.LinkTarget is not null)
            throw new SkillStoreException($"the skill store '{Path}' is a symbolic link; refused.");
    }

    /// <inheritdoc />
    protected override List<string> ReadRecords()
    {
        RefuseLink();
        if (!File.Exists(Path)) return [];
        FileStream stream;
        try { stream = Open(FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException) { return []; }
        using (stream) return ReadLines(stream);
    }

    // T-FIE-51: a writer holds the file exclusively (FileShare.None) and a reader shares it only with other
    // readers, so a reader never sees half an append and two appends never read the same head. While another
    // instance or process holds the file, the open is retried for up to LockWait.
    static readonly TimeSpan LockWait = TimeSpan.FromSeconds(30);

    FileStream Open(FileMode mode, FileAccess access, FileShare share)
    {
        var deadline = DateTime.UtcNow + LockWait;
        for (var attempt = 0; ; attempt++)
        {
            try { return new FileStream(Path, mode, access, share); }
            catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(Math.Min(50, 1 + attempt));
            }
        }
    }

    static List<string> ReadLines(Stream stream)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines;
    }

    // Opens the file exclusively, then writes the new lines at the end; earlier bytes are never rewritten.
    /// <inheritdoc />
    protected override void AppendRecords(Func<List<string>, IReadOnlyList<string>> decide)
    {
        RefuseLink();
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        using var stream = Open(FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var added = decide(ReadLines(stream));
        if (added.Count == 0) return;
        if (stream.Length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n') stream.WriteByte((byte)'\n');
        }
        stream.Seek(0, SeekOrigin.End);
        stream.Write(Encoding.UTF8.GetBytes(string.Concat(added.Select(line => line + "\n"))));
        stream.Flush(flushToDisk: true);
    }
}

/// <summary>
/// T-FIE-18: the skill store held only in memory, with the same append-only records and rules as
/// <see cref="FileSkillStore"/>. Nothing touches the disk; the records live as long as the instance.
/// (Separate from the older <see cref="InMemorySkillStore"/>, which only holds unapproved candidates.)
/// </summary>
public sealed class MemorySkillStore(TimeProvider? clock = null) : SkillStore(clock)
{
    readonly List<string> records = [];
    readonly Lock gate = new();

    /// <inheritdoc />
    public override string Location => "memory";

    /// <summary>A copy of the record lines, oldest first.</summary>
    public IReadOnlyList<string> Records
    {
        get { lock (gate) return [.. records]; }
    }

    /// <inheritdoc />
    protected override List<string> ReadRecords()
    {
        lock (gate) return [.. records];
    }

    /// <inheritdoc />
    protected override void AppendRecords(Func<List<string>, IReadOnlyList<string>> decide)
    {
        lock (gate) records.AddRange(decide([.. records]));
    }
}
