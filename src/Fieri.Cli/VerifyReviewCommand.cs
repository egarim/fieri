using Fieri.Core;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Cli;

// T-FIE-49: "fieri verify-review <review.json> --evidence <e.json> [--reviewers keys.json]" checks a review
// against its signed evidence and, optionally, a reviewers file. It needs no skill store and stores nothing:
// it reads the files it is given, prints the result and writes no file. Exit 0 when the review verifies,
// 1 when it is refused, 2 for missing or invalid arguments or an input file that is not readable JSON.
// T-FIE-56: "--reviewers-root <dir>" (exclusive with --reviewers) takes the reviewers from a signed
// fieri-reviewers/1 envelope pinned by the root's root.pub; a tampered, wrong-root or expired registry is
// refused (exit 2) before the review or evidence is read.
public static class VerifyReviewCommand
{
    internal const string Usage = "Usage: fieri verify-review <review.json> --evidence <evidence.json> [--reviewers keys.json | --reviewers-root dir]";

    /// <summary>Runs the command; <paramref name="args"/> starts with "verify-review". Relative paths resolve against <paramref name="workingDirectory"/>.</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, CancellationToken token = default)
    {
        string? reviewArg = null, evidenceArg = null, reviewersArg = null, rootArg = null;
        for (var i = 1; i < args.Length; i++)
        {
            if ((args[i] == "--evidence" || args[i] == "--reviewers" || args[i] == "--reviewers-root") && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                if (args[i] == "--evidence" && evidenceArg is null) { evidenceArg = args[++i]; continue; }
                if (args[i] == "--reviewers" && reviewersArg is null) { reviewersArg = args[++i]; continue; }
                if (args[i] == "--reviewers-root" && rootArg is null) { rootArg = args[++i]; continue; }
            }
            if (args[i].StartsWith("--", StringComparison.Ordinal) || reviewArg is not null)
            {
                await stderr.WriteLineAsync(Usage);
                return 2;
            }
            reviewArg = args[i];
        }
        if (reviewArg is null || evidenceArg is null || (reviewersArg is not null && rootArg is not null))
        {
            await stderr.WriteLineAsync(Usage);
            return 2;
        }

        // The reviewers file is read first, so a bad list refuses before any review is looked at.
        TrustedKeys? reviewers = null;
        if (reviewersArg is not null)
        {
            try { reviewers = TrustedKeys.Load(Path.Combine(workingDirectory, reviewersArg)); }
            catch (TrustedKeysException ex)
            {
                await stderr.WriteLineAsync($"fieri: reviewers refused: {ex.Message}");
                return 2;
            }
        }
        else if (rootArg is not null)
        {
            try { reviewers = ReviewerRegistry.FromRoot(Path.Combine(workingDirectory, rootArg)).Reviewers; }
            catch (ReviewerRegistryException ex)
            {
                await stderr.WriteLineAsync($"fieri: reviewers root refused: {ex.Message}");
                return 2;
            }
        }

        var review = await ReadAsync(Path.Combine(workingDirectory, reviewArg), "review", stderr, token);
        if (review is null) return 2;
        var evidence = await ReadAsync(Path.Combine(workingDirectory, evidenceArg), "evidence", stderr, token);
        if (evidence is null) return 2;

        var result = ReviewVerification.Verify(review, evidence, reviewers);
        if (!result.Succeeded)
        {
            await stderr.WriteLineAsync($"fieri: review refused: {result.Error}");
            return result.ExitCode;
        }
        await stdout.WriteLineAsync("fieri: evidence signature OK");
        await stdout.WriteLineAsync("fieri: review signature OK");
        await stdout.WriteLineAsync("fieri: review matches the evidence");
        if (result.Reviewer is { } reviewer && result.EvidenceSigner is { } signer)
            await stdout.WriteLineAsync(
                $"fieri: reviewed by listed reviewer '{reviewer.KeyId}' (owner: {reviewer.Owner}) for evidence key '{signer.KeyId}' (owner: {signer.Owner})");
        return result.ExitCode;
    }

    static async Task<JsonObject?> ReadAsync(string path, string what, TextWriter stderr, CancellationToken token)
    {
        string text;
        try { text = await File.ReadAllTextAsync(path, token); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await stderr.WriteLineAsync($"fieri: the {what} could not be read: {ex.Message}");
            await stderr.WriteLineAsync(Usage);
            return null;
        }
        try
        {
            if (JsonNode.Parse(text) is JsonObject value) return value;
        }
        catch (JsonException ex)
        {
            await stderr.WriteLineAsync($"fieri: the {what} is not valid JSON: {ex.Message}");
            await stderr.WriteLineAsync(Usage);
            return null;
        }
        await stderr.WriteLineAsync($"fieri: the {what} is not a JSON object.");
        await stderr.WriteLineAsync(Usage);
        return null;
    }
}
