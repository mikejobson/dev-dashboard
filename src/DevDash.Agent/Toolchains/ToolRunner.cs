using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace DevDash.Agent.Toolchains;

/// <param name="Started">False when the program could not be started at all (not installed, not executable).</param>
/// <param name="OutputAbandoned">The program exited, but something it started still held its output open, so
/// reading it was given up: the output is not all there.</param>
public sealed record ToolResult(int ExitCode, string StdOut, string StdErr, bool TimedOut, bool Started = true, bool OutputAbandoned = false)
{
    public bool Ok => Started && !TimedOut && !OutputAbandoned && ExitCode == 0;

    public static ToolResult NotStarted(string why) => new(-1, "", why, false, false);
}

/// <summary>One program to start: a full path, an argument list, and nothing a shell would interpret.</summary>
public sealed record ToolCommand(string FileName, IReadOnlyList<string> Arguments)
{
    public string? WorkingDirectory { get; init; }

    /// <summary>Folders put in front of the child's <c>PATH</c>, so <c>npm</c> finds the <c>node</c> beside it under a service's bare PATH.</summary>
    public IReadOnlyList<string> PathPrefix { get; init; } = [];

    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    /// <summary>Run below normal priority: for the slow dependency checks, which should never be felt.</summary>
    public bool LowPriority { get; init; }

    /// <summary>Stop reading output after this many characters; the rest is dropped.</summary>
    public int MaxOutputChars { get; init; } = 4 * 1024 * 1024;

    /// <summary>Text written to the program's standard input, which is then closed. Null: standard input is closed at once.</summary>
    public string? StandardInput { get; init; }
}

/// <summary>
/// How the agent starts the toolchain and package tools (<c>dotnet</c>, <c>node</c>, <c>npm</c>…). An
/// interface so the tests never need those tools installed: they hand in a fake.
/// </summary>
public interface IToolRunner
{
    Task<ToolResult> RunAsync(ToolCommand command, TimeSpan timeout, CancellationToken ct);
}

/// <summary>
/// Starts the program directly with an argument list (no shell), no stdin unless given, and a timeout that kills
/// the whole process tree. Once the program has exited its output is read for <see cref="DrainTimeout"/> more at
/// most: something it started (a daemon npm or a toolchain launches) may hold the pipe open long after.
/// </summary>
public sealed class ProcessToolRunner(ILogger<ProcessToolRunner>? logger = null) : IToolRunner
{
    /// <summary>How long to keep reading a program's output after it has exited.</summary>
    internal TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public async Task<ToolResult> RunAsync(ToolCommand command, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = command.FileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (command.WorkingDirectory is not null)
        {
            psi.WorkingDirectory = command.WorkingDirectory;
        }

        foreach (var arg in command.Arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        foreach (var (key, value) in command.Environment)
        {
            psi.Environment[key] = value;
        }

        if (command.PathPrefix.Count > 0)
        {
            var current = psi.Environment.TryGetValue("PATH", out var path) ? path : null;
            psi.Environment["PATH"] = string.Join(Path.PathSeparator, command.PathPrefix.Append(current).Where(p => !string.IsNullOrEmpty(p)));
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return ToolResult.NotStarted(ex.Message);
        }

        if (command.LowPriority)
        {
            try
            {
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
            {
                // Already gone, or not allowed: it runs at normal priority.
            }
        }

        using var drain = new CancellationTokenSource();
        var stdout = ReadAsync(process.StandardOutput, command.MaxOutputChars, drain.Token);
        var stderr = ReadAsync(process.StandardError, 64 * 1024, drain.Token);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var stdin = WriteInputAsync(process.StandardInput, command.StandardInput, cts.Token);
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            await stdin.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // already exited
            }

            drain.Cancel();
            ct.ThrowIfCancellationRequested();
            return new ToolResult(-1, "", $"timed out after {timeout.TotalSeconds:0}s", true);
        }

        // It has exited, but a program it started may still hold the pipes open: read for a little longer, then give up.
        var exit = process.ExitCode;
        var both = Task.WhenAll(stdout, stderr);
        if (await Task.WhenAny(both, Task.Delay(DrainTimeout, CancellationToken.None)).ConfigureAwait(false) != both)
        {
            drain.Cancel();
            logger?.LogWarning("{Program} exited with code {Exit}, but a program it started still holds its output open; stopped reading after {Seconds}s",
                Path.GetFileName(command.FileName), exit, DrainTimeout.TotalSeconds);
            return new ToolResult(exit, "", $"exited with code {exit}, but a program it started still holds its output, so its output was given up after {DrainTimeout.TotalSeconds:0}s", false, OutputAbandoned: true);
        }

        return new ToolResult(exit, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false), false);
    }

    /// <summary>Writes the input (UTF-8, no byte order mark) while the output is being read, so neither side can block the other, then closes it.</summary>
    private static async Task WriteInputAsync(StreamWriter writer, string? text, CancellationToken ct)
    {
        try
        {
            if (text is not null)
            {
                await writer.BaseStream.WriteAsync(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text), ct).ConfigureAwait(false);
                await writer.BaseStream.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The program exited without reading it all, or was stopped: its exit code says how that went.
        }
        finally
        {
            try
            {
                writer.Close();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>Reads to the end so the child never blocks on a full pipe, keeping only the first <paramref name="max"/> characters.</summary>
    private static async Task<string> ReadAsync(StreamReader reader, int max, CancellationToken ct)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
            {
                if (text.Length < max)
                {
                    text.Append(buffer, 0, Math.Min(read, max - text.Length));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The process was killed, or its output given up; what was read so far is all there is.
        }

        return text.ToString();
    }
}
