using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Core;

// T-FIE-18: durable approved memory. A file-backed, append-only skill store: one JSON object per line,
// each line a "candidate", "approved" or "revoked" record. Nothing is ever rewritten or deleted; an
// entry's status is the fold of its records. A candidate becomes Approved only through a fieri review
// (T-FIE-17) signed by a key different from the key that signed the run's evidence (R-NOREG1: no
// improvement approves itself). Every approval is re-verified each time the store is read, so an
// approval line written by hand without valid signatures makes the store refuse to load.

/// <summary>Status of a skill store entry.</summary>
public enum SkillStatus { Pending, Approved, Revoked }

/// <summary>A refused skill store operation, or a store file that is malformed. The message says why.</summary>
public sealed class SkillStoreException(string message) : Exception(message);

/// <summary>The current state of one fingerprint in the store.</summary>
/// <param name="Fingerprint">The caller's name for the candidate (for example <c>fp-1</c>).</param>
/// <param name="PlanHash">The canonical plan hash (<see cref="PlanFingerprint.Compute"/>), lower-case hex.</param>
/// <param name="Plan">The candidate plan JSON as it was added.</param>
/// <param name="Capabilities">The distinct capabilities the plan's steps use, in first-use order.</param>
/// <param name="RunKey">Base64 public key that signed the approved run's evidence; null until approved.</param>
/// <param name="ApprovingKey">Base64 public key that signed the approving review; null until approved.</param>
public sealed record SkillEntry(
    string Fingerprint,
    string PlanHash,
    string Plan,
    IReadOnlyList<string> Capabilities,
    SkillStatus Status,
    string AddedAt,
    string? RunKey = null,
    string? ApprovingKey = null,
    string? ApprovedAt = null,
    string? RevokedAt = null,
    string? RevokeReason = null);

/// <summary>
/// T-FIE-18: an append-only skill store in a single file of JSON lines. Use <see cref="Add"/> for a
/// candidate, <see cref="Approve"/> with signed run evidence and an independent review,
/// <see cref="Revoke"/> to withdraw it, and <see cref="CanReuse"/> as the replay check before reuse.
/// </summary>
public sealed class FileSkillStore
{
    /// <summary>Longest accepted fingerprint.</summary>
    public const int MaxFingerprintLength = 200;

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

    /// <summary>Adds a Pending candidate. Refuses an invalid fingerprint or plan and a fingerprint already in the store.</summary>
    public SkillEntry Add(string fingerprint, string planJson)
    {
        RequireFingerprint(fingerprint);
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
        var record = new JsonObject
        {
            ["kind"] = "candidate",
            ["fingerprint"] = fingerprint,
            ["planHash"] = PlanFingerprint.Compute(plan).ToLowerInvariant(),
            ["plan"] = planNode,
            ["at"] = Now(),
        };
        Append(record, entries =>
        {
            if (entries.ContainsKey(fingerprint))
                throw new SkillStoreException($"skill '{fingerprint}' is already in the store; entries are never replaced.");
        });
        return Find(fingerprint)!;
    }

    /// <summary>
    /// Approves a Pending candidate. <paramref name="evidence"/> is the run's signed evidence for the
    /// candidate plan; <paramref name="review"/> is a fieri review of exactly that evidence. The review
    /// must be signed by a key different from the run's key: self-approval is refused and nothing is written.
    /// </summary>
    public SkillEntry Approve(string fingerprint, JsonObject evidence, JsonObject review)
    {
        RequireFingerprint(fingerprint);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(review);
        var record = new JsonObject
        {
            ["kind"] = "approved",
            ["fingerprint"] = fingerprint,
            ["evidence"] = evidence.DeepClone(),
            ["review"] = review.DeepClone(),
            ["at"] = Now(),
        };
        Append(record, entries =>
        {
            if (!entries.TryGetValue(fingerprint, out var entry))
                throw new SkillStoreException($"skill '{fingerprint}' is not in the store.");
            if (entry.Status != SkillStatus.Pending)
                throw new SkillStoreException($"skill '{fingerprint}' is {entry.Status}; only a Pending candidate can be approved.");
            var (runKey, approvingKey) = CheckApproval(entry, evidence, review);
            record["runKey"] = runKey;
            record["approvingKey"] = approvingKey;
        });
        return Find(fingerprint)!;
    }

