using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Core;
namespace Fieri.Cli;

/// <summary>Timings of one benchmark case, in milliseconds.</summary>
public sealed record BenchCase(string Name, int Steps, int Warmup, int Repeat, double MedianMs, double P95Ms, double[] SamplesMs);

/// <summary>
/// T-FIE-16: <c>fieri bench</c>. Three fixed cases, each run <c>warmup</c> times untimed and then
/// <c>repeat</c> times timed with a <see cref="Stopwatch"/>:
/// <list type="bullet">
/// <item><c>echo-10</c>: a 10-step plan of the in-process <c>echo</c> capability through <see cref="PlanExecutor"/>
/// (registry, preflight, schema checks, evidence).</item>
/// <item><c>self-check</c>: the built-in self-check plan (dotnet restore, build, test) through <see cref="PlanExecutor"/>
/// with the given process runner. No evidence file is written.</item>
/// <item><c>direct-echo-10</c>: the same 10 echo messages as direct OS process invocations of <c>echo</c>, without Fieri.</item>
/// </list>
/// The output is a JSON object with the keys commit, sdk, os, arch, machine and cases. Timings are only what was measured.
/// T-FIE-46: <c>--extended</c> appends two opt-in cases (<c>worker-protocol-echo-10</c>, <c>skill-store-lookup-100</c>),
/// and <c>--compare</c> adds a <c>comparison</c> key (see <see cref="BenchCompare"/>). Every case also carries
/// <c>result</c> = <c>Passed</c>: a case that fails throws <see cref="BenchFailedException"/> and is never reported.
/// T-FIE-57: <c>--direct</c> adds an <c>overhead</c> key (see <see cref="RunDirectAsync"/>): the self-check plan's
/// commands run directly, without Fieri, and their median is set against the <c>self-check</c> case's median.
/// T-FIE-61: those direct runs are timed as alternating pairs with the plan through Fieri (<see cref="RunPairsAsync"/>),
/// <c>dotnet test</c> gets the TRX logger on both sides, and <c>overhead.paired</c> carries <see cref="PairStats"/> and an
/// <see cref="OverheadVerdict"/>.
/// </summary>
public static class Bench
{
    public const int DefaultWarmup = 1;
    public const int DefaultRepeat = 5;
    public const int EchoSteps = 10;
    public static readonly string[] CaseNames = ["echo-10", "self-check", "direct-echo-10"];

    // T-FIE-46: the opt-in cases `--extended` adds after the default three.
    public const string WorkerProtocolCase = "worker-protocol-echo-10";
    public const string SkillStoreCase = "skill-store-lookup-100";
    public const int SkillStoreEntries = 100;
    public static readonly string[] ExtendedCaseNames = [WorkerProtocolCase, SkillStoreCase];

    // T-FIE-46: a case regresses when its current median is above RegressionRatio times the baseline median
    // and also more than RegressionFloorMs above it (the floor keeps sub-millisecond jitter from counting).
    public const double RegressionRatio = 1.5;
    public const double RegressionFloorMs = 1.0;
    public const int RegressionExitCode = 3;
    public static readonly string[] EnvironmentKeys = ["sdk", "os", "arch", "machine"];
    public const string PassedResult = "Passed";

    /// <summary>T-FIE-46: the case names a run selects: the default three, then the two extended ones with <c>--extended</c>.</summary>
    public static string[] SelectedCaseNames(bool extended) => extended ? [.. CaseNames, .. ExtendedCaseNames] : [.. CaseNames];

    public static string Usage =>
        $"""
        Usage: fieri bench [--warmup N] [--repeat N] [--extended] [--compare baseline.json] [--direct]

        Runs three fixed cases and prints JSON (commit, sdk, os, arch, machine, cases) to stdout:
          echo-10         a {EchoSteps}-step echo plan through the PlanExecutor
          self-check      the self-check plan (dotnet restore, build, test) through the PlanExecutor; writes no evidence file
          direct-echo-10  the same {EchoSteps} echo messages as direct process invocations of 'echo'

        With --extended, two more cases run after those three:
          {WorkerProtocolCase}  {EchoSteps} framed echo requests through an in-process WorkerServer session (no process is started)
          {SkillStoreCase}   {SkillStoreEntries} lookups by fingerprint in an in-memory skill store holding {SkillStoreEntries} candidates

        Options:
          --warmup N   untimed runs of each case before timing (default: {DefaultWarmup}, minimum 0)
          --repeat N   timed runs of each case; median and p95 are taken over them (default: {DefaultRepeat}, minimum 1)
          --extended   also run the two extended cases
          --compare F  compare this run with a saved `fieri bench` JSON F. Only when sdk, os, arch and machine all
                       match is a regression judged: a case regresses when its median is above {RegressionRatio}x the
                       baseline median and more than {RegressionFloorMs} ms above it; then the exit code is {RegressionExitCode}.
                       The comparison verdict is same-environment or different-environment; when the
                       environments differ nothing is judged and the exit code is 0.
          --direct     also run the self-check plan's commands (command followed by argv) directly, without
                       Fieri, with the same warm-up and repeat, and add an 'overhead' object: commandCount, each
                       command's argv and exit code, the direct timings, and the self-check median minus the
                       direct median (overheadMs) and their ratio. The timed runs are N alternating pairs
                       (Fieri then direct, direct then Fieri, ...); dotnet test gets a TRX logger on both
                       sides. 'overhead.paired' holds the per-pair samples, medians, diffMin, diffMax,
                       noiseMs (MAD of the Fieri-minus-direct differences) and a verdict: {string.Join(", ", OverheadVerdict.All)}
          --help       show this help
        """;

    /// <summary>Parses bench arguments (without the leading "bench"). Error is non-null on bad input.</summary>
    public static (int Warmup, int Repeat, bool Help, string? Error) Parse(IReadOnlyList<string> args)
    {
        var options = ParseOptions(args);
        return (options.Warmup, options.Repeat, options.Help, options.Error);
    }

