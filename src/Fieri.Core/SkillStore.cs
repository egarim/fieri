using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Core;

// T-FIE-18: durable approved memory. A file-backed, append-only skill store: one JSON object per line,
// each line a "candidate", "approved" or "revoked" record. Nothing is ever rewritten or deleted; an
// entry's status is the fold of its records. A candidate is a plan and its fingerprint (the canonical
// plan hash). It becomes Approved only through a fieri review (T-FIE-17) signed by a key different
// from the key that signed the run's evidence (R-NOREG1: no improvement approves itself). Every
// approval is verified again each time the store is read, so an approval line written by hand
// without valid signatures makes the store refuse to load.

/// <summary>Status of a skill store entry.</summary>
public enum SkillStatus { Pending, Approved, Revoked }

/// <summary>A store file that is malformed, or an operation on a fingerprint the store cannot accept.</summary>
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
    string? RevokeReason = null)
{
    /// <summary>True only while the entry is Approved; a revoked entry is no longer approved.</summary>
    public bool Approved => Status == SkillStatus.Approved;

    /// <summary>True once the entry has been revoked.</summary>
    public bool Revoked => Status == SkillStatus.Revoked;
}

/// <summary>The outcome of <see cref="FileSkillStore.Approve"/>. When refused, nothing was written.</summary>
public sealed record SkillApproval(string Fingerprint, bool Approved, string? Error, SkillEntry? Entry);

/// <summary>The outcome of <see cref="FileSkillStore.ReplayAsync"/>. <see cref="Evidence"/> is null when nothing ran.</summary>
public sealed record SkillReplay(string Fingerprint, bool Allowed, string? Reason, ExecutionEvidence? Evidence);

/// <summary>
/// T-FIE-18: an append-only skill store in a single file of JSON lines. Use <see cref="Add"/> for a
/// candidate, <see cref="Approve"/> with signed run evidence and an independent review,
/// <see cref="Revoke"/> to withdraw it, <see cref="Matches"/> to recognise a new run of an approved
/// skill and <see cref="CanReplay"/> (or <see cref="ReplayAsync"/>) as the replay check before reuse.
/// </summary>
public sealed class FileSkillStore
{
    /// <summary>Environment variable that names the default store file.</summary>
    public const string StoreVariable = "FIERI_SKILL_STORE";

    static readonly JsonSerializerOptions LineJson = new() { WriteIndented = false };

    readonly TimeProvider clock;

    public FileSkillStore(string path, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = System.IO.Path.GetFullPath(path);
        this.clock = clock ?? TimeProvider.System;
    }

    /// <summary>Absolute path of the store file.</summary>
    public string Path { get; }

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

    /// <summary>The fingerprint of a plan: its canonical plan hash in lower-case hex.</summary>
    public static string FingerprintOf(Plan plan) => PlanFingerprint.Compute(plan).ToLowerInvariant();