    /// <summary>Revokes an entry by fingerprint. The candidate and any approval records stay in the file.</summary>
    public SkillEntry Revoke(string fingerprint, string? reason = null)
    {
        RequireFingerprint(fingerprint);
        var record = new JsonObject { ["kind"] = "revoked", ["fingerprint"] = fingerprint, ["at"] = Now() };
        if (!string.IsNullOrWhiteSpace(reason)) record["reason"] = reason;
        Append(record, entries =>
        {
            if (!entries.TryGetValue(fingerprint, out var entry))
                throw new SkillStoreException($"skill '{fingerprint}' is not in the store.");
            if (entry.Status == SkillStatus.Revoked)
                throw new SkillStoreException($"skill '{fingerprint}' is already revoked.");
        });
        return Find(fingerprint)!;
    }

    /// <summary>All entries in the order their candidates were added. A missing store file is an empty store.</summary>
    public IReadOnlyList<SkillEntry> List() => [.. Load(ReadLines()).Values];

    /// <summary>The entry for <paramref name="fingerprint"/>, or null.</summary>
    public SkillEntry? Find(string fingerprint) =>
        Load(ReadLines()).TryGetValue(fingerprint ?? "", out var entry) ? entry : null;

    /// <summary>
    /// The replay check before a stored skill is reused. True only when the fingerprint names an
    /// Approved (not revoked) entry, <paramref name="plan"/> has exactly the approved plan hash, and every
    /// step is still within <paramref name="policy"/> (capabilities, network and declared writes, with
    /// relative writes resolved against <paramref name="writeBase"/>). Fails closed: any error is false.
    /// </summary>
    public bool CanReuse(string fingerprint, Plan plan, RunPolicy policy, string? writeBase = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(policy);
        try
        {
            var entry = Find(fingerprint);
            if (entry is null || entry.Status != SkillStatus.Approved) return false;
            if (!string.Equals(PlanFingerprint.Compute(plan).ToLowerInvariant(), entry.PlanHash, StringComparison.Ordinal)) return false;
            if (plan.Rights?.Network == true && !policy.Network) return false;
            foreach (var step in plan.Steps)
                if (step is null || policy.Violation(step, null, writeBase) is not null) return false;
            return true;
        }
        catch (Exception ex) when (ex is SkillStoreException or IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            return false;
        }
    }

    // ---- approval check, shared by Approve and by every load ----

    static (string RunKey, string ApprovingKey) CheckApproval(SkillEntry entry, JsonObject evidence, JsonObject review)
    {
        if (!EvidenceSigning.TryVerify(evidence, out var runKey, out var evidenceSignature, out var evidenceError))
            throw new SkillStoreException($"approval refused: the run evidence signature does not verify: {evidenceError}");
        var evidenceHash = EvidenceSigning.StringField(evidence, "planHash")?.Trim().ToLowerInvariant();
        if (!string.Equals(evidenceHash, entry.PlanHash, StringComparison.Ordinal))
            throw new SkillStoreException($"approval refused: the run evidence is for a different plan than skill '{entry.Fingerprint}'.");
        if (evidence["succeeded"] is not JsonValue succeeded || succeeded.GetValueKind() != JsonValueKind.True)
            throw new SkillStoreException("approval refused: the run evidence does not record a successful run.");
        if (!EvidenceReview.TryVerify(review, out var approvingKey, out var reviewError))
            throw new SkillStoreException($"approval refused: the review does not verify: {reviewError}");
        byte[] reviewed;
        try { reviewed = Convert.FromBase64String(EvidenceSigning.StringField(review, "evidenceSignature") ?? ""); }
        catch (FormatException) { reviewed = []; }
        if (reviewed.Length != evidenceSignature.Length || !CryptographicOperations.FixedTimeEquals(reviewed, evidenceSignature))
            throw new SkillStoreException("approval refused: the review is not a review of this run evidence.");
        if (!string.Equals(EvidenceSigning.StringField(review, "evidencePlanHash")?.Trim().ToLowerInvariant(), entry.PlanHash, StringComparison.Ordinal))
            throw new SkillStoreException("approval refused: the review names a different plan hash.");
        if (CryptographicOperations.FixedTimeEquals(runKey, approvingKey))
            throw new SkillStoreException("self-approval refused: the review is signed by the same key that signed the run.");
        return (Convert.ToBase64String(runKey), Convert.ToBase64String(approvingKey));
    }

