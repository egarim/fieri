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
