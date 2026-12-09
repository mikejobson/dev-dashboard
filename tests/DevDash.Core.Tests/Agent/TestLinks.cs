using System.Diagnostics;

namespace DevDash.Core.Tests.Agent;

/// <summary>
/// Folder links that every test machine can make. A symbolic link needs developer mode or a privilege on
/// Windows, so there a directory junction stands in: it needs neither, and the agent's link checks
/// (<see cref="FileSystemInfo.LinkTarget"/>, <see cref="FileAttributes.ReparsePoint"/>) see it as a link too.
/// </summary>
internal static class TestLinks
{
    public static void Directory(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            System.IO.Directory.CreateSymbolicLink(link, target);
            return;
        }

        // A junction needs an absolute target.
        var start = new ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/d", "/c", "mklink", "/J", link, Path.GetFullPath(target) },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"mklink /J failed: {output}");
    }
}

/// <summary>A test that cannot run on Windows (file symbolic links, FIFOs, the executable bit, shell scripts): reported as skipped there, not passed.</summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute(string reason)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = $"Not on Windows: {reason}";
        }
    }
}

/// <inheritdoc cref="UnixFactAttribute"/>
public sealed class UnixTheoryAttribute : TheoryAttribute
{
    public UnixTheoryAttribute(string reason)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = $"Not on Windows: {reason}";
        }
    }
}

/// <summary>A fact that only means something on Windows (the Recycle Bin): skipped elsewhere, so the gap shows.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute(string reason)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = $"Windows only: {reason}";
        }
    }
}