    // ---- file access ----

    string Now() => clock.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);

    static void RequireFingerprint(string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint) || fingerprint.Length > MaxFingerprintLength ||
            fingerprint.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new SkillStoreException($"a fingerprint must be 1 to {MaxFingerprintLength} characters with no whitespace or control characters.");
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
    // new record, then writes it as one line at the end. Earlier bytes are never rewritten.
    void Append(JsonObject record, Action<IReadOnlyDictionary<string, SkillEntry>> check)
    {
        RefuseLink();
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        using var stream = new FileStream(Path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        var entries = Load(ReadLines(stream));
        check(entries);
        var line = record.ToJsonString(LineJson);
        // The new line must load exactly as a reader will load it later, or it is not written.
        Load([line], entries);
        if (stream.Length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            var last = stream.ReadByte();
            if (last != '\n') stream.WriteByte((byte)'\n');
        }
        stream.Seek(0, SeekOrigin.End);
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        stream.Write(bytes);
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
        var kind = EvidenceSigning.StringField(record, "kind");
        var fingerprint = EvidenceSigning.StringField(record, "fingerprint") ?? throw new SkillStoreException("a record has no fingerprint.");
        var at = EvidenceSigning.StringField(record, "at") ?? "";
        RequireFingerprint(fingerprint);
        switch (kind)
        {
            case "candidate":
            {
                if (entries.ContainsKey(fingerprint)) throw new SkillStoreException($"skill '{fingerprint}' is added twice.");
                var planText = record["plan"]?.ToJsonString() ?? throw new SkillStoreException("a candidate has no plan.");
                var plan = PlanCodec.Parse(planText);
                var hash = PlanFingerprint.Compute(plan).ToLowerInvariant();
                if (!string.Equals(EvidenceSigning.StringField(record, "planHash"), hash, StringComparison.Ordinal))
                    throw new SkillStoreException($"the planHash recorded for skill '{fingerprint}' does not match its plan.");
                var capabilities = plan.Steps.Select(s => s.Capability).Distinct(StringComparer.Ordinal).ToArray();
                entries[fingerprint] = new SkillEntry(fingerprint, hash, planText, capabilities, SkillStatus.Pending, at);
                break;
            }
            case "approved":
            {
                if (!entries.TryGetValue(fingerprint, out var entry)) throw new SkillStoreException($"skill '{fingerprint}' is approved before it is added.");
                if (entry.Status != SkillStatus.Pending) throw new SkillStoreException($"skill '{fingerprint}' is approved while {entry.Status}.");
                if (record["evidence"] is not JsonObject evidence || record["review"] is not JsonObject review)
                    throw new SkillStoreException($"the approval of skill '{fingerprint}' does not carry its evidence and review.");
                var (runKey, approvingKey) = CheckApproval(entry, evidence, review);
                if (EvidenceSigning.StringField(record, "runKey") is { } recordedRun && recordedRun != runKey ||
                    EvidenceSigning.StringField(record, "approvingKey") is { } recordedApprover && recordedApprover != approvingKey)
                    throw new SkillStoreException($"the keys recorded for the approval of skill '{fingerprint}' do not match its signatures.");
                entries[fingerprint] = entry with { Status = SkillStatus.Approved, RunKey = runKey, ApprovingKey = approvingKey, ApprovedAt = at };
                break;
            }
            case "revoked":
            {
                if (!entries.TryGetValue(fingerprint, out var entry)) throw new SkillStoreException($"skill '{fingerprint}' is revoked before it is added.");
                if (entry.Status == SkillStatus.Revoked) throw new SkillStoreException($"skill '{fingerprint}' is revoked twice.");
                entries[fingerprint] = entry with { Status = SkillStatus.Revoked, RevokedAt = at, RevokeReason = EvidenceSigning.StringField(record, "reason") };
                break;
            }
            default:
                throw new SkillStoreException($"unknown record kind '{kind}'.");
        }
    }
}
