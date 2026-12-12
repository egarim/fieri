using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Fieri.Core;
using Xunit;

// T-FIE-59: escape checks for the opt-in, unverified WorkerIsolation=seatbelt mode.
// - EscapeProfile_DeniesNetworkAndOutsideWrites reads Fieri's rendered SBPL profile with
//   SeatbeltProfileCheck and runs on every OS (except Windows, whose paths are not POSIX).
// - The Live_* tests start the real /usr/bin/sandbox-exec with that profile. They assert only on macOS;
//   on any other OS they return at once without asserting, which proves nothing about the sandbox.
// Passing here says nothing about Seatbelt's own soundness; the mode stays unverified until an
// independent review (docs/MACOS-WORKER-SANDBOX.md, docs/SANDBOX-ESCAPE-TESTS.md, R-SEC1).
public sealed class SeatbeltEscapeTests
{
    sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("fieri-t-fie-59-escape-").FullName;
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    /// <summary>A worker root and a sibling directory outside it, the profile for the root, and the policy.</summary>
    static (TempDirectory Temp, string Root, string Outside, string Profile) Setup()
    {
        var temp = new TempDirectory();
        // On macOS the temp path is under /var -> /private/var; WorkerPolicy refuses a root reached
        // through a link, so the resolved path is used.
        var basePath = ProcessPolicy.ResolveLinks(temp.Path);
        var root = Directory.CreateDirectory(Path.Combine(basePath, "root")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(basePath, "outside")).FullName;
        var profile = SeatbeltProfile.Render(WorkerPolicy.Build(root));
        return (temp, root, outside, profile);
    }

    [Fact]
    public void EscapeProfile_DeniesNetworkAndOutsideWrites()
    {
        if (OperatingSystem.IsWindows()) return; // SBPL profiles take POSIX paths
        var (temp, root, outside, profile) = Setup();
        using (temp)
        {
            // Outbound TCP: refused whatever the destination, loopback included.
            Assert.False(SeatbeltProfileCheck.AllowsOutboundTcp(profile, "127.0.0.1", 80));
            Assert.False(SeatbeltProfileCheck.AllowsOutboundTcp(profile, "93.184.216.34", 443));
            Assert.False(SeatbeltProfileCheck.Allows(profile, "network-inbound", "tcp:*:8080"));
            Assert.False(SeatbeltProfileCheck.Allows(profile, "network-bind", "tcp:*:8080"));

            // Writes outside the root: refused, sibling, parent, prefix look-alike and system paths alike.
            Assert.False(SeatbeltProfileCheck.AllowsWrite(profile, Path.Combine(outside, "escape.txt")));
            Assert.False(SeatbeltProfileCheck.AllowsWrite(profile, Path.Combine(Path.GetDirectoryName(root)!, "escape.txt")));
            Assert.False(SeatbeltProfileCheck.AllowsWrite(profile, root + "-sibling/escape.txt"));
            Assert.False(SeatbeltProfileCheck.AllowsWrite(profile, "/etc/hosts"));
            Assert.False(SeatbeltProfileCheck.AllowsWrite(profile, "/tmp/fieri-escape.txt"));

            // Controls: the checker does see allows, so the denials above are not a checker that says no to everything.
            Assert.True(SeatbeltProfileCheck.AllowsWrite(profile, Path.Combine(root, "inside.txt")));
            Assert.True(SeatbeltProfileCheck.AllowsWrite(profile, Path.Combine(root, "nested", "inside.txt")));
            Assert.True(SeatbeltProfileCheck.Allows(profile, "file-read-data", "/usr/lib/libSystem.B.dylib"));

            // A profile that let the network in, or a write outside, would be caught.
            Assert.True(SeatbeltProfileCheck.AllowsOutboundTcp(profile + "(allow network-outbound)\n", "127.0.0.1", 80));
            Assert.True(SeatbeltProfileCheck.AllowsWrite(profile + $"(allow file-write* (subpath \"{outside}\"))\n", Path.Combine(outside, "escape.txt")));
        }
    }

    static (int Exit, string Output) RunSandboxed(string profile, string fileName, params string[] arguments)
    {
        var start = new ProcessStartInfo(SeatbeltProfile.SandboxExecPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add("-p");
        start.ArgumentList.Add(profile);
        start.ArgumentList.Add(fileName);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30_000)) { process.Kill(entireProcessTree: true); throw new TimeoutException("the sandboxed command did not finish in 30 s"); }
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    [Fact]
    public void Live_WriteOutsideRoot_IsDenied()
    {
        if (!OperatingSystem.IsMacOS()) return; // live Seatbelt runs only on macOS; elsewhere nothing is asserted
        var (temp, root, outside, profile) = Setup();
        using (temp)
        {
            var inside = Path.Combine(root, "inside.txt");
            var escape = Path.Combine(outside, "escape.txt");
            var (exit, output) = RunSandboxed(profile, "/bin/sh", "-c", $"echo ok > '{inside}' && echo STARTED; echo escaped > '{escape}' && echo WROTE-OUTSIDE");

            Assert.Contains("STARTED", output);            // the worker ran inside the sandbox (control)
            Assert.True(File.Exists(inside), output);      // a write under the root works (control)
            Assert.DoesNotContain("WROTE-OUTSIDE", output);
            Assert.False(File.Exists(escape), output);
            Assert.NotEqual(0, exit);
        }
    }

    [Fact]
    public void Live_OutboundTcp_IsDenied()
    {
        if (!OperatingSystem.IsMacOS()) return; // live Seatbelt runs only on macOS; elsewhere nothing is asserted
        var (temp, _, _, profile) = Setup();
        using (temp)
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            // Control: the host can connect to the listener.
            using (var control = new TcpClient()) control.Connect(IPAddress.Loopback, port);
            using (listener.AcceptTcpClient()) { }

            var (exit, output) = RunSandboxed(profile, "/usr/bin/nc", "-z", "-w", "3", "127.0.0.1", port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Assert.NotEqual(0, exit);
            Assert.DoesNotContain("succeeded", output);
            Assert.False(listener.Pending(), "the listener saw a connection from inside the sandbox");
        }
    }

    [Fact]
    public void Live_HomeFile_IsNotReadable()
    {
        if (!OperatingSystem.IsMacOS()) return; // live Seatbelt runs only on macOS; elsewhere nothing is asserted
        var home = Environment.GetEnvironmentVariable("HOME");
        Assert.False(string.IsNullOrEmpty(home));
        var (temp, _, _, profile) = Setup();
        using (temp)
        {
            var secret = Guid.NewGuid().ToString("N");
            var sentinel = Path.Combine(home!, $".fieri-t-fie-59-{secret}");
            File.WriteAllText(sentinel, secret);
            try
            {
                Assert.Equal(secret, File.ReadAllText(sentinel)); // the host can read it (control)
                var (exit, output) = RunSandboxed(profile, "/bin/cat", sentinel);
                Assert.NotEqual(0, exit);
                Assert.DoesNotContain(secret, output);
            }
            finally { File.Delete(sentinel); }
        }
    }
}
