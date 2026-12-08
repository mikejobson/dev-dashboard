using System.Diagnostics;

namespace DevDash.Core.Tests.Agent;

/// <summary>
/// A throwaway git repository under the system temp folder, built with test-only git that ignores the
/// developer's global and system config. The agent itself only ever goes through its own GitRunner.
/// </summary>
internal sealed class TempRepo : IDisposable
{
    private TempRepo(string root, string path)
    {
        Root = root;
        Path = path;
    }

    /// <summary>The temp folder holding the repository (and anything else a test puts beside it).</summary>
    public string Root { get; }

    public string Path { get; }

    public static TempRepo Create(string name = "repo")
    {
        var root = Directory.CreateTempSubdirectory("devdash-repo-").FullName;
        var path = Directory.CreateDirectory(System.IO.Path.Combine(root, name)).FullName;
        Run(path, "init", "-q", "-b", "main");
        return new TempRepo(root, path);
    }

    public string Git(params string[] args) => Run(Path, args);

    public string Write(string relative, string content)
    {
        var full = System.IO.Path.Combine(Path, relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    public void Commit(string relative, string content, string message)
    {
        Write(relative, content);
        Git("add", "--", relative);
        Git("commit", "-q", "-m", message);
    }

    public static string Run(string workingDirectory, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in (string[])["-c", "user.name=DevDash Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "-c", "tag.gpgsign=false", "-c", "init.defaultBranch=main", "-c", "core.autocrlf=false", .. args])
        {
            psi.ArgumentList.Add(arg);
        }

        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        psi.Environment["GIT_CONFIG_SYSTEM"] = "/dev/null";
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} failed: {stderr}");
        return stdout.Result;
    }

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(Root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort
        }
    }
}
