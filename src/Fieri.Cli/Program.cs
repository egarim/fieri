using Fieri.Core;
using Fieri.Compiler;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Fieri.Cli;

public sealed record CliDiagnostic(string Code, string Message, int Line, int Column, string Severity);
public sealed record AnalyzeReport(CliDiagnostic[] Diagnostics);

public static class Program
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };
    internal static readonly ObjectSchema EchoSchema = new(new SchemaField("message", SchemaType.String));

    // T-FIE-25: the Version property from Directory.Build.props. The SDK may append "+<commit>"
    // to the informational version, so only the part before the plus is reported.
    internal static string ProductVersion =>
        (typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0")
        .Split('+')[0];

    const string Usage =
        "Usage: fieri run [--policy policy.json] [--sign key] plan.json | " +
        "fieri verify-evidence [--trusted-keys keys.json] [--require host-run] evidence.json | " +
        "fieri sign evidence.json --key key [--out signed.json] | fieri public-key key | " +
        "fieri key new file | fieri key entry file --key-id id --owner name [--role role] | fieri review evidence.json --key reviewer.key | " +
        "fieri verify-review review.json --evidence evidence.json [--reviewers keys.json] | " +
        "fieri analyze script.csx | fieri self-check | fieri bench [--warmup N] [--repeat N] | " +
        "fieri bench-summary run.json... | fieri matrix-row [--header] [report.json] | " +
        "fieri skill add|approve|revoke|list ... | fieri worker --token <token> | " +
        WorkerCallUsage;

    // T-FIE-54: the one worker-call usage line, shared by the top-level usage and worker-call's own
    // invalid-usage output, so neither can drop an isolation mode the parser accepts.
    internal const string WorkerCallUsage = "fieri worker-call [--worker-isolation default|mxc|bwrap|jobobject|seatbelt|appcontainer] [--root dir] message";

    // T-FIE-09: the checked-in self-check is the same restore/build/test sequence the acceptance gate
    // runs. It is kept in code so the command works in any checkout without an examples/ file.
    internal const string SelfCheckPlan = """
        {
          "evidence": "docs/self-check-evidence.json",
          "steps": [
            { "id": "restore", "capability": "Fieri.Process.Run", "arguments": { "command": "dotnet", "argv": ["restore", "Fieri.slnx"] } },
            { "id": "build", "capability": "Fieri.Process.Run", "arguments": { "command": "dotnet", "argv": ["build", "Fieri.slnx", "-c", "Release"] } },
            { "id": "test", "capability": "Fieri.Process.Run", "arguments": { "command": "dotnet", "argv": ["test", "Fieri.slnx", "-c", "Release"] } }
          ]
        }
        """;

    public static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        return await RunAsync(args, Console.Out, Console.Error, Environment.CurrentDirectory, cts.Token);
    }

    // Entry point used by Main and by tests. Relative paths resolve against workingDirectory.
    public static Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, CancellationToken token = default) =>
        RunAsync(args, stdout, stderr, workingDirectory, new ProcessToolRunner(stderr), token);

    // Same as above with an injectable process runner for Fieri.Process.Run (tests may use a fake).
    public static Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, IProcessRunner processes, CancellationToken token = default) =>
        RunAsync(args, stdout, stderr, workingDirectory, processes, new TestRunnerProcess(stderr), token);

    // T-FIE-33: as above, with an injectable runner for npm test, node --test and python3 -m unittest steps, which
    // run only in a start folder the policy trusts (the default runner is TestRunnerProcess, logging to stderr).
    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, IProcessRunner processes, IProcessRunner testRunner, CancellationToken token = default)
    {
        try
        {
            if (args.Length == 1 && args[0] == "self-check")
                return await RunTypedAsync("self-check", PlanCodec.Parse(SelfCheckPlan), stdout, stderr, workingDirectory, processes, testRunner, token);
            if (args.Length > 0)
            {
                switch (args[0])
                {
                    // T-FIE-25: an installed tool reports the package version, without the
                    // build metadata suffix the SDK may append to the informational version.
                    case "--version":
                    case "-v":
                        await stdout.WriteLineAsync(ProductVersion);
                        return 0;
                    case "verify-evidence":
                        return await VerifyEvidenceAsync(args, stdout, stderr, workingDirectory, token);
                    case "sign":
                        return await SignCommandAsync(args, stdout, stderr, workingDirectory, token);
                    case "public-key":
                        return await PublicKeyAsync(args, stdout, stderr, workingDirectory);
                    case "key":
                        return await KeyCommand.RunAsync(args, stdout, stderr, workingDirectory, token);
                    case "review":
                        return await ReviewAsync(args, stdout, stderr, workingDirectory, token);
                    case "verify-review":
                        return await VerifyReviewCommand.RunAsync(args, stdout, stderr, workingDirectory, token);
                    case "run":
                        return await RunCommandAsync(args, stdout, stderr, workingDirectory, processes, testRunner, token);
                    case "analyze":
                        return await AnalyzeAsync(args, stdout, stderr, workingDirectory, token);
                    case "bench":
                        return await BenchAsync(args, stdout, stderr, workingDirectory, processes, token);
                    // T-FIE-62: read-only summary of saved paired bench --direct runs; runs nothing.
                    case "bench-summary":
                        return await BenchSummary.RunAsync(args, stdout, stderr, workingDirectory);
                    // T-FIE-67: read-only; turns a verify script's JSON report into a VERIFICATION-MATRIX row.
                    case "matrix-row":
                        return await MatrixRow.RunAsync(args, stdout, stderr, workingDirectory);
                    case "skill":
                        return await SkillCommand.RunAsync(args, stdout, stderr, workingDirectory, token);
                    case "worker":
                        return await WorkerAsync(args, stderr, token);
                    case "worker-call":
                        return await WorkerCallAsync(args, stdout, stderr, workingDirectory, token);
                }
            }
            await stderr.WriteLineAsync(Usage);
            return 2;
        }
        catch (OperationCanceledException) { return 130; }
        catch (Exception ex) { await stderr.WriteLineAsync(ex.Message); return 1; }
    }

    // T-FIE-16: "bench" times three fixed cases and prints JSON; it never runs a plan from a file.
    static async Task<int> BenchAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, IProcessRunner processes, CancellationToken token)
    {
        var options = Bench.ParseOptions(args[1..]);
        if (options.Help) { await stdout.WriteLineAsync(Bench.Usage); return 0; }
        if (options.Error is not null) { await stderr.WriteLineAsync($"fieri bench: {options.Error}"); await stderr.WriteLineAsync(Bench.Usage); return 2; }
        // T-FIE-46: the baseline is read and checked before anything runs, so a bad baseline costs no bench time.
        JsonObject? baseline = null;
        string? baselinePath = null;
        if (options.Compare is not null)
        {
            baselinePath = Path.GetFullPath(options.Compare, workingDirectory);
            try { baseline = BenchCompare.Load(baselinePath); }
            catch (BenchBaselineException ex) { await stderr.WriteLineAsync($"fieri bench: {ex.Message}"); return 2; }
        }
        try
        {
            var root = Bench.FindRoot(workingDirectory);
            var report = await Bench.RunAsync(options.Warmup, options.Repeat, options.Extended, root, processes, stderr, token);
            // T-FIE-57: the same self-check commands, run directly, set against the self-check case's median.
            if (options.Direct)
            {
                var selfCheckMedian = report["cases"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "self-check")!["medianMs"]!.GetValue<double>();
                report["overhead"] = await Bench.RunDirectAsync(Bench.SelfCheckPlan(), selfCheckMedian, options.Warmup, options.Repeat, root, stderr, token);
            }
            if (baseline is null)
            {
                await stdout.WriteLineAsync(report.ToJsonString(IndentedJson));
                return 0;
            }
            var comparison = BenchCompare.Compare(report, baseline, baselinePath!);
            report["comparison"] = comparison;
            await stdout.WriteLineAsync(report.ToJsonString(IndentedJson));
            await stderr.WriteLineAsync(BenchCompare.Summary(comparison));
            return BenchCompare.ExitCode(comparison);
        }
        catch (OperationCanceledException) { return 130; }
        catch (Exception ex) { await stderr.WriteLineAsync($"fieri bench: {ex.Message}"); return 1; }
    }

    // T-FIE-21: "worker" hosts the optional length-framed JSON protocol on stdin/stdout. No other
    // command starts a worker, so the default remains disabled. The worker handles only the trusted
    // echo capability; it is a protocol boundary, not a sandbox (R-SEC1).
    static async Task<int> WorkerAsync(string[] args, TextWriter stderr, CancellationToken token)
    {
        const string usage = "Usage: fieri worker --token <token>";
        string? sessionToken = null;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--token" && i + 1 < args.Length && sessionToken is null && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                sessionToken = args[++i];
                continue;
            }
            await stderr.WriteLineAsync(usage);
            return 2;
        }
        if (string.IsNullOrEmpty(sessionToken))
        {
            await stderr.WriteLineAsync(usage);
            return 2;
        }

        var configuration = new WorkerConfiguration(Enabled: true, Token: sessionToken);
        configuration.Validate();
        var registry = new CapabilityRegistry();
        registry.Register("echo", EchoSchema, EchoSchema, CapabilityEffect.None, (value, _) => ValueTask.FromResult(value.Clone()));
        var server = new WorkerServer(configuration, registry, stderr);
        try
        {
            await server.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), token);
            return 0;
        }
        catch (OperationCanceledException) { return 130; }
    }

    // T-FIE-30: "worker-call" starts a worker, sends it one echo request and prints the answer. The
    // isolation mode comes from --worker-isolation, else FIERI_WORKER_ISOLATION; unset is the
    // unchanged default (a plain worker process). WorkerIsolation=mxc starts the worker only through
    // an MXC launcher found at runtime and refuses, exit code 3, when none is present. Neither mode is
    // verified OS-enforced isolation (R-SEC1); the worker runs only the trusted echo capability.
    // T-FIE-32: WorkerIsolation=bwrap starts the worker under bubblewrap on Linux and refuses, exit
    // code 3, when bwrap or prlimit is absent or the host is not Linux. It is opt-in, has no fallback
    // and stays off until an independent review (docs/ARCHITECTURE.md).
    // T-FIE-42: WorkerIsolation=jobobject starts the worker in a Windows Job Object with memory and
    // process limits and refuses, exit code 3 (JobObjectIsolation.NotWindowsRefusal), on a host that
    // is not Windows. Limits, not a sandbox; it has no fallback to another mode.
    // T-FIE-59: WorkerIsolation=seatbelt starts the worker under the macOS Seatbelt sandbox and
    // refuses, exit code 3 (SeatbeltIsolation.NotMacOSRefusal), on a host that is not macOS. This CLI's
    // own echo worker is the only worker it marks trusted. Opt-in, unverified, no fallback.
    // T-FIE-72: WorkerIsolation=appcontainer starts this CLI's own trusted echo worker in a fresh
    // Windows AppContainer profile, deleted when the worker ends, and refuses, exit code 3
    // (AppContainerIsolation.NotWindowsRefusal), on a host that is not Windows. "--isolation" is
    // accepted as another spelling of "--worker-isolation". Opt-in, owner-approved, unreviewed, no fallback.
    static async Task<int> WorkerCallAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, CancellationToken token)
    {
        const string usage = "Usage: " + WorkerCallUsage;
        string? isolationText = null, root = null, message = null;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] is "--worker-isolation" or "--isolation" && i + 1 < args.Length && isolationText is null) { isolationText = args[++i]; continue; }
            if (args[i] == "--root" && i + 1 < args.Length && root is null) { root = args[++i]; continue; }
            if (!args[i].StartsWith("--", StringComparison.Ordinal) && message is null) { message = args[i]; continue; }
            await stderr.WriteLineAsync(usage);
            return 2;
        }
        if (message is null) { await stderr.WriteLineAsync(usage); return 2; }

        WorkerIsolation isolation;
        try { isolation = WorkerIsolationSetting.Parse(isolationText ?? Environment.GetEnvironmentVariable(WorkerIsolationSetting.EnvironmentVariable)); }
        catch (ArgumentException ex) { await stderr.WriteLineAsync($"fieri worker-call: {ex.Message}"); await stderr.WriteLineAsync(usage); return 2; }

        var (fileName, arguments) = OwnWorkerCommand();
        var sessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var configuration = new WorkerConfiguration(Enabled: true, Token: sessionToken);
        using var appContainer = new AppContainerIsolation(workerTrusted: true);
        var starter = new IsolatedWorkerStarter(isolation, new ProcessWorkerLauncher(fileName, arguments), new ExternalMxcLauncherLocator(), fileName, arguments,
            new BwrapSandbox(readOnlyPaths: OwnWorkerReadOnlyPaths(fileName)),
            seatbeltIsolation: new SeatbeltIsolation(workerTrusted: true, readOnlyPaths: OwnWorkerReadOnlyPaths(fileName)),
            appContainerIsolation: appContainer);
        var started = starter.Start(configuration, Path.Combine(workingDirectory, root ?? "."));
        if (!started.Started)
        {
            await stderr.WriteLineAsync($"fieri worker-call: {started.Refusal}");
            return 3;
        }

        using var worker = started.Worker!;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(started.Policy?.Timeout ?? WorkerExecutionOptions.DefaultCallTimeout);
        var request = new JsonObject { ["id"] = 1, ["token"] = sessionToken, ["capability"] = "echo", ["arguments"] = new JsonObject { ["message"] = message } };
        try
        {
            await WorkerProtocol.WriteFrameAsync(worker.Input, System.Text.Encoding.UTF8.GetBytes(request.ToJsonString()), cancellationToken: deadline.Token);
            await worker.Input.FlushAsync(deadline.Token);
            var frame = await WorkerProtocol.ReadFrameAsync(worker.Output, WorkerProtocol.DefaultMaxMessageBytes, deadline.Token);
            if (!frame.IsMessage)
            {
                await stderr.WriteLineAsync($"fieri worker-call: the worker gave no response ({frame.Error ?? frame.Status.ToString()}).");
                return 1;
            }
            await stdout.WriteLineAsync(System.Text.Encoding.UTF8.GetString(frame.Payload));
            return 0;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            await stderr.WriteLineAsync("fieri worker-call: the worker call timed out.");
            return 1;
        }
    }

    // The command that runs this CLI's own "worker": through the dotnet host with Fieri.Cli.dll, or
    // through the apphost (for example the installed .NET tool).
    static (string FileName, string[] Arguments) OwnWorkerCommand()
    {
        var host = Environment.ProcessPath ?? "dotnet";
        return Path.GetFileNameWithoutExtension(host) == "dotnet"
            ? (host, [typeof(Program).Assembly.Location, "worker"])
            : (host, ["worker"]);
    }

    // T-FIE-32: the directories the worker command needs to read inside the bwrap sandbox: this CLI's
    // own directory and the host's directory (both followed through links), e.g. a dotnet in ~/.dotnet.
    // BwrapPolicy.ToArguments refuses any of them that is or contains /home, /root or $HOME (for
    // example a CLI or dotnet placed directly in the home directory), so the run is then refused.
    static string[] OwnWorkerReadOnlyPaths(string fileName)
    {
        var paths = new List<string> { Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) };
        if (Path.IsPathFullyQualified(fileName))
        {
            paths.Add(Path.GetDirectoryName(fileName)!);
            try { paths.Add(Path.GetDirectoryName(ProcessPolicy.ResolveLinks(fileName))!); }
            catch (SymbolicLinkLoopException) { }
        }
        return [.. paths.Where(p => p.Length > 1).Distinct(StringComparer.Ordinal)];
    }

    // T-FIE-12: "run" accepts "--policy <file>", before or after the plan path.
    // T-FIE-17: "run" also accepts "--sign <keyfile>", in any position. The key is loaded (and its
    // mode 600 requirement enforced) before the plan is read, so a bad key runs nothing.
    static async Task<int> RunCommandAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, IProcessRunner processes, IProcessRunner testRunner, CancellationToken token)
    {
        string? policyPath = null, signPath = null, planPath = null;
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--policy" || arg == "--sign")
            {
                if (++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal))
                {
                    await stderr.WriteLineAsync(Usage);
                    return 2;
                }
                if (arg == "--policy") policyPath = args[i];
                else signPath = args[i];
                continue;
            }
            if (arg.StartsWith("--", StringComparison.Ordinal) || planPath is not null)
            {
                await stderr.WriteLineAsync(Usage);
                return 2;
            }
            planPath = arg;
        }
        if (planPath is null)
        {
            await stderr.WriteLineAsync(Usage);
            return 2;
        }

        RunPolicy? policy = null;
        if (policyPath is not null)
        {
            // Loaded and validated before the plan is read; a bad policy runs nothing.
            try { policy = await RunPolicy.LoadAsync(Path.Combine(workingDirectory, policyPath), token); }
            catch (OperationCanceledException) { return 130; }
            catch (RunPolicyException ex)
            {
                await stderr.WriteLineAsync($"fieri: --policy '{policyPath}': {ex.Error}");
                return 1;
            }
        }

        SigningKey? signingKey = null;
        if (signPath is not null)
        {
            try { signingKey = SigningKey.Load(Path.Combine(workingDirectory, signPath)); }
            catch (SigningKeyException ex)
            {
                await stderr.WriteLineAsync($"fieri: {ex.Message}");
                return 1;
            }
        }
        using var key = signingKey;

        var source = await File.ReadAllTextAsync(Path.Combine(workingDirectory, planPath), token);
        // T-FIE-52: a plan that is about to run goes through strict intake; a refused plan runs no step.
        Plan plan;
        try { plan = PlanCodec.ParseStrict(source); }
        catch (Exception ex) when (ex is ArgumentException or JsonException)
        {
            await stderr.WriteLineAsync($"fieri run: {ex.Message}");
            return 1;
        }
        var blocking = new AnalysisPipeline([new DuplicateIdAnalyzer()]).Analyze(plan);
        if (blocking.Any(f => f.Blocking)) { await stdout.WriteLineAsync(JsonSerializer.Serialize(blocking, Json)); return 1; }
        // T-FIE-08: every plan, echo included, runs on the registry-backed PlanExecutor.
        return await RunTypedAsync(planPath, plan, stdout, stderr, workingDirectory, processes, testRunner, token, policy, signingKey);
    }

    static async Task<int> AnalyzeAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, CancellationToken token)
    {
        if (args.Length != 2)
        {
            await stderr.WriteLineAsync(Usage);
            return 2;
        }
        var source = await File.ReadAllTextAsync(Path.Combine(workingDirectory, args[1]), token);
        // Compilation diagnostics only; the script is never executed.
        var findings = ScriptAnalysis.Analyze(source, token);
        var report = new AnalyzeReport(findings.Select(f => new CliDiagnostic(f.Id, f.Message, f.Line, f.Column, f.Severity)).ToArray());
        await stdout.WriteLineAsync(JsonSerializer.Serialize(report, Json));
        return findings.Any(d => d.Severity == "Error") ? 1 : 0;
    }

    // T-FIE-17: checks the Ed25519 signature over the canonical unsigned evidence, the recorded
    // environment (commit) and the plan fingerprint. The private key is never needed or printed.
    // T-FIE-28: with "--trusted-keys <file>" (in any position) the signing public key must also be one
    // of the listed keys, and the key id and owner that signed are reported. The list is loaded first,
    // so a missing or malformed list refuses before any evidence is read.
    // T-FIE-31: with "--require host-run" evidence whose attestation is "host-checked" is refused; the
    // attestation kind is always printed, and legacy run evidence with no field is treated as host-run.
    static async Task<int> VerifyEvidenceAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, CancellationToken token)
    {
        string? trustedKeysPath = null, evidencePath = null, requiredAttestation = null;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--trusted-keys" && trustedKeysPath is null && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                trustedKeysPath = args[++i];
                continue;
            }
            if (args[i] == "--require" && requiredAttestation is null && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                requiredAttestation = args[++i];
                continue;
            }
            if (args[i].StartsWith("--", StringComparison.Ordinal) || evidencePath is not null)
            {
                await stderr.WriteLineAsync(Usage);
                return 2;
            }
            evidencePath = args[i];
        }
        if (evidencePath is null)
        {
            await stderr.WriteLineAsync(Usage);
            return 2;
        }
        if (requiredAttestation is not null && requiredAttestation != Attestation.HostRun)
        {
            await stderr.WriteLineAsync($"fieri: --require accepts only 'host-run'; found '{requiredAttestation}'.");
            await stderr.WriteLineAsync(Usage);
            return 2;
        }

        TrustedKeys? trustedKeys = null;
        if (trustedKeysPath is not null)
        {
            try { trustedKeys = TrustedKeys.Load(Path.Combine(workingDirectory, trustedKeysPath)); }
            catch (TrustedKeysException ex)
            {
                await stderr.WriteLineAsync($"fieri: trusted keys refused: {ex.Message}");
                return 1;
            }
        }

        var evidence = await ReadJsonObjectAsync(Path.Combine(workingDirectory, evidencePath), "evidence", stderr, token);
        if (evidence is null) return 1;
        if (evidence["signature"] is not JsonObject)
        {
            await stderr.WriteLineAsync("fieri: signature missing: the evidence is not signed.");
            return 1;
        }

        // The recorded commit is part of the signed evidence. It is compared with this checkout before
        // the signature so a commit that no longer describes the environment is named as such.
        var recordedCommit = StringField(evidence, "commit");
        var currentCommit = GitCommit.TryRead(workingDirectory);
        if (!string.IsNullOrEmpty(recordedCommit) && currentCommit is not null &&
            !string.Equals(recordedCommit, currentCommit, StringComparison.OrdinalIgnoreCase))
        {
            await stderr.WriteLineAsync($"fieri: environment mismatch: the evidence records commit {recordedCommit}, but the current checkout is {currentCommit}.");
            return 1;
        }

        if (!EvidenceSigning.TryVerify(evidence, out var signerPublicKey, out _, out var signatureError))
        {
            await stderr.WriteLineAsync($"fieri: signature mismatch: {signatureError}");
            return 1;
        }

        // T-FIE-31: the attestation is part of the signed bytes, so it is read only after the
        // signature verifies. An absent field is the legacy run path: host-run. A present field must
        // be exactly "host-run" or "host-checked"; a number, an empty string or null is refused
        // instead of being treated as host-run, so malformed evidence fails closed.
        string attestation;
        if (!evidence.TryGetPropertyValue("attestation", out var attestationNode))
        {
            attestation = Attestation.HostRun;
        }
        else if (attestationNode is JsonValue attestationValue &&
                 attestationValue.GetValueKind() == JsonValueKind.String &&
                 attestationValue.GetValue<string>() is { } recordedAttestation &&
                 (recordedAttestation == Attestation.HostRun || recordedAttestation == Attestation.HostChecked))
        {
            attestation = recordedAttestation;
        }
        else
        {
            var shown = attestationNode is null ? "null" : attestationNode.ToJsonString();
            await stderr.WriteLineAsync(
                $"fieri: attestation malformed: the signed evidence records {shown}; expected \"{Attestation.HostRun}\" or \"{Attestation.HostChecked}\".");
            return 1;
        }
        if (requiredAttestation is not null && attestation != requiredAttestation)
        {
            await stderr.WriteLineAsync(attestation == Attestation.HostChecked
                ? "fieri: attestation required host-run: this evidence is host-checked; the host checked evidence made elsewhere and did not run the plan."
                : $"fieri: attestation required {requiredAttestation}: the evidence records '{attestation}'.");
            return 1;
        }

        TrustedKey? knownSigner = null;
        if (trustedKeys is not null)
        {
            knownSigner = trustedKeys.Find(signerPublicKey);
            if (knownSigner is null)
            {
                await stderr.WriteLineAsync($"fieri: unknown key: no listed key in '{trustedKeysPath}' matches the key that signed the evidence.");
                return 1;
            }
        }

        if (await PlanFingerprintProblemAsync(evidence, workingDirectory, token) is { } planProblem)
        {
            await stderr.WriteLineAsync($"fieri: plan fingerprint mismatch: {planProblem}");
            return 1;
        }

        await stdout.WriteLineAsync("fieri: signature OK");
        if (knownSigner is not null)
            await stdout.WriteLineAsync($"fieri: signed by known key '{knownSigner.KeyId}' (owner: {knownSigner.Owner})");
        await stdout.WriteLineAsync($"fieri: attestation: {attestation}");
        await stdout.WriteLineAsync("fieri: plan fingerprint OK");
        return 0;
    }

    // T-FIE-31: "sign" takes unsigned evidence produced elsewhere and a private key file, checks the
    // evidence against docs/evidence-schema.json (the copy embedded in Fieri.Core), its planHash and every listed output file hash, then
    // signs it with attestation "host-checked" and signerRole "checker". It never runs a plan step:
    // the only plan access is reading the named file to recompute its fingerprint.
    static async Task<int> SignCommandAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, CancellationToken token)
    {
        string? evidenceArg = null, keyArg = null, outArg = null;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--key" || args[i] == "--out")
            {
                var option = args[i];
                if (++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal))
                {
                    await stderr.WriteLineAsync(Usage);
                    return 2;
                }
                if (option == "--key") keyArg = args[i];
                else outArg = args[i];
                continue;
            }
            if (args[i].StartsWith("--", StringComparison.Ordinal) || evidenceArg is not null)
            {
                await stderr.WriteLineAsync(Usage);
                return 2;
            }
            evidenceArg = args[i];
        }
        if (evidenceArg is null || keyArg is null)
        {
            await stderr.WriteLineAsync(Usage);
            return 2;
        }

        var evidencePath = Path.GetFullPath(Path.Combine(workingDirectory, evidenceArg));

        // The key is loaded and its mode-600 requirement enforced before the evidence is read, so an
        // unsafe key file refuses without signing anything.
        SigningKey signingKey;
        try { signingKey = SigningKey.Load(Path.Combine(workingDirectory, keyArg)); }
        catch (SigningKeyException ex)
        {
            await stderr.WriteLineAsync($"fieri: {ex.Message}");
            return 1;
        }

        using (signingKey)
        {
            try
            {
                var evidence = await ReadJsonObjectAsync(evidencePath, "evidence", stderr, token);
                if (evidence is null) return 1;

                // Already signed, or altered after signing: either way nothing is written.
                if (evidence.ContainsKey("signature"))
                {
                    if (EvidenceSigning.TryVerify(evidence, out _, out _, out _))
                        throw new HostSigningException("the evidence is already signed.");
                    throw new HostSigningException("the evidence signature does not verify: it was altered after signing.");
                }

                // T-FIE-35: only the schema built into Fieri.Core counts; a docs/evidence-schema.json
                // in the working folder or a parent is never read.
                var schemaErrors = EvidenceSchema.Validate(EvidenceSchema.Embedded(), evidence);
                if (schemaErrors.Count > 0)
                    throw new HostSigningException(
                        $"the evidence does not match docs/evidence-schema.json: {schemaErrors[0]}");

                if (await PlanFingerprintProblemAsync(evidence, workingDirectory, token) is { } planProblem)
                    throw new HostSigningException(planProblem);

                await EvidenceOutputHashes.VerifyAsync(evidence, workingDirectory, token);

                // Every check has passed; only now are the attestation fields added and the bytes signed.
                // The output never records "host-run": this host did not run the plan.
                evidence["attestation"] = Attestation.HostChecked;
                evidence["signerRole"] = Attestation.CheckerRole;
                EvidenceSigning.Sign(evidence, signingKey);

                var outputPath = outArg is not null
                    ? Path.GetFullPath(Path.Combine(workingDirectory, outArg))
                    : DefaultSignedPath(evidencePath);
                if (string.Equals(Path.GetFullPath(outputPath), Path.GetFullPath(evidencePath), StringComparison.Ordinal))
                    throw new HostSigningException("the signed output would overwrite the unsigned evidence; choose another path.");

                await SignedEvidenceFile.WriteAsync(outputPath, evidence.ToJsonString(IndentedJson) + "\n", token);
                await stdout.WriteLineAsync($"fieri: signed evidence written: {outputPath}");
                return 0;
            }
            catch (HostSigningException ex)
            {
                await stderr.WriteLineAsync($"fieri: sign refused: {ex.Message}");
                return 1;
            }
        }
    }

    static string DefaultSignedPath(string evidenceFullPath)
    {
        var name = Path.GetFileName(evidenceFullPath);
        var stem = name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? name[..^".json".Length] : name;
        return Path.Combine(Path.GetDirectoryName(evidenceFullPath) ?? ".", stem + ".signed.json");
    }

    // T-FIE-28: prints the base64 public key of a private key file (mode 600, as for --sign), so it can
    // be listed in a trusted-keys file. Only the public half is ever written; the seed is cleared on dispose.
    static async Task<int> PublicKeyAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory)
    {
        if (args.Length != 2 || args[1].StartsWith("--", StringComparison.Ordinal))
        {
            await stderr.WriteLineAsync(Usage);
            return 2;
        }
        var path = Path.Combine(workingDirectory, args[1]);
        if (!File.Exists(path))
        {
            await stderr.WriteLineAsync($"fieri: the key file '{args[1]}' was not found.");
            return 1;
        }
        SigningKey key;
        try { key = SigningKey.Load(path); }
        catch (SigningKeyException ex)
        {
            await stderr.WriteLineAsync($"fieri: {ex.Message}");
            return 1;
        }
        using (key)
            await stdout.WriteLineAsync(key.PublicKeyBase64);
        return 0;
    }

    static async Task<string?> PlanFingerprintProblemAsync(JsonObject evidence, string workingDirectory, CancellationToken token)
    {
        var planField = StringField(evidence, "plan");
        var planHash = StringField(evidence, "planHash");
        if (string.IsNullOrWhiteSpace(planField)) return "the evidence does not name a plan.";
        if (string.IsNullOrWhiteSpace(planHash)) return "the evidence does not carry a planHash.";
        var root = Path.GetFullPath(workingDirectory);
        string full;
        try { full = Path.GetFullPath(Path.Combine(root, planField)); }
        catch (Exception ex) { return $"the plan path '{planField}' could not be resolved: {ex.Message}"; }
        if (!ProcessPolicy.IsInside(root, full)) return $"the plan path '{planField}' resolves outside the working directory.";
        if (!File.Exists(full)) return $"the plan '{planField}' was not found in the working directory.";
        string source;
        try { source = await File.ReadAllTextAsync(full, token); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"the plan '{planField}' could not be read: {ex.Message}"; }
        Plan plan;
        try { plan = PlanCodec.Parse(source); }
        catch (ArgumentException ex) { return $"the plan '{planField}' is not valid: {ex.Message}"; }
        var actual = PlanFingerprint.Compute(plan).ToLowerInvariant();
        return string.Equals(actual, planHash.Trim().ToLowerInvariant(), StringComparison.Ordinal)
            ? null
            : $"the planHash does not match the plan '{planField}'.";
    }

    // T-FIE-17: signs an independent review of already-signed evidence with a different key. The
    // review is written next to the evidence as "<name>.review.json". The same key that signed the
    // evidence is refused as self-review, and no review file is created or changed then.
    static async Task<int> ReviewAsync(string[] args, TextWriter stdout, TextWriter stderr, string workingDirectory, CancellationToken token)
    {
        if (args.Length != 4)
        {
            await stderr.WriteLineAsync(Usage);
            return 2;
        }
        string evidenceArg, keyArg;
        if (args[1] == "--key") { keyArg = args[2]; evidenceArg = args[3]; }
        else if (args[2] == "--key") { evidenceArg = args[1]; keyArg = args[3]; }
        else
        {
            await stderr.WriteLineAsync(Usage);
            return 2;
        }
        if (evidenceArg == "--key" || keyArg == "--key")
        {
            await stderr.WriteLineAsync(Usage);
            return 2;
        }

        var evidencePath = Path.GetFullPath(Path.Combine(workingDirectory, evidenceArg));
        var evidence = await ReadJsonObjectAsync(evidencePath, "evidence", stderr, token);
        if (evidence is null) return 1;
        if (!EvidenceSigning.TryVerify(evidence, out var evidencePublicKey, out var evidenceSignature, out var signatureError))
        {
            await stderr.WriteLineAsync($"fieri: signature mismatch: {signatureError}");
            return 1;
        }

        SigningKey reviewer;
        try { reviewer = SigningKey.Load(Path.Combine(workingDirectory, keyArg)); }
        catch (SigningKeyException ex)
        {
            await stderr.WriteLineAsync($"fieri: {ex.Message}");
            return 1;
        }
        using (reviewer)
        {
            if (CryptographicOperations.FixedTimeEquals(evidencePublicKey, reviewer.PublicKey))
            {
                await stderr.WriteLineAsync("fieri: self-review refused: the review key is the same key that signed the evidence.");
                return 1;
            }

            var review = new JsonObject
            {
                ["schemaVersion"] = EvidenceManifest.SchemaVersion,
                ["kind"] = "review",
                ["evidence"] = evidenceArg.Replace('\\', '/'),
                ["evidencePlanHash"] = StringField(evidence, "planHash"),
                ["evidenceCommit"] = StringField(evidence, "commit"),
                ["evidenceSignature"] = Convert.ToBase64String(evidenceSignature),
                ["reviewerPublicKey"] = reviewer.PublicKeyBase64,
            };
            var reviewSignature = reviewer.Sign(CanonicalJson.Utf8(review));
            review["signature"] = new JsonObject
            {
                ["algorithm"] = EvidenceSigning.Algorithm,
                ["publicKey"] = reviewer.PublicKeyBase64,
                ["signature"] = Convert.ToBase64String(reviewSignature),
            };

            var reviewPath = ReviewPath(evidencePath);
            // T-FIE-17: the review file goes through the same safe write as evidence, so a symbolic
            // link planted at the review path is refused instead of redirecting the write.
            ProjectCheckResult written;
            try
            {
                written = await EvidencePathPolicy.WriteAsync(
                    Path.GetDirectoryName(reviewPath)!, Path.GetFileName(reviewPath),
                    review.ToJsonString(IndentedJson) + "\n", token);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await stderr.WriteLineAsync($"fieri: the review could not be written: {ex.Message}");
                return 1;
            }
            if (!written.Allowed)
            {
                await stderr.WriteLineAsync($"fieri: the review could not be written: {written.Error}");
                return 1;
            }
            await stdout.WriteLineAsync($"fieri: review written: {reviewPath}");
            return 0;
        }
    }

    static string ReviewPath(string evidenceFullPath)
    {
        var name = Path.GetFileName(evidenceFullPath);
        var stem = name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? name[..^".json".Length] : name;
        return Path.Combine(Path.GetDirectoryName(evidenceFullPath) ?? ".", stem + ".review.json");
    }

    static async Task<JsonObject?> ReadJsonObjectAsync(string path, string what, TextWriter stderr, CancellationToken token)
    {
        string text;
        try { text = await File.ReadAllTextAsync(path, token); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await stderr.WriteLineAsync($"fieri: the {what} could not be read: {ex.Message}");
            return null;
        }
        try
        {
            if (JsonNode.Parse(text) is JsonObject value) return value;
        }
        catch (JsonException ex)
        {
            await stderr.WriteLineAsync($"fieri: the {what} is not valid JSON: {ex.Message}");
            return null;
        }
        await stderr.WriteLineAsync($"fieri: the {what} is not a JSON object.");
        return null;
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

    // T-FIE-07: typed plans run on the PlanExecutor with only the typed Fieri.Process.Run capability, and
    // produce an evidence manifest (stdout, and the plan's "evidence" path when it declares one).
    // T-FIE-09: a declared evidence path that is a symbolic link is refused before anything runs.
    // T-FIE-17: with a signing key the manifest carries a top-level "signature"; unsigned output is unchanged.
    // T-FIE-33: the start folder (workingDirectory) is the PlanExecutor's WorkTree only when the --policy lists exactly
    // that folder in "trustedRepositories". A plan with an npm, node or python3 step is refused before any step runs
    // when there is no policy or the start folder is not listed; the refusal is printed as a manifest with status "Refused".
    /// <summary>
    /// The capability registry of typed `fieri run` plans: Fieri.Process.Run, echo and (T-FIE-34) Fieri.Code.Apply on the
    /// start folder <paramref name="root"/>. The MCP server's run_plan registers the same capabilities.
    /// </summary>
    public static CapabilityRegistry BuildTypedRegistry(string root, RunPolicy? policy, IProcessRunner processes, IProcessRunner testRunner)
    {
        var workTree = StartFolderTrust.TrustedWorkTree(root, policy);
        var registry = new CapabilityRegistry();
        ProcessCapability.Register(registry, processes, root, workTree is null ? null : policy!.TrustedRepositories, testRunner);
        registry.Register("echo", EchoSchema, EchoSchema, CapabilityEffect.None, (value, _) => ValueTask.FromResult(value.Clone()));
        CodeApplyCapability.Register(registry, root);
        return registry;
    }

    static async Task<int> RunTypedAsync(string planPath, Plan plan, TextWriter stdout, TextWriter stderr, string workingDirectory, IProcessRunner processes, IProcessRunner testRunner, CancellationToken token, RunPolicy? policy = null, SigningKey? signingKey = null)
    {
        var root = Path.GetFullPath(workingDirectory);
        if (plan.Evidence is not null)
        {
            var check = EvidencePathPolicy.Check(root, plan.Evidence);
            if (!check.Allowed)
            {
                await stderr.WriteLineAsync($"fieri: {check.Error}");
                return 1;
            }
        }
        var workTree = StartFolderTrust.TrustedWorkTree(root, policy);
        var registry = BuildTypedRegistry(root, policy, processes, testRunner);
        // T-FIE-08: the plan declares its own rights. WriteRoot resolves against the plan's folder; a plan that
        // declares nothing may write only in its own folder and has no network. Effects are enforced in preflight.
        var planFolder = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(root, planPath))) ?? root;
        var rights = new EffectRights(
            plan.Rights?.WriteRoot is { } writeRoot ? Path.GetFullPath(Path.Combine(planFolder, writeRoot)) : planFolder,
            plan.Rights?.Network ?? false);
        // T-FIE-33: an npm, node or python3 step with no policy or from an untrusted start folder is refused before
        // anything else runs; the refusal still produces a manifest (status "Refused", no step run).
        var untrusted = StartFolderTrust.Refusal(plan, root, policy);
        // T-FIE-12: the caller's policy is checked for the whole plan first, so its refusal is the one reported.
        // T-FIE-33: test-runner steps are checked against the trusted start folder.
        var refused = policy is null || untrusted is not null ? null : (plan.Steps ?? []).Where(s => s is not null)
            .Select(s => policy.Violation(s, registry.Describe(s.Capability), rights.WriteRoot, workTree)).FirstOrDefault(v => v is not null);
        // The evidence file the plan asks for is a write too: it must be under a policy write root.
        var evidenceOutsidePolicy = policy is not null && plan.Evidence is not null &&
            !policy.WriteRoots.Any(r => EffectRights.IsInside(r, Path.GetFullPath(Path.Combine(root, plan.Evidence))));
        if (refused is null && untrusted is null && evidenceOutsidePolicy)
            refused = $"the plan's evidence path '{plan.Evidence}' is not under any --policy write root [{string.Join(", ", policy!.WriteRoots)}].";
        // T-FIE-34: a Fieri.Code.Apply step runs only when the --policy grants its Write effect on the start folder.
        if (refused is null && untrusted is null && CodeApplyCapability.PolicyRefusal(plan, root, policy) is { } writeDenied)
            refused = writeDenied;
        if (refused is not null)
        {
            await stderr.WriteLineAsync($"fieri: Refused by --policy: {refused}");
            return 1;
        }
        // The process allow-list is checked for the whole plan before any step starts.
        var evidence = untrusted is not null
            ? StartFolderTrust.Refused(plan, untrusted)
            : ProcessCapability.Preflight(plan, root, workTree is null ? null : policy!.TrustedRepositories) is { } rejected
            ? new ExecutionEvidence(PlanFingerprint.Compute(plan), [], ExecutionStatus.InvalidInput, rejected)
            : await new PlanExecutor(registry) { WorkTree = workTree }.ExecuteAsync(plan, null, rights, policy, token);
        if (untrusted is null && evidence.Status is (ExecutionStatus.EffectDenied or ExecutionStatus.PolicyDenied))
        {
            // Refused before any step ran: a diagnostic and no step evidence.
            await stderr.WriteLineAsync($"fieri: {evidence.Error}");
            return 1;
        }
        var commit = GitCommit.TryRead(root);
        if (commit is null) await stderr.WriteLineAsync("fieri: warning: the current git commit could not be read; evidence commit is null.");
        var manifest = EvidenceManifest.Build(planPath, commit, evidence, registry, plan);
        if (untrusted is not null) manifest["status"] = "Refused";
        if (signingKey is not null) EvidenceSigning.Sign(manifest, signingKey);
        var manifestText = manifest.ToJsonString(IndentedJson);
        await stdout.WriteLineAsync(manifestText);
        // A refused plan's manifest is written only where the policy (if any) allows the evidence write.
        if (plan.Evidence is not null && !(untrusted is not null && evidenceOutsidePolicy))
        {
            // The path is checked again at write time; a link planted during the run is refused.
            var written = await EvidencePathPolicy.WriteAsync(root, plan.Evidence, manifestText + "\n", CancellationToken.None);
            if (!written.Allowed)
            {
                await stderr.WriteLineAsync($"fieri: {written.Error}");
                return 1;
            }
        }
        if (evidence.Succeeded) return 0;
        await stderr.WriteLineAsync($"fieri: plan {evidence.Status}: {evidence.Error}");
        return evidence.Status == ExecutionStatus.Cancelled ? 130 : 1;
    }
}
