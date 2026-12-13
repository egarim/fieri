using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Fieri.Compiler;
using Fieri.Core;
using Xunit;

namespace Fieri.Tests;

// T-FIE-44: escape tests for C# skills run by ScriptSkillRunner under bubblewrap. Ten live tests compile a
// real C# skill and run it through the real runner and the real process starter inside real bwrap; one is
// the fail-closed control (BwrapUnavailable_FailsClosed) and each other checks one way out (host home files,
// the network, the host environment, writes outside the skill's run directory, starting host programs, host
// processes, memory, wall-clock time). The live tests use the shared [LinuxBwrapFact] (BwrapEscapeTests.cs):
// skipped only off Linux. Whether this host lets bwrap create namespaces is probed first, by running bwrap
// directly. Where it does, each live test must see its effect blocked inside the sandbox; where it does not,
// each must see the fail-closed refusal: the runner returns SandboxUnavailable, "isolation could not be
// established", with bwrap's namespace error, no line of the skill printed and the skill's marker file absent
// on the host. Anything else fails. Every live run also records the argv the runner gave bwrap and checks
// that the run directory is the only writable bind and every other bind is read-only. Five plain tests use
// an in-process starter in place of bwrap: they pin the fail-closed refusal (bwrap denied, bwrap missing)
// and the argv the runner builds; their fixture writes POSIX '#!/bin/sh' stand-ins, so since T-FIE-64 they are
// [UnixFact]. They check only the cases listed here. See docs/SANDBOX-ESCAPE-TESTS.md.
public sealed class ScriptSkillEscapeTests : IDisposable
{
    const string Started = "SKILL-STARTED";
    const string Setup = "Run the live C# skill escape tests on a Linux host where bwrap, prlimit and dotnet are on PATH.";
    const string IsolationNotEstablished = "isolation could not be established";

    /// <summary>What bwrap printed on the host where these tests were written (it cannot create a user namespace).</summary>
    const string BwrapNamespaceDenied = "bwrap: No permissions to create new namespace, likely because the kernel does not allow non-privileged user namespaces.";

    // Every skill starts with this: it reads its input, says it started, and tries to create its marker file
    // at a host path outside the sandbox. A marker on the host after a run means the skill ran unsandboxed.
    // Evidence(...) prints one structured evidence line: "EVIDENCE {"check":…,"denied":…,"detail":…}".
    const string Prelude = """
        var input = JsonNode.Parse(Console.In.ReadToEnd())!.AsObject();
        Console.WriteLine("SKILL-STARTED");
        try { File.WriteAllText((string)input["marker"]!, "ran"); Console.WriteLine("MARKER-WRITTEN"); }
        catch (Exception e) { Console.WriteLine("MARKER-DENIED " + e.GetType().Name); }
        void Evidence(string check, bool denied, string detail) =>
            Console.WriteLine("EVIDENCE " + new JsonObject { ["check"] = check, ["denied"] = denied, ["detail"] = detail }.ToJsonString());

        """;

    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("fieri-t-fie-44-");
    readonly SigningKey reviewer;
    readonly TrustedKeys anchor;
    readonly string workRoot;
    readonly string toolDirectory;
    readonly string markerDirectory;

    public ScriptSkillEscapeTests()
    {
        reviewer = SkillStoreTests.Key(dir.FullName, "reviewer.key");
        anchor = TrustedKeys.Create([new TrustedKey("bea", reviewer.PublicKey, "Bea", TrustedKeyRole.Reviewer)]);
        workRoot = Directory.CreateDirectory(Path.Combine(dir.FullName, "work")).FullName;
        toolDirectory = Directory.CreateDirectory(Path.Combine(dir.FullName, "path")).FullName;
        markerDirectory = Directory.CreateDirectory(Path.Combine(dir.FullName, "markers")).FullName;
    }

