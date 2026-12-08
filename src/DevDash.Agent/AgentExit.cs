using DevDash.Agent.Updates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace DevDash.Agent;

/// <summary>How the long-running agent starts and ends: its own configuration file, and the exit code a service manager acts on.</summary>
public static class AgentExit
{
    /// <summary>EX_CONFIG: the configuration cannot be read. Non-zero, so it is logged as a failure.</summary>
    public const int ConfigError = 78;

    /// <summary>The host stopped by itself (a background loop failed), not because it was asked to: start it again.</summary>
    public const int Failed = 1;

    /// <summary>
    /// Adds <paramref name="file"/> (the user's <c>agent.json</c>) to the configuration. Returns a message for the
    /// user when it is there but cannot be read: malformed JSON, or a file the agent may not open. Configuration is
    /// loaded as it is added, so this is where a hand-edit gone wrong surfaces, before any logging is set up.
    /// </summary>
    public static string? AddUserConfig(IConfigurationBuilder configuration, string file)
    {
        try
        {
            configuration.AddJsonFile(file, optional: true, reloadOnChange: false);
            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            var detail = ex.InnerException?.Message ?? ex.Message;
            return $"devdash-agent cannot read its configuration file {file}: {detail} Fix or remove the file, then start the agent again.";
        }
    }

    /// <summary>
    /// The exit code of <c>run</c>. <see cref="RestartSignal.ExitCode"/> after an update or a roll back;
    /// <see cref="Failed"/> when some background loop ended with an exception (the host then stops itself, and a
    /// zero would tell the Windows scheduled task, which restarts only on failure, that all is well); 0 after a
    /// stop that was asked for.
    /// </summary>
    public static int Code(bool restartRequested, IEnumerable<IHostedService> services)
    {
        if (restartRequested)
        {
            return RestartSignal.ExitCode;
        }

        return services.OfType<BackgroundService>().Any(s => s.ExecuteTask is { IsFaulted: true }) ? Failed : 0;
    }
}
