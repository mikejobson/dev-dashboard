using DevDash.Agent.Actions;

namespace DevDash.Core.Tests.Agent;

/// <summary>
/// The Windows Recycle Bin refuses (0.9.0) a folder with a path too deep for the bin: the shell would delete
/// it for good rather than recycle it, and the agent's "moved to the trash, never deleted" rests on that not
/// happening. The arithmetic is checked everywhere; the refusal of a real folder only on Windows.
/// </summary>
public sealed class RecycleBinTests
{
    private const string Folder = @"C:\Users\me\dev\widget";

    /// <summary>The drive (3), the bin's overhead and the folder's extension: what a path gains once in the bin, in place of the folder's own path.</summary>
    private const int InBin = 3 + RecycleBinPaths.RecycleBinOverhead;

    private static string Inside(int relativeLength) => Folder + @"\" + new string('a', relativeLength - 1);

    [Fact]
    public void A_shallow_folder_passes()
    {
        Assert.Null(RecycleBinPaths.TooLong(Folder, []));
        Assert.Null(RecycleBinPaths.TooLong(Folder, [Folder + @"\README.md", Folder + @"\src\index.ts"]));
    }

    [Fact]
    public void A_path_that_would_pass_the_limit_in_the_bin_is_refused_even_though_it_fits_where_it_is()
    {
        var fits = RecycleBinPaths.ShellMaxPath - InBin;
        Assert.Null(RecycleBinPaths.TooLong(Folder, [Inside(fits)]));

        var deep = Inside(fits + 1);
        Assert.True(deep.Length < RecycleBinPaths.ShellMaxPath, "fits where it is");
        var why = RecycleBinPaths.TooLong(Folder, [Folder + @"\README.md", deep]);
        Assert.NotNull(why);
        Assert.Contains(deep, why);
        Assert.Contains($"about {RecycleBinPaths.ShellMaxPath + 1} characters long in the Recycle Bin", why);
        Assert.Contains("delete it for good", why);
        Assert.Contains("Agent:Actions:TrashDirectory", why);
    }

    [Fact]
    public void A_path_already_longer_than_the_shell_handles_is_refused()
    {
        var deep = Folder + @"\" + new string('b', RecycleBinPaths.ShellMaxPath - Folder.Length);
        Assert.Equal(RecycleBinPaths.ShellMaxPath + 1, deep.Length);
        Assert.Contains($"is {RecycleBinPaths.ShellMaxPath + 1} characters long", RecycleBinPaths.TooLong(Folder, [deep]));
    }

    [Fact]
    public void The_folders_extension_counts_because_the_bin_keeps_it()
    {
        const string app = @"C:\dev\Widget.app";
        var fits = RecycleBinPaths.ShellMaxPath - InBin - ".app".Length;
        Assert.Null(RecycleBinPaths.TooLong(app, [app + @"\" + new string('a', fits - 1)]));
        Assert.NotNull(RecycleBinPaths.TooLong(app, [app + @"\" + new string('a', fits)]));
    }

    [Fact]
    public void On_Windows_a_folder_too_deep_for_the_bin_is_left_where_it_is()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("devdash-bin-").FullName;
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "widget")).FullName;

            // Deep enough for the bin to refuse, short enough to fit where it is: the case the shell used to delete silently.
            var relative = RecycleBinPaths.ShellMaxPath - InBin + 10;
            Assert.True(folder.Length + relative <= RecycleBinPaths.ShellMaxPath, $"the temp folder {folder} is too long for this test");
            var parent = Path.Combine(folder, new string('n', relative - 12));
            Directory.CreateDirectory(parent);
            var file = Path.Combine(parent, "index.js");
            File.WriteAllText(file, "module.exports = 1;\n");

            var moved = new WindowsRecycleBin().Move(folder);

            Assert.False(moved.Ok);
            Assert.Contains("Recycle Bin", moved.Error);
            Assert.Contains("Nothing was removed", moved.Error);
            Assert.True(File.Exists(file));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