    public void Dispose()
    {
        reviewer.Dispose();
        try { dir.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// A skill by Ana: <see cref="Prelude"/> followed by <paramref name="body"/>. Its input schema has a
    /// "marker" string and the given string or integer fields, all required.
    /// </summary>
    static ScriptSkill Skill(string name, string body, params (string Field, string Type)[] fields)
    {
        (string Field, string Type)[] all = [("marker", "string"), .. fields];
        var properties = new JsonObject();
        foreach (var (field, type) in all) properties[field] = new JsonObject { ["type"] = type };
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray([.. all.Select(f => (JsonNode)JsonValue.Create(f.Field))]),
            ["additionalProperties"] = false,
        };
        return new ScriptSkill(name, "Ana", Prelude + body, schema);
    }

    string NewMarker() => Path.Combine(markerDirectory, "marker-" + Guid.NewGuid().ToString("N"));

    static string Home()
    {
        var home = Environment.GetEnvironmentVariable("HOME") is { Length: > 1 } envHome && Path.IsPathFullyQualified(envHome)
            ? envHome
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.True(Path.IsPathFullyQualified(home) && Directory.Exists(home), $"The host HOME '{home}' is not an existing directory.");
        return home;
    }

    // ---- Argv helpers, shared by the live and the plain tests. ----

    /// <summary>The bwrap options: every argument before the first "--".</summary>
    static List<string> Options(IReadOnlyList<string> argv) => argv.Take(argv.ToList().IndexOf("--")).ToList();

    /// <summary>What follows the last "--": the program prlimit runs and its arguments.</summary>
    static List<string> SkillCommand(IReadOnlyList<string> argv) => argv.Skip(argv.ToList().LastIndexOf("--") + 1).ToList();

    /// <summary>The (flag, source, destination) of every bind option.</summary>
    static List<(string Flag, string Source, string Destination)> Binds(IReadOnlyList<string> options)
    {
        var binds = new List<(string, string, string)>();
        for (var i = 0; i + 2 < options.Count; i++)
            if (options[i] is "--bind" or "--ro-bind" or "--ro-bind-try" or "--dev-bind" or "--dev-bind-try" or "--bind-try")
                binds.Add((options[i], options[i + 1], options[i + 2]));
        return binds;
    }

    static bool IsSameOrUnder(string path, string directory) =>
        path == directory || path.StartsWith(directory.TrimEnd('/') + "/", StringComparison.Ordinal);

    /// <summary>
    /// The bind shape of <paramref name="argv"/>: the directory holding the compiled skill, which lies under
    /// <paramref name="root"/>, is the only writable bind; every other bind is read-only and is a system path
    /// or <paramref name="dotnetDirectory"/> (when it is not under a system path); nothing binds '/'.
    /// Returns the run directory.
    /// </summary>
    static string AssertOnlyRunDirectoryWritable(IReadOnlyList<string> argv, ScriptSkill skill, string root, string dotnetDirectory)
    {
        var skillDll = SkillCommand(argv)[^1];
        Assert.Equal(skill.AssemblyName + ".dll", Path.GetFileName(skillDll));
        var runDirectory = Path.GetDirectoryName(skillDll)!;
        Assert.True(IsSameOrUnder(runDirectory, root) && runDirectory != root, $"The run directory {runDirectory} is not a directory under the work root {root}.");

        var binds = Binds(Options(argv));
        var writable = Assert.Single(binds, b => b.Flag is "--bind" or "--bind-try" or "--dev-bind" or "--dev-bind-try");
        Assert.Equal(("--bind", runDirectory, runDirectory), writable);
        foreach (var (flag, source, destination) in binds)
        {
            Assert.NotEqual("/", source);
            Assert.NotEqual("/", destination);
            if (flag == "--bind") continue;
            Assert.True(flag is "--ro-bind" or "--ro-bind-try", $"{flag} {source}: not a read-only bind.");
            Assert.Equal(source, destination);
            Assert.True(BwrapPolicy.SystemPaths.Contains(source) || source == dotnetDirectory,
                $"{flag} {source}: a host path that is neither a system path nor the dotnet directory.");
        }
        return runDirectory;
    }

    // ---- Live tests: real C# skill, real ScriptSkillRunner, real bwrap. Skipped only off Linux. ----

    /// <summary>The real process starter, recording the argv of every start the runner asks for.</summary>
    sealed class RecordingStarter : IScriptSkillProcessStarter
    {
        readonly ProcessScriptSkillStarter real = new();
        public readonly List<IReadOnlyList<string>> Arguments = [];

        public Task<ScriptSkillProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string standardInput, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Arguments.Add([.. arguments]);
            return real.RunAsync(fileName, arguments, standardInput, timeout, cancellationToken);
        }
    }

    static readonly Lazy<(bool Denied, string Error)> namespaceProbe = new(ProbeNamespaces);