    /// <summary>
    /// Adds the plan as a Pending candidate under its fingerprint. Refuses an invalid plan or a missing or
    /// duplicate step id. Adding a plan whose fingerprint is already stored appends nothing and returns the
    /// existing entry (<paramref name="added"/> is false), so an entry is never replaced.
    /// </summary>
    public SkillEntry Add(string planJson, out bool added)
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
        var fingerprint = FingerprintOf(plan);
        var record = new JsonObject
        {
            ["kind"] = "candidate",
            ["fingerprint"] = fingerprint,
            ["plan"] = planNode,
            ["at"] = Now(),
        };
        var write = true;
        Append(record, entries => write = !entries.ContainsKey(fingerprint));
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
        var record = new JsonObject
        {
            ["kind"] = "approved",
            ["fingerprint"] = fingerprint,
            ["evidence"] = evidence.DeepClone(),
            ["review"] = review.DeepClone(),
            ["at"] = Now(),
        };
        string? refused = null;
        Append(record, entries =>
        {
            if (!entries.TryGetValue(fingerprint, out var entry))
                refused = $"skill '{fingerprint}' is not in the store.";
            else if (entry.Status != SkillStatus.Pending)
                refused = $"skill '{fingerprint}' is {entry.Status.ToString().ToLowerInvariant()}; only a pending candidate can be approved.";
            else
            {
                try
                {
                    var (runKey, approvingKey) = CheckApproval(entry, evidence, review);
                    record["runKey"] = runKey;
                    record["approvingKey"] = approvingKey;
                }
                catch (SkillStoreException ex) { refused = ex.Message; }
            }
            return refused is null;
        });
        var current = Find(fingerprint);
        return new SkillApproval(fingerprint, refused is null && current?.Approved == true, refused, current);
    }

    /// <summary>Revokes an entry by fingerprint. The candidate and any approval records stay in the file.</summary>
    public SkillEntry Revoke(string fingerprint, string? reason = null)
    {
        fingerprint = Normalize(fingerprint);
        var record = new JsonObject { ["kind"] = "revoked", ["fingerprint"] = fingerprint, ["at"] = Now() };
        if (!string.IsNullOrWhiteSpace(reason)) record["reason"] = reason;
        Append(record, entries =>
        {
            if (!entries.TryGetValue(fingerprint, out var entry))
                throw new SkillStoreException($"skill '{fingerprint}' is not in the store.");
            if (entry.Status == SkillStatus.Revoked)
                throw new SkillStoreException($"skill '{fingerprint}' is already revoked.");
            return true;
        });
        return Find(fingerprint)!;
    }

    /// <summary>All entries in the order their candidates were added. A missing store file is an empty store.</summary>
    public IReadOnlyList<SkillEntry> List() => [.. Load(ReadLines()).Values];

    /// <summary>The entry for <paramref name="fingerprint"/>, or null.</summary>
    public SkillEntry? Find(string fingerprint) =>
        Load(ReadLines()).TryGetValue((fingerprint ?? "").Trim().ToLowerInvariant(), out var entry) ? entry : null;

    /// <summary>
    /// True when a new run of <paramref name="plan"/> is an approved skill: the plan's fingerprint equals
    /// <paramref name="fingerprint"/> and that entry is Approved (not pending, not revoked). Fails closed.
    /// </summary>
    public bool Matches(string fingerprint, Plan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        try
        {
            var entry = Find(fingerprint);
            return entry is { Approved: true } && string.Equals(FingerprintOf(plan), entry.Fingerprint, StringComparison.Ordinal);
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
    /// against <paramref name="writeBase"/>). Fails closed: any error is false.
    /// </summary>
    public bool CanReplay(string fingerprint, RunPolicy policy, string? writeBase = null) =>
        ReplayCheck(fingerprint, policy, writeBase, out _) is null;

    /// <summary>
    /// Runs the stored plan of an approved skill on <paramref name="executor"/> under <paramref name="policy"/>,
    /// but only when <see cref="CanReplay"/> allows it. When it does not, no step runs and the result is not allowed.
    /// </summary>
    public async Task<SkillReplay> ReplayAsync(
        string fingerprint, RunPolicy policy, PlanExecutor executor, string? writeBase = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(executor);
        var refused = ReplayCheck(fingerprint, policy, writeBase, out var plan);
        if (refused is not null || plan is null) return new SkillReplay(fingerprint ?? "", false, refused, null);
        var evidence = await executor.ExecuteAsync(plan, null, null, policy, cancellationToken);
        return new SkillReplay(fingerprint!, true, null, evidence);
    }

    string? ReplayCheck(string fingerprint, RunPolicy policy, string? writeBase, out Plan? plan)
    {
        ArgumentNullException.ThrowIfNull(policy);
        plan = null;
        try
        {
            var entry = Find(fingerprint);
            if (entry is null) return "the fingerprint is not in the store.";
            if (!entry.Approved) return $"the skill is {entry.Status.ToString().ToLowerInvariant()}, not approved.";
            var stored = PlanCodec.Parse(entry.Plan);
            if (!string.Equals(FingerprintOf(stored), entry.Fingerprint, StringComparison.Ordinal)) return "the stored plan does not match its fingerprint.";
            if (stored.Rights?.Network == true && !policy.Network) return "the plan asks for network access and the policy disables it.";
            foreach (var step in stored.Steps)
            {
                if (step is null) return "the plan has an empty step.";
                if (policy.Violation(step, null, writeBase) is { } denied) return denied;
            }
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

    // ---- approval check, shared by Approve and by every load ----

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

    // ---- file access ----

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

    void RefuseLink()
    {
        var info = new FileInfo(Path);
        if (info.Exists && info.LinkTarget is not null)
            throw new SkillStoreException($"the skill store '{Path}' is a symbolic link; refused.");
    }

    List<string> ReadLines()
    {
        RefuseLink();
        if (!File.Exists(Path)) return [];
        using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return ReadLines(stream);
    }

    static List<string> ReadLines(Stream stream)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines;
    }

    // Opens the file exclusively, folds and validates the existing records, lets the caller check the
    // new record (false: write nothing), then writes it as one line at the end. Earlier bytes are never rewritten.
    void Append(JsonObject record, Func<IReadOnlyDictionary<string, SkillEntry>, bool> check)
    {
        RefuseLink();
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        using var stream = new FileStream(Path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        var entries = Load(ReadLines(stream));
        if (!check(entries)) return;
        var line = record.ToJsonString(LineJson);
        // The new line must load exactly as a reader will load it later, or it is not written.
        Load([line], entries);
        if (stream.Length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n') stream.WriteByte((byte)'\n');
        }
        stream.Seek(0, SeekOrigin.End);
        stream.Write(Encoding.UTF8.GetBytes(line + "\n"));
        stream.Flush(flushToDisk: true);
    }

    static Dictionary<string, SkillEntry> Load(List<string> lines, IReadOnlyDictionary<string, SkillEntry>? start = null)
    {
        // Insertion order of a Dictionary without removals is preserved, so List() keeps add order.
        var entries = start is null ? new Dictionary<string, SkillEntry>(StringComparer.Ordinal) : new Dictionary<string, SkillEntry>(start, StringComparer.Ordinal);
        for (var i = 0; i < lines.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i])) continue;
            try { Apply(entries, lines[i]); }
            catch (Exception ex) when (ex is SkillStoreException or JsonException or InvalidOperationException or FormatException or ArgumentException)
            {
                throw new SkillStoreException($"the skill store is invalid at line {i + 1}: {ex.Message}");
            }
        }
        return entries;
    }

    static void Apply(Dictionary<string, SkillEntry> entries, string line)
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
                if (entry.Status == SkillStatus.Revoked) throw new SkillStoreException($"skill '{fingerprint}' is revoked twice.");
                entries[fingerprint] = entry with { Status = SkillStatus.Revoked, RevokedAt = at, RevokeReason = StringField(record, "reason") };
                break;
            }
            default:
                throw new SkillStoreException($"unknown record kind '{kind}'.");
        }
    }
}
