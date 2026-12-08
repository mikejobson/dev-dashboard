using System.Runtime.InteropServices;

namespace DevDash.Agent.Actions;

/// <summary>
/// Tells a socket, a named pipe or a device from a regular file, without opening it. An archive must never open
/// one: opening a socket fails, and opening a named pipe nobody writes to blocks for ever, beyond the reach of any
/// timeout. .NET reports all of them as an ordinary file with no length, so this asks <c>lstat</c>, through the
/// runtime's own native shim (as the scanner's <c>RepoFile</c> does).
/// </summary>
internal static class SpecialFile
{
    private const int TypeMask = 0xF000, Fifo = 0x1000, CharDevice = 0x2000, BlockDevice = 0x6000, RegularFile = 0x8000, Socket = 0xC000;

    /// <summary>What <paramref name="file"/> is when it is not a regular file ("a socket", "a named pipe"…), or null when it is one.</summary>
    public static string? KindOf(FileInfo file)
    {
        // Windows has no named pipes or devices in the file system. A Unix-domain socket there is a reparse point, but
        // so are OneDrive placeholders and deduplicated files, which are content: nothing is left out on Windows, and
        // a socket fails to open, which fails the archive with the folder untouched.
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        // Every special file reports no length: a file with something in it is a regular one, and needs no second look.
        if (file.Length > 0)
        {
            return null;
        }

        try
        {
            if (LStat(file.FullName, out var status) != 0)
            {
                return null; // gone, or unreadable: the walk or the write reports that itself
            }

            return (status.Mode & TypeMask) switch
            {
                RegularFile => null,
                Socket => "a socket",
                Fifo => "a named pipe",
                CharDevice or BlockDevice => "a device",
                _ => "a special file",
            };
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // No shim: the archive still never opens a file the walk saw as empty (ProjectArchive), so a pipe cannot block it.
            return null;
        }
    }

    /// <summary>The start of System.Native's <c>FileStatus</c>; only <see cref="Mode"/> is used. Sized generously for the rest.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 256)]
    private struct FileStatus
    {
        public int Flags;
        public int Mode;
    }

#pragma warning disable CA2101, SYSLIB1054 // UTF-8 is given explicitly; LibraryImport would need unsafe code switched on for the whole project
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_LStat", SetLastError = true)]
    private static extern int LStat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out FileStatus output);
#pragma warning restore CA2101, SYSLIB1054
}