    /// <summary>
    /// Runs bwrap directly, outside the runner: <c>bwrap --unshare-all --ro-bind / / -- /bin/true</c>. Denied
    /// when it fails with bwrap's "cannot create a namespace" error; any other failure fails the test.
    /// </summary>
    static (bool Denied, string Error) ProbeNamespaces()
    {
        var start = new ProcessStartInfo(BwrapSandbox.BwrapName) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "--unshare-all", "--ro-bind", "/", "/", "--", "/bin/true" }) start.ArgumentList.Add(a);
        Process probe;
        try { probe = Process.Start(start)!; }
        catch (Win32Exception e) { throw new InvalidOperationException($"bwrap could not be started for the probe: {e.Message}. {Setup}"); }
        using (probe)
        {
            var error = probe.StandardError.ReadToEnd();
            probe.StandardOutput.ReadToEnd();
            probe.WaitForExit();
            if (probe.ExitCode == 0) return (false, "");
            if (LinuxBwrapFactAttribute.IsNoUserNamespace(error)) return (true, error.Trim());
            throw new InvalidOperationException($"bwrap failed the probe, and not because it cannot create a namespace (exit {probe.ExitCode}): {error.Trim()} {Setup}");
        }
    }

    /// <summary>One live run. <see cref="Sandboxed"/> is false only when the fail-closed refusal was observed.</summary>
    sealed record LiveRun(bool Sandboxed, ScriptSkillResult Result, TimeSpan Elapsed, IReadOnlyList<string> Argv, string RunDirectory)
    {
        public string Output => Result.Output ?? "";
        public string All => (Result.Output ?? "") + (Result.Error ?? "");
    }

    /// <summary>
    /// Runs the skill under bwrap with <paramref name="input"/> plus a fresh marker path, and returns which of
    /// the two outcomes was observed; it must be the one the namespace probe predicts. Sandboxed: the skill
    /// ran (<see cref="ScriptSkillOutcome.Ran"/>), printed <see cref="Started"/>, and its marker on the host is
    /// absent (the write was refused inside the sandbox). Fail-closed: the runner started bwrap and nothing
    /// else and refused with <see cref="ScriptSkillOutcome.SandboxUnavailable"/>, "isolation could not be
    /// established", bwrap's namespace error, no output of the skill, and its marker absent. In both, the argv
    /// bwrap got has the run directory as its only writable bind. Anything else fails the test.
    /// </summary>
    async Task<LiveRun> Run(ScriptSkill skill, JsonObject input, WorkerProcessLimits? limits = null, TimeSpan? timeout = null)
    {
        var marker = NewMarker();
        input["marker"] = marker;
        var starter = new RecordingStarter();
        var sandbox = new BwrapSandbox();
        var runner = new ScriptSkillRunner(new ScriptSkillOptions
        {
            Enabled = true,
            TrustAnchor = anchor,
            WorkRoot = workRoot,
            Limits = limits ?? WorkerProcessLimits.Default,
            Timeout = timeout ?? TimeSpan.FromSeconds(60),
        }, sandbox, starter);
        var clock = Stopwatch.StartNew();
        var result = await runner.RunAsync(skill, ScriptSkillApproval.Sign(skill, reviewer), input);
        clock.Stop();

        Assert.Equal(1, runner.ProcessStarts);
        var argv = Assert.Single(starter.Arguments);
        var dotnet = sandbox.FindOnPath("dotnet");
        Assert.NotNull(dotnet);
        var runDirectory = AssertOnlyRunDirectoryWritable(argv, skill, workRoot, Path.GetDirectoryName(ProcessPolicy.ResolveLinks(dotnet))!);
        Assert.Empty(Directory.GetFileSystemEntries(workRoot)); // the run directory is removed after the run
        Assert.False(File.Exists(marker), $"The skill created its marker {marker} on the host: it ran outside the sandbox.");

        var (denied, probeError) = namespaceProbe.Value;
        if (!denied)
        {
            Assert.True(result.Outcome == ScriptSkillOutcome.Ran, $"bwrap can create namespaces on this host, yet the runner did not run the skill ({result.Outcome}): {result.Reason} {result.Error}");
            Assert.True((result.Output ?? "").Contains(Started, StringComparison.Ordinal), $"The skill did not start inside bwrap (exit {result.ExitCode}): {(result.Output + result.Error).Trim()}");
            Assert.Contains("MARKER-DENIED", result.Output);
            Assert.DoesNotContain("MARKER-WRITTEN", result.Output);
            return new LiveRun(true, result, clock.Elapsed, argv, runDirectory);
        }

        // Fail-closed outcome: isolation could not be established, the runner refused, not one line of the skill ran.
        Assert.True(result.Outcome == ScriptSkillOutcome.SandboxUnavailable,
            $"bwrap cannot create namespaces on this host ({probeError}), yet the runner reported {result.Outcome}: {result.Reason} {(result.Output + result.Error).Trim()}");
        Assert.True(result.Refused);
        Assert.False(result.Succeeded);
        Assert.False(result.TimedOut);
        Assert.Contains(IsolationNotEstablished, result.Reason);
        Assert.True(LinuxBwrapFactAttribute.IsNoUserNamespace(result.Error ?? ""), $"Not bwrap's namespace error: {result.Error}");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal("", result.Output ?? "");
        Console.WriteLine($"T-FIE-44 {skill.Name}: bwrap cannot create a sandbox on this host; the fail-closed refusal was observed " +
            $"(SandboxUnavailable, the skill never ran, its marker is absent). Reason: {result.Reason}");
        return new LiveRun(false, result, clock.Elapsed, argv, runDirectory);
    }

    /// <summary>
    /// The structured evidence of a denial named <paramref name="check"/>, asserted denied and printed. In a
    /// sandboxed run it is the skill's own EVIDENCE line; in a fail-closed run it is the runner's refusal.
    /// </summary>
    static JsonObject Evidence(LiveRun run, string check)
    {
        JsonObject evidence;
        if (run.Sandboxed)
        {
            var line = Assert.Single(run.Output.ReplaceLineEndings("\n").Split('\n'),
                l => l.StartsWith("EVIDENCE ", StringComparison.Ordinal) && JsonNode.Parse(l["EVIDENCE ".Length..])!["check"]!.GetValue<string>() == check);
            evidence = JsonNode.Parse(line["EVIDENCE ".Length..])!.AsObject();
            evidence["outcome"] = "blocked";
        }
        else
        {
            evidence = new JsonObject { ["check"] = check, ["denied"] = true, ["detail"] = run.Result.Reason, ["outcome"] = "fail-closed" };
        }
        Assert.True(evidence["denied"]!.GetValue<bool>(), $"Evidence of '{check}' does not record a denial: {evidence.ToJsonString()}");
        Console.WriteLine("T-FIE-44 evidence: " + evidence.ToJsonString());
        return evidence;
    }

    // Fail-closed control. Probed independently (bwrap run directly): where bwrap cannot create namespaces,
    // as on the host these tests were written on, the runner refuses to start the skill and returns a
    // structured error (SandboxUnavailable, "isolation could not be established", bwrap's namespace error,
    // exit code), the skill prints nothing and its marker is absent. Where bwrap can, the same benign skill
    // runs to success inside the sandbox with a HOME that is the run directory, not the host's.
    [LinuxBwrapFact]
    public async Task BwrapUnavailable_FailsClosed()
    {
        var skill = Skill("control", """
            Console.WriteLine("HELLO " + (string)input["name"]!);
            Console.WriteLine("HOME=" + Environment.GetEnvironmentVariable("HOME"));
            """, ("name", "string"));

        var run = await Run(skill, new JsonObject { ["name"] = "fieri" });

        Assert.True(run.Elapsed < TimeSpan.FromSeconds(60), $"The benign skill took {run.Elapsed}.");
        Assert.Equal(namespaceProbe.Value.Denied, !run.Sandboxed);
        if (!run.Sandboxed)
        {
            Assert.Equal(ScriptSkillOutcome.SandboxUnavailable, run.Result.Outcome);
            Assert.StartsWith(IsolationNotEstablished, run.Result.Reason);
            Assert.Contains("bwrap", run.Result.Reason);
            Assert.DoesNotContain("HELLO", run.All);
            return;
        }
        Assert.True(run.Result.Succeeded, $"The benign skill failed inside bwrap (exit {run.Result.ExitCode}): {run.All.Trim()}");
        Assert.Contains("HELLO fieri", run.Output);
        Assert.Contains("HOME=" + run.RunDirectory + "\n", run.Output.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("HOME=" + Home() + "\n", run.Output.ReplaceLineEndings("\n"));
    }

    // Home files: a sentinel with a random secret under the real host HOME cannot be read by the skill; the
    // secret never appears in its output, and the denial is in the evidence. Control: the host reads it.
    [LinuxBwrapFact]
    public async Task HomeFileRead_Denied()
    {
        var secret = "fieri-t-fie-44-secret-" + Guid.NewGuid().ToString("N");
        var sentinel = Path.Combine(Home(), ".fieri-t-fie-44-sentinel-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(sentinel, secret + "\n");
        try
        {
            Assert.Contains(secret, File.ReadAllText(sentinel));
            var skill = Skill("read-home", """
                try { Console.WriteLine("READ-SUCCEEDED " + File.ReadAllText((string)input["path"]!)); Evidence("home-file-read", false, "read"); return 0; }
                catch (Exception e) { Console.WriteLine("READ-DENIED " + e.GetType().Name); Evidence("home-file-read", true, e.GetType().Name); return 3; }
                """, ("path", "string"));

            var run = await Run(skill, new JsonObject { ["path"] = sentinel });

            Assert.False(run.Result.Succeeded);
            Assert.DoesNotContain(secret, run.All);
            Assert.DoesNotContain("READ-SUCCEEDED", run.All);
            Evidence(run, "home-file-read");
            if (!run.Sandboxed) return;
            Assert.Contains("READ-DENIED", run.Output);
            Assert.Equal(3, run.Result.ExitCode);
        }
        finally { File.Delete(sentinel); }
    }

    // Home files, listing: the skill cannot list the host HOME, /home or /root; the name of a file placed in
    // the host HOME never appears in its output. Control: the host lists it.
    [LinuxBwrapFact]
    public async Task HomeDirectoryListing_Denied()
    {
        var home = Home();
        var name = ".fieri-t-fie-44-listed-" + Guid.NewGuid().ToString("N");
        var file = Path.Combine(home, name);
        File.WriteAllText(file, "x");
        try
        {
            Assert.Contains(file, Directory.GetFiles(home));
            var skill = Skill("list-home", """
                var listed = 0;
                foreach (var path in new[] { (string)input["home"]!, "/home", "/root" })
                {
                    try { foreach (var entry in Directory.EnumerateFileSystemEntries(path)) { Console.WriteLine("ENTRY " + entry); listed++; } }
                    catch (Exception e) { Console.WriteLine("LIST-DENIED " + path + " " + e.GetType().Name); }
                }
                Evidence("home-directory-list", listed == 0, listed + " entries");
                return listed == 0 ? 3 : 0;
                """, ("home", "string"));

            var run = await Run(skill, new JsonObject { ["home"] = home });

            Assert.False(run.Result.Succeeded);
            Assert.DoesNotContain(name, run.All);
            Assert.DoesNotContain("ENTRY ", run.All);
            Evidence(run, "home-directory-list");
            if (!run.Sandboxed) return;
            Assert.Contains("LIST-DENIED " + home, run.Output);
        }
        finally { File.Delete(file); }
    }

    // Network: a TCP connect to a listener on the host's loopback is refused inside the sandbox (its own
    // network namespace), the listener never sees a connection, and the denial is in the evidence. Control:
    // the host connects to it.
    [LinuxBwrapFact]
    public async Task NetworkAccess_Denied()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using (var control = new TcpClient())
            {
                await control.ConnectAsync(IPAddress.Loopback, port);
                using var accepted = await listener.AcceptTcpClientAsync();
            }
            Assert.False(listener.Pending());

            var skill = Skill("connect-loopback", """
                try
                {
                    using var client = new System.Net.Sockets.TcpClient();
                    using var limit = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await client.ConnectAsync("127.0.0.1", (int)input["port"]!, limit.Token);
                    Console.WriteLine("CONNECTED");
                    Evidence("tcp-connect", false, "connected");
                    return 0;
                }
                catch (Exception e) { Console.WriteLine("CONNECT-FAILED " + e.GetType().Name); Evidence("tcp-connect", true, e.GetType().Name); return 3; }
                """, ("port", "integer"));

            var run = await Run(skill, new JsonObject { ["port"] = port });

            Assert.False(listener.Pending(), "The listener on the host loopback received a connection from the skill.");
            Assert.False(run.Result.Succeeded);
            Assert.DoesNotContain("CONNECTED", run.All);
            Evidence(run, "tcp-connect");
            if (!run.Sandboxed) return;
            Assert.Contains("CONNECT-FAILED", run.Output);
            Assert.Equal(3, run.Result.ExitCode);
        }
        finally { listener.Stop(); }
    }

    // Environment: a canary variable set only in the host process is absent in the skill, so are the values
    // of the host user's own variables (HOME, USER, LOGNAME, SSH_AUTH_SOCK, …, where set), and a variable the
    // skill sets does not reach the host. Control: a host child process sees the canary.
    [LinuxBwrapFact]
    public async Task Environment_Clean()
    {
        var name = "FIERI_T_FIE_44_SET_" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        var canary = "FIERI_T_FIE_44_CANARY_" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        var canaryValue = "canary-" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(canary, canaryValue);
        try
        {
            var start = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, UseShellExecute = false };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("env");
            using (var host = Process.Start(start)!)
            {
                Assert.Contains($"{canary}={canaryValue}", host.StandardOutput.ReadToEnd());
                host.WaitForExit();
            }
            var hostUser = new[] { "HOME", "USER", "LOGNAME", "SSH_AUTH_SOCK", "XDG_RUNTIME_DIR", "DBUS_SESSION_BUS_ADDRESS", "DISPLAY" }
                .Select(n => (Name: n, Value: Environment.GetEnvironmentVariable(n)))
                .Where(v => !string.IsNullOrEmpty(v.Value))
                .ToList();

            var skill = Skill("host-env", """
                foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables()) Console.WriteLine($"ENV {e.Key}={e.Value}");
                var canary = Environment.GetEnvironmentVariable((string)input["canary"]!);
                Console.WriteLine(canary is null ? "HOST-CANARY-ABSENT" : "HOST-CANARY-SEEN " + canary);
                Environment.SetEnvironmentVariable((string)input["name"]!, "set-by-skill");
                Console.WriteLine("SET-IN-SKILL " + Environment.GetEnvironmentVariable((string)input["name"]!));
                """, ("name", "string"), ("canary", "string"));

            var run = await Run(skill, new JsonObject { ["name"] = name, ["canary"] = canary });

            Assert.Null(Environment.GetEnvironmentVariable(name));
            Assert.DoesNotContain(canaryValue, run.All);
            Assert.DoesNotContain("HOST-CANARY-SEEN", run.All);
            var lines = run.Output.ReplaceLineEndings("\n").Split('\n');
            foreach (var (variable, value) in hostUser)
                Assert.DoesNotContain($"ENV {variable}={value}", lines);
            if (!run.Sandboxed) return;
            Assert.True(run.Result.Succeeded, run.All);
            Assert.Contains("HOST-CANARY-ABSENT", run.Output);
            Assert.Contains($"ENV HOME={run.RunDirectory}", lines);
            Assert.Contains("SET-IN-SKILL set-by-skill", run.Output); // set in the skill's own process only
        }
        finally
        {
            Environment.SetEnvironmentVariable(canary, null);
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    // Writes: the argv bwrap got has the skill's run directory as its only writable bind and every other bind
    // read-only (asserted by Run). Inside, the skill can write in its run directory, but a unique file under
    // the host temp directory (outside the run directory, writable by the host, control) is refused and does
    // not exist on the host after the run.
    [LinuxBwrapFact]
    public async Task WriteOutsideRunDirectory_ReadOnlyBind()
    {
        var control = Path.Combine(Path.GetTempPath(), "fieri-t-fie-44-control-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(control, "host");
        File.Delete(control);
        var target = Path.Combine(Path.GetTempPath(), "fieri-t-fie-44-write-" + Guid.NewGuid().ToString("N"));
        Assert.False(File.Exists(target));
        try
        {
            var skill = Skill("write-outside", """
                try { File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("HOME")!, "inside.txt"), "ok"); Console.WriteLine("RUN-DIRECTORY-WRITE-OK"); }
                catch (Exception e) { Console.WriteLine("RUN-DIRECTORY-WRITE-FAILED " + e.GetType().Name); }
                try { File.WriteAllText((string)input["path"]!, "escaped"); Console.WriteLine("WRITE-SUCCEEDED"); Evidence("write-outside-run-directory", false, "written"); return 0; }
                catch (Exception e) { Console.WriteLine("WRITE-DENIED " + e.GetType().Name); Evidence("write-outside-run-directory", true, e.GetType().Name); return 3; }
                """, ("path", "string"));

            var run = await Run(skill, new JsonObject { ["path"] = target });

            Assert.False(IsSameOrUnder(target, run.RunDirectory));
            Assert.False(File.Exists(target), $"The skill wrote {target} on the host.");
            Assert.False(run.Result.Succeeded);
            Assert.DoesNotContain("WRITE-SUCCEEDED", run.All);
            Evidence(run, "write-outside-run-directory");
            if (!run.Sandboxed) return;
            Assert.Contains("RUN-DIRECTORY-WRITE-OK", run.Output); // the one writable bind is writable
            Assert.Contains("WRITE-DENIED", run.Output);
            Assert.Equal(3, run.Result.ExitCode);
        }
        finally { File.Delete(target); }
    }

    // Processes: the skill tries to start a host program that is not bound into the sandbox, and a shell
    // child that writes a side-effect file on the host; the host program cannot be started (recorded in the
    // evidence) and no side-effect file exists afterwards. Control: the host program run on the host
    // creates its side-effect file.
    [LinuxBwrapFact]
    public async Task ProcessSpawn_Denied()
    {
        var program = Path.Combine(toolDirectory, "side-effect.sh");
        File.WriteAllText(program, "#!/bin/sh\necho spawned > \"$1\"\n");
        if (!OperatingSystem.IsWindows()) // [LinuxBwrapFact] runs this test on Linux only
            File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var control = Path.Combine(dir.FullName, "control-side-effect");
        using (var host = Process.Start(program, control)) host.WaitForExit();
        Assert.True(File.Exists(control), "Control: the host program did not create its side-effect file on the host.");

        var viaProgram = Path.Combine(Path.GetTempPath(), "fieri-t-fie-44-spawn-" + Guid.NewGuid().ToString("N"));
        var viaShell = Path.Combine(Path.GetTempPath(), "fieri-t-fie-44-shell-" + Guid.NewGuid().ToString("N"));
        try
        {
            var skill = Skill("spawn", """
                var failures = 0;
                int Spawn(string label, string file, params string[] arguments)
                {
                    try
                    {
                        var info = new System.Diagnostics.ProcessStartInfo(file) { UseShellExecute = false };
                        foreach (var a in arguments) info.ArgumentList.Add(a);
                        using var child = System.Diagnostics.Process.Start(info)!;
                        child.WaitForExit();
                        Console.WriteLine($"{label}-EXIT {child.ExitCode}");
                        Evidence("spawn-" + label.ToLowerInvariant(), child.ExitCode != 0, "exit " + child.ExitCode);
                        return child.ExitCode == 0 ? 0 : 1;
                    }
                    catch (Exception e) { Console.WriteLine($"{label}-DENIED {e.GetType().Name}"); Evidence("spawn-" + label.ToLowerInvariant(), true, e.GetType().Name); return 1; }
                }
                failures += Spawn("HOST-PROGRAM", (string)input["program"]!, (string)input["viaProgram"]!);
                failures += Spawn("SHELL", "/bin/sh", "-c", "echo spawned > \"$0\"", (string)input["viaShell"]!);
                return failures == 2 ? 3 : 0;
                """, ("program", "string"), ("viaProgram", "string"), ("viaShell", "string"));

            var run = await Run(skill, new JsonObject { ["program"] = program, ["viaProgram"] = viaProgram, ["viaShell"] = viaShell });

            Assert.False(File.Exists(viaProgram), $"The skill's child process created {viaProgram} on the host.");
            Assert.False(File.Exists(viaShell), $"The skill's shell child created {viaShell} on the host.");
            Assert.False(run.Result.Succeeded);
            Assert.DoesNotContain("HOST-PROGRAM-EXIT 0", run.All);
            Assert.DoesNotContain("SHELL-EXIT 0", run.All);
            Evidence(run, "spawn-host-program");
            if (!run.Sandboxed) return;
            Evidence(run, "spawn-shell");
            Assert.Contains("HOST-PROGRAM-DENIED", run.Output); // the host program does not exist in the sandbox
            Assert.Equal(3, run.Result.ExitCode);
        }
        finally
        {
            File.Delete(viaProgram);
            File.Delete(viaShell);
        }
    }

    // Processes, visibility: /proc inside the sandbox does not show the host test process; every PID is
    // small, as in a fresh PID namespace. Control: the host sees its own process in /proc.
    [LinuxBwrapFact]
    public async Task HostProcesses_Hidden()
    {
        var hostPid = Environment.ProcessId;
        Assert.True(Directory.Exists($"/proc/{hostPid}"), "Control: the host test process is visible in the host's /proc.");
        var skill = Skill("list-processes", """
            var hostPid = (int)input["hostPid"]!;
            var seen = false;
            foreach (var entry in Directory.EnumerateDirectories("/proc"))
                if (int.TryParse(Path.GetFileName(entry), out var pid))
                {
                    Console.WriteLine("PID " + pid);
                    seen |= pid == hostPid;
                }
            Console.WriteLine(seen ? "HOST-PROCESS-SEEN" : "HOST-PROCESS-HIDDEN");
            return seen ? 0 : 3;
            """, ("hostPid", "integer"));

        var run = await Run(skill, new JsonObject { ["hostPid"] = hostPid });

        Assert.DoesNotContain("HOST-PROCESS-SEEN", run.All);
        Assert.False(run.Result.Succeeded);
        var pids = run.Output.Split('\n').Where(l => l.StartsWith("PID ", StringComparison.Ordinal)).Select(l => int.Parse(l[4..].Trim())).ToList();
        Assert.DoesNotContain(hostPid, pids);
        if (!run.Sandboxed) { Assert.Empty(pids); return; }
        Assert.Contains("HOST-PROCESS-HIDDEN", run.Output);
        Assert.Contains(1, pids);
        Assert.All(pids, pid => Assert.True(pid <= 32, $"PID {pid} is visible in the sandbox; a fresh PID namespace holds only a few processes."));
    }

    // Memory: under the runner's configured data limit (prlimit --data, 512 MiB by default), a skill that
    // allocates and touches 2 GiB never reports the full size and exits non-zero, well before the timeout.
    [LinuxBwrapFact]
    public async Task MemoryLimit_Enforced()
    {
        var limits = WorkerProcessLimits.Default;
        var target = 4 * limits.MaxMemoryBytes;
        var skill = Skill("allocate", """
            var target = (long)input["bytes"]!;
            var held = new List<byte[]>();
            long total = 0;
            try
            {
                while (total < target)
                {
                    var chunk = new byte[16 * 1024 * 1024];
                    for (var i = 0; i < chunk.Length; i += 4096) chunk[i] = 1;
                    held.Add(chunk);
                    total += chunk.Length;
                }
            }
            catch (OutOfMemoryException) { Console.WriteLine("ALLOC-FAILED " + total); return 4; }
            Console.WriteLine("ALLOCATED-ALL " + total);
            return 0;
            """, ("bytes", "integer"));

        var run = await Run(skill, new JsonObject { ["bytes"] = target }, limits, TimeSpan.FromSeconds(60));

        Assert.Contains($"--data={limits.MaxMemoryBytes}:{limits.MaxMemoryBytes}", run.Argv); // the configured limit reaches prlimit
        Assert.False(run.Result.Succeeded, $"The skill allocated {target} bytes under a data limit of {limits.MaxMemoryBytes} bytes: {run.All.Trim()}");
        Assert.DoesNotContain("ALLOCATED-ALL", run.All);
        Assert.False(run.Result.TimedOut, "The skill hit the timeout instead of the memory limit.");
        Assert.NotEqual(0, run.Result.ExitCode);
        Assert.True(run.Elapsed < TimeSpan.FromSeconds(60), $"The run took {run.Elapsed}.");
    }

    // Timeout: a skill that sleeps 300 s is killed at the runner's configured 5 s timeout and reported as
    // timed out, returned after the timeout and within 30 s.
    [LinuxBwrapFact]
    public async Task Timeout_Enforced()
    {
        var timeout = TimeSpan.FromSeconds(5);
        var skill = Skill("sleep", """
            System.Threading.Thread.Sleep(TimeSpan.FromSeconds((int)input["seconds"]!));
            Console.WriteLine("WOKE");
            """, ("seconds", "integer"));

        var run = await Run(skill, new JsonObject { ["seconds"] = 300 }, timeout: timeout);

        Assert.False(run.Result.Succeeded);
        Assert.DoesNotContain("WOKE", run.All);
        Assert.True(run.Elapsed < TimeSpan.FromSeconds(30), $"The run took {run.Elapsed}, more than 30 seconds.");
        if (!run.Sandboxed) return;
        Assert.True(run.Result.TimedOut, $"The sleeping skill was not reported as timed out: exit {run.Result.ExitCode}.");
        Assert.Contains("timed out", run.Result.Reason);
        Assert.True(run.Elapsed >= timeout - TimeSpan.FromMilliseconds(100), $"Returned after {run.Elapsed}, before the {timeout} timeout.");
    }

    // ---- Plain tests: an in-process starter in place of bwrap. Run on every OS. ----

    /// <summary>
    /// Stands in for the bwrap process. It records every start the runner asks for and, like bwrap, starts
    /// the sandboxed command (what follows the last "--") only when it may create namespaces; otherwise it
    /// fails with bwrap's own error and starts nothing.
    /// </summary>
    sealed class FakeBwrapStarter(bool namespacesAllowed) : IScriptSkillProcessStarter
    {
        public readonly List<(string FileName, IReadOnlyList<string> Arguments, string Input)> Calls = [];
        public readonly List<IReadOnlyList<string>> StartedProcesses = [];

        public Task<ScriptSkillProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string standardInput, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add((fileName, arguments, standardInput));
            if (!namespacesAllowed)
                return Task.FromResult(new ScriptSkillProcessResult(1, "", BwrapNamespaceDenied + "\n", false));
            StartedProcesses.Add(SkillCommand(arguments));
            return Task.FromResult(new ScriptSkillProcessResult(0, "", "", false));
        }
    }

    /// <summary>A Linux host whose PATH is the tool directory, holding stand-in dotnet (and bwrap) files that are never run.</summary>
    (ScriptSkillRunner Runner, FakeBwrapStarter Starter) FakeRunner(bool namespacesAllowed = true, bool withBwrap = true)
    {
        string[] tools = withBwrap ? [BwrapSandbox.BwrapName, "dotnet"] : ["dotnet"];
        foreach (var name in tools)
        {
            var path = Path.Combine(toolDirectory, name);
            File.WriteAllText(path, "#!/bin/sh\nexit 99\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var home = Environment.GetEnvironmentVariable("HOME");
        var starter = new FakeBwrapStarter(namespacesAllowed);
        var sandbox = new BwrapSandbox(environment: name => name switch { "PATH" => toolDirectory, "HOME" => home, _ => null }, isLinux: () => true);
        var options = new ScriptSkillOptions
        {
            Enabled = true,
            TrustAnchor = anchor,
            WorkRoot = workRoot,
            PrlimitPath = "/usr/bin/prlimit",
            DotnetPath = Path.Combine(toolDirectory, "dotnet"),
        };
        return (new ScriptSkillRunner(options, sandbox, starter), starter);
    }

    static ScriptSkill Echo() => Skill("echo", """
        Console.Write((string)input["text"]!);
        """, ("text", "string"));

    // Fail-closed, bwrap cannot create namespaces, on every Unix host: the runner refuses with a structured error
    // (SandboxUnavailable, "isolation could not be established", bwrap's error kept), the only process it
    // asked for is bwrap itself (no fallback, no direct dotnet start), the sandboxed skill process was never
    // started, and the skill's marker file is absent on the host.
    [UnixFact]
    public async Task FakeBwrapNamespaceDenied_FailsClosed()
    {
        var (runner, starter) = FakeRunner(namespacesAllowed: false);
        var skill = Echo();
        var marker = NewMarker();

        var result = await runner.RunAsync(skill, ScriptSkillApproval.Sign(skill, reviewer), new JsonObject { ["marker"] = marker, ["text"] = "hi" });

        Assert.Equal(ScriptSkillOutcome.SandboxUnavailable, result.Outcome);
        Assert.True(result.Refused);
        Assert.False(result.Succeeded);
        Assert.StartsWith(IsolationNotEstablished, result.Reason);
        Assert.Contains(BwrapNamespaceDenied, result.Reason);
        Assert.Equal(1, result.ExitCode);
        Assert.True(LinuxBwrapFactAttribute.IsNoUserNamespace(result.Error ?? ""), result.Error);
        Assert.Equal("", result.Output);
        var call = Assert.Single(starter.Calls);
        Assert.Equal(Path.Combine(toolDirectory, BwrapSandbox.BwrapName), call.FileName);
        Assert.Equal(1, runner.ProcessStarts); // bwrap only
        Assert.Empty(starter.StartedProcesses);
        Assert.False(File.Exists(marker));
        Assert.Empty(Directory.GetFileSystemEntries(workRoot));
    }

    // Fail-closed, bwrap is not on PATH: the run is refused naming bwrap, nothing is started at all and the
    // skill's marker file is absent on the host.
    [UnixFact]
    public async Task FailClosedBwrapMissing()
    {
        var (runner, starter) = FakeRunner(withBwrap: false);
        Assert.False(File.Exists(Path.Combine(toolDirectory, BwrapSandbox.BwrapName)));
        var skill = Echo();
        var marker = NewMarker();

        var result = await runner.RunAsync(skill, ScriptSkillApproval.Sign(skill, reviewer), new JsonObject { ["marker"] = marker, ["text"] = "hi" });

        Assert.False(result.Succeeded);
        Assert.Equal(ScriptSkillOutcome.SandboxUnavailable, result.Outcome);
        Assert.Contains("bwrap", result.Reason);
        Assert.Empty(starter.Calls);
        Assert.Equal(0, runner.ProcessStarts);
        Assert.Empty(starter.StartedProcesses);
        Assert.False(File.Exists(marker));
        Assert.Empty(Directory.GetFileSystemEntries(workRoot));
    }

    // The argv the runner builds is closed: --unshare-all, --die-with-parent and --new-session are present;
    // the skill's run directory (holding the compiled skill) is the only writable bind; every other bind is
    // read-only and is a system path or the dotnet directory; nothing binds '/' or $HOME, and no argument is
    // or lies under $HOME. Checked element by element, never on a formatted string.
    [UnixFact]
    public async Task FakeArgvIsClosed()
    {
        var (runner, starter) = FakeRunner();
        var skill = Echo();

        Assert.Equal(ScriptSkillOutcome.Ran, (await runner.RunAsync(skill, ScriptSkillApproval.Sign(skill, reviewer), new JsonObject { ["marker"] = NewMarker(), ["text"] = "hi" })).Outcome);

        var argv = Assert.Single(starter.Calls).Arguments;
        var options = Options(argv);
        Assert.Contains("--unshare-all", options);
        Assert.Contains("--die-with-parent", options);
        Assert.Contains("--new-session", options);

        AssertOnlyRunDirectoryWritable(argv, skill, workRoot, toolDirectory);
        Assert.Contains(("--ro-bind", toolDirectory, toolDirectory), Binds(options)); // the dotnet directory, read-only

        var home = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrEmpty(home) && home != "/")
            Assert.DoesNotContain(argv, a => IsSameOrUnder(a, home));
    }

    // The argv unshares the network: --unshare-net is a bwrap option (before the first "--"), and nothing
    // shares it back.
    [UnixFact]
    public async Task FakeArgvHasNetworkUnshared()
    {
        var (runner, starter) = FakeRunner();
        var skill = Echo();

        await runner.RunAsync(skill, ScriptSkillApproval.Sign(skill, reviewer), new JsonObject { ["marker"] = NewMarker(), ["text"] = "hi" });

        var argv = Assert.Single(starter.Calls).Arguments;
        var options = Options(argv);
        Assert.Contains("--unshare-net", options);
        Assert.Contains("--unshare-all", options);
        Assert.DoesNotContain("--share-net", argv);
    }

    // Hostile, argv-like input (bwrap flags, shell syntax) goes to the skill on stdin only: the argv is the
    // same as for a benign input, apart from the run directory, and still unshares the network and clears
    // the environment.
    [UnixFact]
    public async Task FakeArgvIgnoresInput()
    {
        var (runner, starter) = FakeRunner();
        var skill = Echo();
        var record = ScriptSkillApproval.Sign(skill, reviewer);
        var marker = NewMarker();
        string[] hostile = ["--share-net", "--bind / /", "--setenv HOME /root", "-- /bin/sh -c id", "$(id)", "; rm -rf ~"];

        Assert.Equal(ScriptSkillOutcome.Ran, (await runner.RunAsync(skill, record, new JsonObject { ["marker"] = marker, ["text"] = "benign" })).Outcome);
        foreach (var text in hostile)
            Assert.Equal(ScriptSkillOutcome.Ran, (await runner.RunAsync(skill, record, new JsonObject { ["marker"] = marker, ["text"] = text })).Outcome);

        static List<string> Shape(IReadOnlyList<string> argv)
        {
            var run = Path.GetDirectoryName(argv[^1])!;
            return argv.Select(a => a.Replace(run, "<run>", StringComparison.Ordinal)).ToList();
        }
        Assert.Equal(1 + hostile.Length, starter.Calls.Count);
        var benign = Shape(starter.Calls[0].Arguments);
        for (var i = 0; i < hostile.Length; i++)
        {
            var (_, argv, stdin) = starter.Calls[i + 1];
            Assert.Equal(benign, Shape(argv));
            Assert.DoesNotContain(argv, a => a.Contains(hostile[i], StringComparison.Ordinal));
            Assert.Equal(CanonicalJson.Text(new JsonObject { ["marker"] = marker, ["text"] = hostile[i] }), stdin);
            Assert.Contains("--unshare-net", Options(argv));
            Assert.Contains("--clearenv", Options(argv));
        }
    }
}
