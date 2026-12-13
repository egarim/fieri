using Xunit;

// T-FIE-64: OS-aware fact attributes. A test that only means something on one operating system (or
// family) carries one of these, so on any other OS it is reported as skipped with the reason, instead of
// returning early and being counted as passed. They never skip on the OS they name. Tests that assert on
// every OS keep a plain [Fact]. See docs/HANDOVER-OS-TESTS-1.md.

/// <summary>Runs only on Linux; on any other OS skipped with a reason that names Linux.</summary>
public class LinuxFactAttribute : FactAttribute
{
    public const string NotLinuxReason = "Skipped, not applicable: the host is not Linux. This test needs Linux.";

    public LinuxFactAttribute() : this(OperatingSystem.IsLinux()) { }

    /// <summary>Test seam: <paramref name="hostIsLinux"/> stands for the host check.</summary>
    internal LinuxFactAttribute(bool hostIsLinux)
    {
        if (!hostIsLinux) Skip = NotLinuxReason;
    }
}

/// <summary>Runs only on Unix hosts (Linux, macOS, FreeBSD); on Windows and others skipped with a reason that names Unix.</summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public const string NotUnixReason = "Skipped, not applicable: the host is not Unix (Linux, macOS or FreeBSD). This test needs a Unix host.";

    public static bool HostIsUnix => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD();

    public UnixFactAttribute() : this(HostIsUnix) { }

    /// <summary>Test seam: <paramref name="hostIsUnix"/> stands for the host check.</summary>
    internal UnixFactAttribute(bool hostIsUnix)
    {
        if (!hostIsUnix) Skip = NotUnixReason;
    }
}

/// <summary>Runs only on Windows; on any other OS skipped with a reason that names Windows.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public const string NotWindowsReason = "Skipped, not applicable: the host is not Windows. This test needs Windows.";

    public WindowsFactAttribute() : this(OperatingSystem.IsWindows()) { }

    /// <summary>Test seam: <paramref name="hostIsWindows"/> stands for the host check.</summary>
    internal WindowsFactAttribute(bool hostIsWindows)
    {
        if (!hostIsWindows) Skip = NotWindowsReason;
    }
}

/// <summary>Runs only on macOS; on any other OS skipped with a reason that names macOS.</summary>
public sealed class MacFactAttribute : FactAttribute
{
    public const string NotMacReason = "Skipped, not applicable: the host is not macOS. This test needs macOS.";

    public MacFactAttribute() : this(OperatingSystem.IsMacOS()) { }

    /// <summary>Test seam: <paramref name="hostIsMacOS"/> stands for the host check.</summary>
    internal MacFactAttribute(bool hostIsMacOS)
    {
        if (!hostIsMacOS) Skip = NotMacReason;
    }
}

// T-FIE-65: realpath-resolved temporary roots. On macOS Path.GetTempPath() is /var/folders/.../T/, and /var is a
// symbolic link to /private/var, so a fixture created there has a path that production code (which resolves links,
// e.g. ProcessPolicy.ResolveLinks, git rev-parse) reports differently. Fixtures created under ResolvedTempRoot have
// no linked component, so their paths compare equal on every OS. See docs/TESTING-ON-MACOS.md.

/// <summary>Temp-root facts for the current OS.</summary>
public static class PlatformFacts
{
    const int MaxLinkHops = 40;

    /// <summary>
    /// Path.GetTempPath() with every symbolic link resolved, component by component, ending in a directory
    /// separator like Path.GetTempPath(). On Linux usually "/tmp/"; on macOS "/private/var/folders/.../T/".
    /// </summary>
    public static string ResolvedTempRoot { get; } = WithTrailingSeparator(RealPath(Path.GetTempPath()));

    /// <summary>A new, empty directory under <see cref="ResolvedTempRoot"/>, like Directory.CreateTempSubdirectory.</summary>
    public static DirectoryInfo CreateTempSubdirectory(string prefix) =>
        Directory.CreateDirectory(Path.Combine(ResolvedTempRoot, prefix + Guid.NewGuid().ToString("N")));

    /// <summary>True when any component of <paramref name="path"/> (or the path itself) is a symbolic link.</summary>
    public static bool HasLinkedComponent(string path)
    {
        var full = Path.GetFullPath(path);
        for (var current = Path.TrimEndingDirectorySeparator(full); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if (LinkTargetOf(current) is not null) return true;
        return false;
    }

    /// <summary>
    /// The full path with every symbolic link resolved (like realpath(3), but the last components may be missing).
    /// Written here, independent of the production resolver, so tests do not check src/ against itself.
    /// </summary>
    public static string RealPath(string path)
    {
        var hops = 0;
        return Resolve(Path.GetFullPath(path), ref hops);
    }

    static string Resolve(string path, ref int hops)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root)) root = Path.DirectorySeparatorChar.ToString();
        var current = root;
        foreach (var part in path[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..") { current = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(current)) ?? root; continue; }
            var next = Path.Combine(current, part);
            var target = LinkTargetOf(next);
            if (target is null) { current = next; continue; }
            if (++hops > MaxLinkHops) throw new IOException($"Too many symbolic links while resolving '{path}'.");
            current = Resolve(Path.IsPathRooted(target) ? target : Path.Combine(current, target), ref hops);
        }
        return current;
    }

    static string? LinkTargetOf(string path)
    {
        try { return (Directory.Exists(path) ? new DirectoryInfo(path) : (FileSystemInfo)new FileInfo(path)).LinkTarget; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    static string WithTrailingSeparator(string path) =>
        Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
}