    /// <summary>T-FIE-46: parses every bench option, including --extended and --compare. Error is non-null on bad input.</summary>
    public static BenchOptions ParseOptions(IReadOnlyList<string> args)
    {
        int warmup = DefaultWarmup, repeat = DefaultRepeat;
        bool seenWarmup = false, seenRepeat = false, extended = false, direct = false;
        string? compare = null;
        static BenchOptions Fail(string error) => new(0, 0, false, null, false, error);
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--help" or "-h":
                    return new BenchOptions(warmup, repeat, extended, compare, true, null, direct);
                case "--extended":
                    if (extended) return Fail("--extended is given twice.");
                    extended = true;
                    break;
                case "--direct":
                    if (direct) return Fail("--direct is given twice.");
                    direct = true;
                    break;
                case "--compare":
                    if (compare is not null) return Fail("--compare is given twice.");
                    if (i + 1 >= args.Count || args[i + 1].Length == 0) return Fail("--compare needs a baseline file.");
                    compare = args[++i];
                    break;
                case "--warmup" or "--repeat":
                    var name = args[i];
                    if ((name == "--warmup" && seenWarmup) || (name == "--repeat" && seenRepeat)) return Fail($"{name} is given twice.");
                    if (i + 1 >= args.Count) return Fail($"{name} needs a value.");
                    if (!int.TryParse(args[++i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value))
                        return Fail($"{name} must be a whole number, not '{args[i]}'.");
                    if (name == "--warmup") { warmup = value; seenWarmup = true; }
                    else
                    {
                        if (value < 1) return Fail("--repeat must be at least 1.");
                        repeat = value; seenRepeat = true;
                    }
                    break;
                default:
                    return Fail($"unknown argument '{args[i]}'.");
            }
        }
        return new BenchOptions(warmup, repeat, extended, compare, false, null, direct);
    }

    /// <summary>Runs the three cases and returns the JSON document. Throws <see cref="BenchFailedException"/> when a run fails.</summary>
    public static Task<JsonObject> RunAsync(int warmup, int repeat, string root, IProcessRunner processes, TextWriter log, CancellationToken token) =>
        RunAsync(warmup, repeat, false, root, processes, log, token);

    /// <summary>
    /// Runs the three default cases and, when <paramref name="extended"/> is true, the two extended cases after them.
    /// Throws <see cref="BenchFailedException"/> when a run fails.
    /// </summary>
    public static async Task<JsonObject> RunAsync(int warmup, int repeat, bool extended, string root, IProcessRunner processes, TextWriter log, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(warmup);
        ArgumentOutOfRangeException.ThrowIfLessThan(repeat, 1);
        root = Path.GetFullPath(root);

        var echoPlan = EchoPlan();
        var echoExecutor = new PlanExecutor(EchoRegistry());
        var selfCheckPlan = PlanCodec.Parse(Program.SelfCheckPlan);
        if (ProcessCapability.Preflight(selfCheckPlan, root) is { } rejected) throw new BenchFailedException("self-check", rejected);
        var selfCheckRegistry = new CapabilityRegistry();
        ProcessCapability.Register(selfCheckRegistry, processes, root);
        var selfCheckExecutor = new PlanExecutor(selfCheckRegistry);
        var rights = new EffectRights(root, false);

        var cases = new List<BenchCase>
        {
            await MeasureAsync("echo-10", EchoSteps, warmup, repeat, log, async () =>
            {
                var evidence = await echoExecutor.ExecuteAsync(echoPlan, null, rights, token);
                if (!evidence.Succeeded) throw new BenchFailedException("echo-10", $"{evidence.Status}: {evidence.Error}");
            }, token),
            await MeasureAsync("self-check", selfCheckPlan.Steps.Count(), warmup, repeat, log, async () =>
            {
                var evidence = await selfCheckExecutor.ExecuteAsync(selfCheckPlan, null, rights, token);
                if (!evidence.Succeeded) throw new BenchFailedException("self-check", $"{evidence.Status}: {evidence.Error}");
            }, token),
            await MeasureAsync("direct-echo-10", EchoSteps, warmup, repeat, log, async () =>
            {
                for (var i = 0; i < EchoSteps; i++) await DirectEchoAsync(Message(i), token);
            }, token),
        };

        if (extended)
        {
            // T-FIE-46: the worker session runs in this process over in-memory streams; no worker process is started.
            var workerToken = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            var workerRequests = WorkerRequests(workerToken);
            var workerServer = new WorkerServer(new WorkerConfiguration(true, workerToken), EchoRegistry());
            cases.Add(await MeasureAsync(WorkerProtocolCase, EchoSteps, warmup, repeat, log, async () =>
            {
                using var input = new MemoryStream(workerRequests, writable: false);
                using var output = new MemoryStream();
                await workerServer.RunAsync(input, output, token);
                await CheckWorkerResponsesAsync(output, token);
            }, token));

            // The store is filled once, untimed; a timed run is the 100 lookups only.
            var store = new MemorySkillStore();
            var fingerprints = new string[SkillStoreEntries];
            for (var i = 0; i < SkillStoreEntries; i++) fingerprints[i] = store.Add(SkillPlan(i)).Fingerprint;
            cases.Add(await MeasureAsync(SkillStoreCase, SkillStoreEntries, warmup, repeat, log, () =>
            {
                foreach (var fingerprint in fingerprints)
                    if (store.Find(fingerprint)?.Fingerprint != fingerprint)
                        throw new BenchFailedException(SkillStoreCase, $"skill '{fingerprint}' was not found.");
                return Task.CompletedTask;
            }, token));
        }

        return new JsonObject
        {
            ["commit"] = GitCommit.TryRead(root),
            ["sdk"] = await SdkVersionAsync(root, token),
            ["os"] = RuntimeInformation.OSDescription,
            ["arch"] = RuntimeInformation.OSArchitecture.ToString(),
            ["machine"] = Environment.MachineName,
            ["cases"] = new JsonArray(cases.Select(c => (JsonNode)new JsonObject
            {
                ["name"] = c.Name,
                ["result"] = PassedResult,
                ["steps"] = c.Steps,
                ["warmup"] = c.Warmup,
                ["repeat"] = c.Repeat,
                ["medianMs"] = c.MedianMs,
                ["p95Ms"] = c.P95Ms,
                ["samplesMs"] = new JsonArray(c.SamplesMs.Select(s => (JsonNode)s).ToArray()),
            }).ToArray()),
        };
    }

    /// <summary>
    /// T-FIE-57: the command lines of a plan's <c>Fieri.Process.Run</c> steps, in plan order: the step's
    /// <c>command</c> followed by its <c>argv</c>, or, when the step has no <c>command</c>, its <c>argv</c> alone
    /// (the first item is then the program). Any other step, or an empty command line, throws <see cref="BenchFailedException"/>.
    /// </summary>
    public static IReadOnlyList<BenchDirectCommand> DirectCommands(Plan plan)
    {
        var commands = new List<BenchDirectCommand>();
        foreach (var step in plan.Steps)
        {
            if (step.Capability != ProcessCapability.Name)
                throw new BenchFailedException(DirectCase, $"step '{step.Id}' is not a {ProcessCapability.Name} step.");
            var argv = new List<string>();
            if (step.Arguments.TryGetProperty("command", out var command))
            {
                if (command.ValueKind != JsonValueKind.String) throw new BenchFailedException(DirectCase, $"step '{step.Id}': command is not a string.");
                argv.Add(command.GetString()!);
            }
            if (!step.Arguments.TryGetProperty("argv", out var items) || items.ValueKind != JsonValueKind.Array)
                throw new BenchFailedException(DirectCase, $"step '{step.Id}' has no argv array.");
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) throw new BenchFailedException(DirectCase, $"step '{step.Id}': argv holds a non-string.");
                argv.Add(item.GetString()!);
            }
            if (argv.Count == 0 || argv[0].Length == 0) throw new BenchFailedException(DirectCase, $"step '{step.Id}' has an empty command line.");
            commands.Add(new BenchDirectCommand(step.Id, [.. argv]));
        }
        return commands;
    }

    /// <summary>
    /// T-FIE-57: runs the command lines of <paramref name="plan"/> (see <see cref="DirectCommands"/>) directly as OS
    /// processes in <paramref name="root"/>, one after the other, with no Fieri preflight, executor or evidence:
    /// <paramref name="warmup"/> times untimed, then <paramref name="repeat"/> times timed. Each process gets the same
    /// environment switches the Fieri process runner sets and its output is read and dropped; nothing goes through a
    /// shell. A command that does not start or exits nonzero throws <see cref="BenchFailedException"/>. The returned
    /// overhead object holds <c>commandCount</c>, <c>commands</c> (step, argv, exitCode of the last timed run), the direct
    /// timings, and, when <paramref name="throughFieriMedianMs"/> is given, <c>overheadMs</c> (that median minus the
    /// direct median) and <c>overheadRatio</c>; otherwise those three are null.
    /// The CLI calls this only with the built-in self-check plan; it never runs a plan from a file.
    /// </summary>
    /// <remarks>
    /// T-FIE-61: when the plan passes the <c>Fieri.Process.Run</c> preflight in <paramref name="root"/> (the CLI's
    /// self-check plan does), the timed runs are <paramref name="repeat"/> alternating pairs (see <see cref="RunPairsAsync"/>):
    /// one side runs the plan through the <see cref="PlanExecutor"/> with a <see cref="ProcessToolRunner"/>, the other runs
    /// the same commands directly; the legacy direct timings are then the direct side of those pairs, and the object gets
    /// <c>paired</c> (see <see cref="PairedJson"/>). A plan the preflight refuses cannot run through Fieri, so its commands
    /// are timed alone as before and <c>paired</c> is null.
    /// </remarks>
    public static Task<JsonObject> RunDirectAsync(Plan plan, double? throughFieriMedianMs, int warmup, int repeat, string root, TextWriter log, CancellationToken token)
    {
        root = Path.GetFullPath(root);
        var pairs = ProcessCapability.Preflight(plan, root) is null ? new SelfCheckPairRunner(plan, root, new ProcessToolRunner(log)) : null;
        return RunDirectAsync(plan, throughFieriMedianMs, warmup, repeat, root, pairs, log, token);
    }

    /// <summary>
    /// T-FIE-61: as <see cref="RunDirectAsync(Plan, double?, int, int, string, TextWriter, CancellationToken)"/>, with the pair
    /// runner given. With <paramref name="pairs"/> null the direct commands are timed alone and <c>paired</c> is null.
    /// Every T-FIE-57 key keeps its name and meaning; <c>paired</c> is the only key added.
    /// </summary>
    public static async Task<JsonObject> RunDirectAsync(Plan plan, double? throughFieriMedianMs, int warmup, int repeat, string root, IBenchPairRunner? pairs, TextWriter log, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(warmup);
        ArgumentOutOfRangeException.ThrowIfLessThan(repeat, 1);
        root = Path.GetFullPath(root);
        var commands = DirectCommands(plan);
        var exitCodes = new int[commands.Count];
        BenchCase timing;
        JsonObject? paired = null;
        if (pairs is null)
        {
            timing = await MeasureAsync(DirectCase, commands.Count, warmup, repeat, log, async () =>
            {
                exitCodes = (await RunDirectCommandsAsync(commands, root, token)).ExitCodes;
            }, token);
        }
        else
        {
            var run = await RunPairsAsync(pairs, warmup, repeat, log, token);
            exitCodes = run.LastDirect.ExitCodes;
            timing = new BenchCase(DirectCase, commands.Count, warmup, repeat, Median(run.DirectMs), Percentile(run.DirectMs, 95), run.DirectMs);
            paired = PairedJson(run, warmup);
        }
        double? overhead = throughFieriMedianMs is { } fieri ? Math.Round(fieri - timing.MedianMs, 3) : null;
        double? ratio = throughFieriMedianMs is { } f && timing.MedianMs > 0 ? Math.Round(f / timing.MedianMs, 3) : null;
        return new JsonObject
        {
            ["commandCount"] = commands.Count,
            ["commands"] = new JsonArray(commands.Select((c, i) => (JsonNode)new JsonObject
            {
                ["step"] = c.StepId,
                ["argv"] = new JsonArray(c.Argv.Select(a => (JsonNode)a!).ToArray()),
                ["exitCode"] = i < exitCodes.Length ? exitCodes[i] : null,
            }).ToArray()),
            ["warmup"] = timing.Warmup,
            ["repeat"] = timing.Repeat,
            ["directMedianMs"] = timing.MedianMs,
            ["directP95Ms"] = timing.P95Ms,
            ["directSamplesMs"] = new JsonArray(timing.SamplesMs.Select(s => (JsonNode)s).ToArray()),
            ["throughFieriMedianMs"] = throughFieriMedianMs,
            ["overheadMs"] = overhead,
            ["overheadRatio"] = ratio,
            ["paired"] = paired,
        };
    }

    public const string DirectCase = "self-check-direct";

    /// <summary>T-FIE-61: the stderr progress name of the paired measurement.</summary>
    public const string PairedCase = "self-check-paired";

    /// <summary>T-FIE-57: the built-in self-check plan (the one <c>fieri self-check</c> runs), parsed; <c>--direct</c> takes its commands from it.</summary>
    public static Plan SelfCheckPlan() => PlanCodec.Parse(Program.SelfCheckPlan);

    /// <summary>
    /// T-FIE-61: the order of the two sides in pair <paramref name="pairIndex"/> (0-based): Fieri first in even pairs,
    /// direct first in odd pairs, so four pairs run Fieri, direct, direct, Fieri, Fieri, direct, direct, Fieri. Each side
    /// goes first equally often, so a warm-cache or drift advantage of the second slot falls on both sides alike.
    /// </summary>
    public static BenchSide[] PairOrder(int pairIndex) =>
        pairIndex % 2 == 0 ? [BenchSide.Fieri, BenchSide.Direct] : [BenchSide.Direct, BenchSide.Fieri];

    /// <summary>
    /// T-FIE-61: runs <paramref name="warmup"/> untimed pairs and then <paramref name="pairs"/> timed pairs, each in the
    /// order of <see cref="PairOrder"/>, timing each side with a <see cref="Stopwatch"/>. The samples are kept by pair, so
    /// <c>FieriMs[i] - DirectMs[i]</c> is the difference of pair i. A side that fails throws, as a failing case does.
    /// </summary>
    public static async Task<BenchPairedRun> RunPairsAsync(IBenchPairRunner runner, int warmup, int pairs, TextWriter log, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentOutOfRangeException.ThrowIfNegative(warmup);
        ArgumentOutOfRangeException.ThrowIfLessThan(pairs, 1);
        await log.WriteLineAsync($"fieri bench: {PairedCase}: {warmup} warm-up pairs, {pairs} timed pairs, alternating order");
        var fieri = new double[pairs];
        var direct = new double[pairs];
        BenchDirectRun? lastDirect = null;
        for (var i = 0; i < warmup + pairs; i++)
        {
            foreach (var side in PairOrder(i))
            {
                token.ThrowIfCancellationRequested();
                var watch = Stopwatch.StartNew();
                if (side == BenchSide.Fieri) await runner.RunFieriAsync(token);
                else lastDirect = await runner.RunDirectAsync(token);
                var ms = Math.Round(watch.Elapsed.TotalMilliseconds, 3);
                if (i < warmup) continue;
                if (side == BenchSide.Fieri) fieri[i - warmup] = ms;
                else direct[i - warmup] = ms;
            }
        }
        return new BenchPairedRun(fieri, direct, lastDirect!);
    }

    /// <summary>
    /// T-FIE-61: the <c>overhead.paired</c> object: <c>pairs</c>, <c>warmup</c>, <c>order</c>, the per-pair
    /// <c>fieriSamplesMs</c>, <c>directSamplesMs</c> and <c>diffSamplesMs</c> (Fieri minus direct), <c>medians</c>
    /// (<c>fieriMs</c>, <c>directMs</c>, <c>diffMs</c>), <c>diffMin</c>, <c>diffMax</c>, <c>noiseMs</c>, the verdict rule
    /// (<c>minPairs</c>, <c>noiseFactor</c>), the <c>verdict</c> and <c>directTrx</c> (what the TRX of the last direct
    /// side held; null when the plan has no test step or the runner reads none).
    /// </summary>
    public static JsonObject PairedJson(BenchPairedRun run, int warmup)
    {
        var stats = PairStats.Compute(run.FieriMs, run.DirectMs);
        return new JsonObject
        {
            ["pairs"] = stats.Pairs,
            ["warmup"] = warmup,
            ["order"] = PairOrderDescription,
            ["fieriSamplesMs"] = new JsonArray(run.FieriMs.Select(s => (JsonNode)s).ToArray()),
            ["directSamplesMs"] = new JsonArray(run.DirectMs.Select(s => (JsonNode)s).ToArray()),
            ["diffSamplesMs"] = new JsonArray(stats.DiffsMs.Select(s => (JsonNode)s).ToArray()),
            ["medians"] = new JsonObject { ["fieriMs"] = stats.FieriMedianMs, ["directMs"] = stats.DirectMedianMs, ["diffMs"] = stats.DiffMedianMs },
            ["diffMin"] = stats.DiffMinMs,
            ["diffMax"] = stats.DiffMaxMs,
            ["noiseMs"] = stats.NoiseMs,
            ["minPairs"] = OverheadVerdict.MinPairs,
            ["noiseFactor"] = OverheadVerdict.NoiseFactor,
            ["verdict"] = OverheadVerdict.Classify(stats),
            ["directTrx"] = run.LastDirect.Trx?.StatusJson(),
        };
    }

    public const string PairOrderDescription = "fieri-direct on even pairs, direct-fieri on odd pairs";

    /// <summary>
    /// T-FIE-61: the direct side of one run: the commands, one after the other, as OS processes in <paramref name="root"/>,
    /// with no preflight, executor or evidence and no shell. A <c>dotnet test</c> command gets the same TRX logger and
    /// results directory the Fieri process runner adds (<see cref="TestResultsLayout.BuildArguments"/>), under
    /// <paramref name="outputFolder"/>, and that TRX is read with <see cref="TrxParser.ParseDirectory"/>. The first command
    /// that exits nonzero ends the run; the result then names it in <see cref="BenchDirectRun.Failure"/>. Nothing throws
    /// for a nonzero exit; a command that does not start throws <see cref="BenchFailedException"/>.
    /// </summary>
    public static async Task<BenchDirectRun> RunDirectSideAsync(IReadOnlyList<BenchDirectCommand> commands, string root, string outputFolder, CancellationToken token)
    {
        var exitCodes = new List<int>();
        var ranTests = false;
        string? failure = null;
        foreach (var command in commands)
        {
            string[] argv = command.Argv;
            if (IsDotnetTest(command))
            {
                ranTests = true;
                argv = [command.Argv[0], .. TestResultsLayout.BuildArguments(new ProcessInvocation(command.Argv[0], command.Argv[1..], root), outputFolder)];
            }
            var (exitCode, errorText) = await DirectCommandAsync(command, argv, root, token);
            exitCodes.Add(exitCode);
            if (exitCode != 0)
            {
                failure = $"step '{command.StepId}': {string.Join(' ', command.Argv)} exited {exitCode}: {errorText}";
                break;
            }
        }
        var trx = ranTests ? TrxParser.ParseDirectory(TestResultsLayout.ResultsDirectory(outputFolder), root) : null;
        return new BenchDirectRun([.. exitCodes], trx, failure);
    }

    // One timed direct run: a fresh output folder only when a test command needs one (as the Fieri runner does),
    // removed afterwards. A failing command stops the bench.
    static async Task<BenchDirectRun> RunDirectCommandsAsync(IReadOnlyList<BenchDirectCommand> commands, string root, CancellationToken token)
    {
        var outputFolder = commands.Any(IsDotnetTest) ? Directory.CreateTempSubdirectory("fieri-direct-").FullName : null;
        try
        {
            var run = await RunDirectSideAsync(commands, root, outputFolder ?? root, token);
            if (run.Failure is not null) throw new BenchFailedException(DirectCase, run.Failure);
            return run;
        }
        finally
        {
            if (outputFolder is not null) try { Directory.Delete(outputFolder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    static bool IsDotnetTest(BenchDirectCommand command) =>
        command.Argv.Length > 1 && command.Argv[1] == "test" &&
        Path.GetFileNameWithoutExtension(command.Argv[0]).Equals("dotnet", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// T-FIE-61: the pair runner <c>fieri bench --direct</c> uses: the Fieri side executes <paramref name="plan"/> through
    /// the <see cref="PlanExecutor"/> with <c>Fieri.Process.Run</c> on <paramref name="processes"/> (no evidence file is
    /// written), the direct side runs the plan's commands directly with a TRX logger on <c>dotnet test</c>.
    /// </summary>
    public sealed class SelfCheckPairRunner : IBenchPairRunner
    {
        readonly Plan plan;
        readonly string root;
        readonly PlanExecutor executor;
        readonly IReadOnlyList<BenchDirectCommand> commands;
        readonly EffectRights rights;

        public SelfCheckPairRunner(Plan plan, string root, IProcessRunner processes)
        {
            this.plan = plan;
            this.root = Path.GetFullPath(root);
            if (ProcessCapability.Preflight(plan, this.root) is { } rejected) throw new BenchFailedException(PairedCase, rejected);
            commands = DirectCommands(plan);
            var registry = new CapabilityRegistry();
            ProcessCapability.Register(registry, processes, this.root);
            executor = new PlanExecutor(registry);
            rights = new EffectRights(this.root, false);
        }

        public async Task RunFieriAsync(CancellationToken token)
        {
            var evidence = await executor.ExecuteAsync(plan, null, rights, token);
            if (!evidence.Succeeded) throw new BenchFailedException(PairedCase, $"Fieri side: {evidence.Status}: {evidence.Error}");
        }

        public Task<BenchDirectRun> RunDirectAsync(CancellationToken token) => RunDirectCommandsAsync(commands, root, token);
    }

    static async Task<(int ExitCode, string Error)> DirectCommandAsync(BenchDirectCommand command, string[] argv, string root, CancellationToken token)
    {
        var start = new ProcessStartInfo(argv[0])
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in argv.Skip(1)) start.ArgumentList.Add(argument);
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        Process? process;
        try { process = Process.Start(start); }
        catch (System.ComponentModel.Win32Exception ex) { throw new BenchFailedException(DirectCase, $"step '{command.StepId}': {argv[0]} did not start: {ex.Message}"); }
        using (process)
        {
            if (process is null) throw new BenchFailedException(DirectCase, $"step '{command.StepId}': {argv[0]} did not start.");
            var output = process.StandardOutput.ReadToEndAsync(token);
            var error = process.StandardError.ReadToEndAsync(token);
            try { await process.WaitForExitAsync(token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw;
            }
            await output;
            return (process.ExitCode, (await error).Trim());
        }
    }

    static async Task<BenchCase> MeasureAsync(string name, int steps, int warmup, int repeat, TextWriter log, Func<Task> body, CancellationToken token)
    {
        await log.WriteLineAsync($"fieri bench: {name}: {warmup} warm-up, {repeat} timed");
        for (var i = 0; i < warmup; i++) { token.ThrowIfCancellationRequested(); await body(); }
        var samples = new double[repeat];
        for (var i = 0; i < repeat; i++)
        {
            token.ThrowIfCancellationRequested();
            var watch = Stopwatch.StartNew();
            await body();
            samples[i] = Math.Round(watch.Elapsed.TotalMilliseconds, 3);
        }
        return new BenchCase(name, steps, warmup, repeat, Median(samples), Percentile(samples, 95), samples);
    }

    /// <summary>Median: the middle sample, or the mean of the two middle samples.</summary>
    public static double Median(IReadOnlyList<double> samples)
    {
        if (samples.Count == 0) throw new ArgumentException("No samples.", nameof(samples));
        var sorted = samples.Order().ToArray();
        var mid = sorted.Length / 2;
        return Math.Round(sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2, 3);
    }

    /// <summary>Nearest-rank percentile: the smallest sample with at least p% of samples at or below it.</summary>
    public static double Percentile(IReadOnlyList<double> samples, int p)
    {
        if (samples.Count == 0) throw new ArgumentException("No samples.", nameof(samples));
        var sorted = samples.Order().ToArray();
        var rank = (int)Math.Ceiling(p / 100.0 * sorted.Length);
        return sorted[Math.Clamp(rank, 1, sorted.Length) - 1];
    }

    static string Message(int i) => $"bench message {i + 1}";

    // Ten framed echo requests, one after another, as a client would write them to the worker's stdin.
    static byte[] WorkerRequests(string workerToken)
    {
        using var buffer = new MemoryStream();
        for (var i = 0; i < EchoSteps; i++)
        {
            var request = new JsonObject
            {
                ["token"] = workerToken,
                ["id"] = i + 1,
                ["capability"] = "echo",
                ["arguments"] = new JsonObject { ["message"] = Message(i) },
            };
            WorkerProtocol.WriteFrameAsync(buffer, System.Text.Encoding.UTF8.GetBytes(request.ToJsonString())).AsTask().GetAwaiter().GetResult();
        }
        return buffer.ToArray();
    }

    // Every request must have come back as a result echoing its message, in order.
    static async Task CheckWorkerResponsesAsync(MemoryStream output, CancellationToken token)
    {
        output.Position = 0;
        for (var i = 0; i < EchoSteps; i++)
        {
            var frame = await WorkerProtocol.ReadFrameAsync(output, WorkerProtocol.DefaultMaxMessageBytes, token);
            if (!frame.IsMessage) throw new BenchFailedException(WorkerProtocolCase, $"response {i + 1}: {frame.Status} {frame.Error}");
            var response = JsonNode.Parse(frame.Payload);
            if (response?["id"]?.GetValue<int>() != i + 1 || response["result"]?["message"]?.GetValue<string>() != Message(i))
                throw new BenchFailedException(WorkerProtocolCase, $"response {i + 1} is not the echoed message: {response?.ToJsonString()}");
        }
        if ((await WorkerProtocol.ReadFrameAsync(output, WorkerProtocol.DefaultMaxMessageBytes, token)).Status != WorkerFrameStatus.EndOfStream)
            throw new BenchFailedException(WorkerProtocolCase, "the worker wrote more responses than requests.");
    }

    // A distinct one-step echo plan per index, so each has its own fingerprint.
    static string SkillPlan(int i) =>
        new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject { ["id"] = "echo", ["capability"] = "echo", ["arguments"] = new JsonObject { ["message"] = $"skill {i + 1}" } }),
        }.ToJsonString();

    static Plan EchoPlan()
    {
        var steps = new JsonArray();
        for (var i = 0; i < EchoSteps; i++)
            steps.Add(new JsonObject { ["id"] = $"echo-{i + 1}", ["capability"] = "echo", ["arguments"] = new JsonObject { ["message"] = Message(i) } });
        return PlanCodec.Parse(new JsonObject { ["steps"] = steps }.ToJsonString());
    }

    // The same echo capability `fieri run` registers.
    static CapabilityRegistry EchoRegistry()
    {
        var registry = new CapabilityRegistry();
        registry.Register("echo", Program.EchoSchema, Program.EchoSchema, CapabilityEffect.None, (value, _) => ValueTask.FromResult(value.Clone()));
        return registry;
    }

    // A fixed command with a fixed argument; not routed through Fieri.Process.Run (whose allow-list is dotnet only).
    static async Task DirectEchoAsync(string message, CancellationToken token)
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "echo", message } }
            : new ProcessStartInfo("echo") { ArgumentList = { message } };
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        using var process = Process.Start(start) ?? throw new BenchFailedException("direct-echo-10", "echo did not start.");
        var output = process.StandardOutput.ReadToEndAsync(token);
        var error = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        if ((await output).Trim() != message || process.ExitCode != 0)
            throw new BenchFailedException("direct-echo-10", $"echo exited {process.ExitCode}: {(await error).Trim()}");
    }

    // `dotnet --version` in the repository root (honours global.json); null when it cannot be read.
    static async Task<string?> SdkVersionAsync(string root, CancellationToken token)
    {
        try
        {
            var start = new ProcessStartInfo("dotnet") { ArgumentList = { "--version" }, WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            start.Environment["DOTNET_NOLOGO"] = "1";
            using var process = Process.Start(start);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync(token);
            _ = process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            var version = (await output).Trim();
            return process.ExitCode == 0 && version.Length > 0 ? version : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { return null; }
    }

    /// <summary>Walks up from <paramref name="start"/> to the folder holding Fieri.slnx; falls back to <paramref name="start"/>.</summary>
    public static string FindRoot(string start)
    {
        for (var dir = new DirectoryInfo(Path.GetFullPath(start)); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        return Path.GetFullPath(start);
    }
}

/// <summary>T-FIE-46: the parsed bench options. <see cref="Compare"/> is the baseline path, or null.</summary>
public sealed record BenchOptions(int Warmup, int Repeat, bool Extended, string? Compare, bool Help, string? Error, bool Direct = false);

/// <summary>T-FIE-57: one command line <c>fieri bench --direct</c> runs directly: the plan step it came from and its full argv.</summary>
public sealed record BenchDirectCommand(string StepId, string[] Argv);

/// <summary>T-FIE-61: one side of a <c>bench --direct</c> pair.</summary>
public enum BenchSide { Fieri, Direct }

/// <summary>T-FIE-61: runs one side of a pair once; <see cref="Bench.RunPairsAsync"/> decides the order and does the timing.</summary>
public interface IBenchPairRunner
{
    /// <summary>The plan through Fieri. Throws when the run fails.</summary>
    Task RunFieriAsync(CancellationToken token);

    /// <summary>The same commands directly. Throws when the run fails.</summary>
    Task<BenchDirectRun> RunDirectAsync(CancellationToken token);
}

/// <summary>T-FIE-61: one direct run: the exit code of each command started, the TRX it wrote (null without a test command) and the failure, if any.</summary>
public sealed record BenchDirectRun(int[] ExitCodes, TrxReport? Trx, string? Failure);

/// <summary>T-FIE-61: the timed samples of the pairs, by pair index, and the last direct run.</summary>
public sealed record BenchPairedRun(double[] FieriMs, double[] DirectMs, BenchDirectRun LastDirect);

/// <summary>
/// T-FIE-61: paired statistics, pure. Pair i's difference is <c>fieri[i] - direct[i]</c> (positive: Fieri was slower in that
/// pair). The medians are <see cref="Bench.Median"/> of each side and of the differences; <see cref="NoiseMs"/> is the median
/// absolute deviation (MAD) of the differences from their median, the pair-to-pair spread.
/// </summary>
public sealed record PairStats(int Pairs, double FieriMedianMs, double DirectMedianMs, double DiffMedianMs, double DiffMinMs, double DiffMaxMs, double NoiseMs, double[] DiffsMs)
{
    public static PairStats Compute(IReadOnlyList<double> fieriMs, IReadOnlyList<double> directMs)
    {
        ArgumentNullException.ThrowIfNull(fieriMs);
        ArgumentNullException.ThrowIfNull(directMs);
        if (fieriMs.Count != directMs.Count) throw new ArgumentException("Both sides need one sample per pair.", nameof(directMs));
        if (fieriMs.Count == 0) throw new ArgumentException("No pairs.", nameof(fieriMs));
        var diffs = fieriMs.Select((f, i) => Math.Round(f - directMs[i], 3)).ToArray();
        return new PairStats(diffs.Length, Bench.Median(fieriMs), Bench.Median(directMs), Bench.Median(diffs), diffs.Min(), diffs.Max(), Mad(diffs), diffs);
    }

    /// <summary>Median absolute deviation: the median of |x - median(x)|.</summary>
    public static double Mad(IReadOnlyList<double> samples)
    {
        var median = Bench.Median(samples);
        return Bench.Median(samples.Select(s => Math.Abs(s - median)).ToArray());
    }
}

/// <summary>
/// T-FIE-61: the verdict on paired differences. Fewer than <see cref="MinPairs"/> pairs: <c>too-few-samples</c>. Otherwise,
/// when |median difference| is at most <see cref="NoiseFactor"/> × noiseMs (the MAD): <c>within-noise</c>; above it,
/// <c>overhead</c> when the median difference is positive (Fieri slower) and <c>faster</c> when it is negative.
/// </summary>
public static class OverheadVerdict
{
    public const string TooFewSamples = "too-few-samples";
    public const string WithinNoise = "within-noise";
    public const string Overhead = "overhead";
    public const string Faster = "faster";
    public static readonly string[] All = [TooFewSamples, WithinNoise, Overhead, Faster];
    public const int MinPairs = 3;
    public const double NoiseFactor = 2;

    /// <summary>The verdict on per-pair differences (Fieri minus direct, in ms).</summary>
    public static string Classify(IReadOnlyList<double> diffsMs)
    {
        ArgumentNullException.ThrowIfNull(diffsMs);
        return diffsMs.Count < MinPairs ? TooFewSamples : Classify(diffsMs.Count, Bench.Median(diffsMs), PairStats.Mad(diffsMs));
    }

    public static string Classify(PairStats stats) => Classify(stats.Pairs, stats.DiffMedianMs, stats.NoiseMs);

    static string Classify(int pairs, double diffMedianMs, double noiseMs) =>
        pairs < MinPairs ? TooFewSamples
        : Math.Abs(diffMedianMs) <= NoiseFactor * noiseMs ? WithinNoise
        : diffMedianMs > 0 ? Overhead : Faster;
}

/// <summary>T-FIE-46: a baseline that cannot be used (missing, unreadable, or not a bench JSON).</summary>
public sealed class BenchBaselineException(string message) : Exception(message);

/// <summary>
/// T-FIE-46: <c>fieri bench --compare baseline.json</c>. The baseline is a saved <c>fieri bench</c> JSON. Its
/// environment fingerprint is the four fields <c>sdk</c>, <c>os</c>, <c>arch</c> and <c>machine</c> (the commit is
/// not part of it: comparing commits is the point). Per case, only <c>name</c> and <c>medianMs</c> are read.
/// The verdict is <c>same-environment</c> when all four environment fields match exactly, and only then are
/// regressions judged; otherwise it is <c>different-environment</c>, no case is called a regression and the exit code is 0.
/// The <c>outcome</c> is <c>no-regression</c>, <c>regression</c> (exit code 3) or <c>not-judged</c>.
/// </summary>
public static class BenchCompare
{
    public const string SameEnvironment = "same-environment";
    public const string DifferentEnvironment = "different-environment";
    public const string NoRegression = "no-regression";
    public const string Regression = "regression";
    public const string NotJudged = "not-judged";

    /// <summary>Reads and checks a baseline file. Throws <see cref="BenchBaselineException"/> when it cannot be used.</summary>
    public static JsonObject Load(string path)
    {
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new BenchBaselineException($"cannot read baseline '{path}': {ex.Message}");
        }
        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch (JsonException ex) { throw new BenchBaselineException($"baseline '{path}' is not valid JSON: {ex.Message}"); }
        if (node is not JsonObject baseline) throw new BenchBaselineException($"baseline '{path}' is not a JSON object.");
        foreach (var key in Bench.EnvironmentKeys)
        {
            if (!baseline.ContainsKey(key)) throw new BenchBaselineException($"baseline '{path}' has no '{key}'.");
            if (baseline[key] is { } value && value.GetValueKind() != JsonValueKind.String)
                throw new BenchBaselineException($"baseline '{path}': '{key}' must be a string or null.");
        }
        if (baseline["cases"] is not JsonArray cases) throw new BenchBaselineException($"baseline '{path}' has no 'cases' array.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in cases)
        {
            if (item is not JsonObject c || c["name"] is not JsonValue nameValue || !nameValue.TryGetValue<string>(out var name) || name.Length == 0)
                throw new BenchBaselineException($"baseline '{path}': every case needs a non-empty string 'name'.");
            if (!names.Add(name)) throw new BenchBaselineException($"baseline '{path}': case '{name}' appears twice.");
            if (c["medianMs"] is not JsonValue median || !median.TryGetValue<double>(out var ms) || !double.IsFinite(ms) || ms < 0)
                throw new BenchBaselineException($"baseline '{path}': case '{name}' needs a finite, non-negative number 'medianMs'.");
        }
        return baseline;
    }

    /// <summary>Compares a current bench report with a baseline and returns the <c>comparison</c> object.</summary>
    public static JsonObject Compare(JsonObject current, JsonObject baseline, string baselinePath)
    {
        var differences = new JsonArray();
        foreach (var key in Bench.EnvironmentKeys)
        {
            var was = baseline[key]?.GetValue<string>();
            var now = current[key]?.GetValue<string>();
            if (!string.Equals(was, now, StringComparison.Ordinal))
                differences.Add(new JsonObject { ["field"] = key, ["baseline"] = was, ["current"] = now });
        }
        var sameEnvironment = differences.Count == 0;

        var baselineMedians = ((JsonArray)baseline["cases"]!).ToDictionary(
            c => c!["name"]!.GetValue<string>(), c => c!["medianMs"]!.GetValue<double>(), StringComparer.Ordinal);
        var currentNames = new HashSet<string>(StringComparer.Ordinal);
        var rows = new JsonArray();
        var regressions = new JsonArray();
        foreach (var c in (JsonArray)current["cases"]!)
        {
            var name = c!["name"]!.GetValue<string>();
            currentNames.Add(name);
            var now = c["medianMs"]!.GetValue<double>();
            if (!baselineMedians.TryGetValue(name, out var was))
            {
                rows.Add(new JsonObject { ["name"] = name, ["status"] = "not-in-baseline", ["baselineMedianMs"] = null, ["currentMedianMs"] = now });
                continue;
            }
            string status;
            if (!sameEnvironment) status = NotJudged;
            else if (IsRegression(was, now)) { status = "regression"; regressions.Add(name); }
            else status = "ok";
            rows.Add(new JsonObject { ["name"] = name, ["status"] = status, ["baselineMedianMs"] = was, ["currentMedianMs"] = now });
        }
        foreach (var (name, was) in baselineMedians)
            if (!currentNames.Contains(name))
                rows.Add(new JsonObject { ["name"] = name, ["status"] = "not-run", ["baselineMedianMs"] = was, ["currentMedianMs"] = null });

        return new JsonObject
        {
            ["baseline"] = baselinePath,
            ["baselineCommit"] = baseline["commit"]?.DeepClone(),
            ["sameEnvironment"] = sameEnvironment,
            ["environmentDifferences"] = differences,
            ["regressionRatio"] = Bench.RegressionRatio,
            ["regressionFloorMs"] = Bench.RegressionFloorMs,
            ["verdict"] = sameEnvironment ? SameEnvironment : DifferentEnvironment,
            ["outcome"] = !sameEnvironment ? NotJudged : regressions.Count > 0 ? Regression : NoRegression,
            ["regressions"] = regressions,
            ["cases"] = rows,
        };
    }

    /// <summary>True when <paramref name="currentMs"/> is above ratio × baseline and more than the floor above it.</summary>
    public static bool IsRegression(double baselineMs, double currentMs) =>
        currentMs > baselineMs * Bench.RegressionRatio && currentMs - baselineMs > Bench.RegressionFloorMs;

    /// <summary>The exit code of <c>fieri bench --compare</c>: 3 when a case regressed in the same environment, else 0.</summary>
    public static int ExitCode(JsonObject comparison) =>
        comparison["outcome"]!.GetValue<string>() == Regression ? Bench.RegressionExitCode : 0;

    /// <summary>A one-line summary of a comparison for stderr.</summary>
    public static string Summary(JsonObject comparison)
    {
        var outcome = comparison["outcome"]!.GetValue<string>();
        return outcome switch
        {
            Regression => $"fieri bench: same environment, regression against {comparison["baseline"]}: " +
                          string.Join(", ", ((JsonArray)comparison["regressions"]!).Select(n => n!.GetValue<string>())),
            NotJudged => $"fieri bench: different environment from {comparison["baseline"]} (" +
                                  string.Join(", ", ((JsonArray)comparison["environmentDifferences"]!).Select(d => d!["field"]!.GetValue<string>())) +
                                  "); no regression is judged",
            _ => $"fieri bench: same environment as {comparison["baseline"]}, no regression",
        };
    }
}

public sealed class BenchFailedException(string benchCase, string error) : Exception($"bench case '{benchCase}' failed: {error}")
{
    public string Case { get; } = benchCase;
}
