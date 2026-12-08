using DevDash.Contracts;
using System.Globalization;
using System.Text;

namespace DevDash.Core.Cleanup;

/// <summary>The Fix commands of one rule for one machine, as text to paste into that machine's terminal.</summary>
public sealed record MachineScript(string? MachineId, string MachineName, int FindingCount, int CommandCount, string Text);

/// <summary>
/// Turns findings into one script per machine. A script only ever holds commands meant for its own
/// machine: paths on one machine mean nothing (or something else) on another.
/// </summary>
public static class CleanupScript
{
    /// <summary>Name used for findings that are not tied to a machine (GitHub pull requests).</summary>
    public const string AnyMachine = "any machine";

    public static IReadOnlyList<MachineScript> Build(string ruleTitle, IEnumerable<Finding> findings, DateTimeOffset now)
    {
        // machine id -> (name, finding -> its Fix commands for that machine), in first-seen order.
        var machines = new List<(string? Id, string Name, List<(Finding Finding, List<FindingCommand> Commands)> Items)>();

        foreach (var finding in findings)
        {
            foreach (var command in finding.Commands.Where(c => c.Kind == CommandKind.Fix))
            {
                var id = finding.MachineIdFor(command);
                var index = machines.FindIndex(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
                if (index < 0)
                {
                    machines.Add((id, id is null ? AnyMachine : finding.MachineNameFor(command) ?? id, []));
                    index = machines.Count - 1;
                }

                var items = machines[index].Items;
                if (items.Count == 0 || !ReferenceEquals(items[^1].Finding, finding))
                {
                    items.Add((finding, []));
                }

                items[^1].Commands.Add(command);
            }
        }

        return machines
            .Select(m =>
            {
                var text = new StringBuilder();
                text.Append(CultureInfo.InvariantCulture,
                    $"# DevDash cleanup: {OneLine(ruleTitle)} on {OneLine(m.Name)}, generated {now.UtcDateTime:yyyy-MM-dd HH:mm} UTC\n");
                text.Append("# Read it before you run it. Each command stands alone; delete the ones you do not want.\n");
                var host = m.Id is null ? null : HostOf(m.Name);
                if (host is not null)
                {
                    // Paths and branch names mean something else (or nothing) on another machine.
                    text.Append(CultureInfo.InvariantCulture, $"# It only runs on {host}: anywhere else it stops before the first command.\n");
                    text.Append(GuardOpen(host)).Append('\n');
                }

                foreach (var (finding, commands) in m.Items)
                {
                    text.Append('\n').Append("# ").Append(OneLine(finding.Title)).Append('\n');
                    foreach (var command in commands)
                    {
                        text.Append(command.Command).Append('\n');
                    }
                }

                if (host is not null)
                {
                    text.Append('\n').Append(GuardClose(host)).Append('\n');
                }

                return new MachineScript(m.Id, m.Name, m.Items.Count, m.Items.Sum(i => i.Commands.Count), text.ToString());
            })
            .ToList();
    }

    /// <summary>The host name to compare with <c>hostname</c>: lower case, up to the first dot, on one line.</summary>
    private static string? HostOf(string name)
    {
        var host = OneLine(name).Trim().Split('.')[0].ToLowerInvariant();
        return host.Length == 0 ? null : host;
    }

    /// <summary>The line that opens the host check. A block, not an <c>exit</c>: pasted into a terminal, exit would close it.</summary>
    internal static string GuardOpen(string host) =>
        $"if [ \"$(hostname | cut -d. -f1 | tr '[:upper:]' '[:lower:]')\" = {AgentActions.ShellQuote(host)} ]; then";

    internal static string GuardClose(string host) =>
        $"else echo {AgentActions.ShellQuote($"This DevDash cleanup script is for {host}, not this machine. Nothing was run.")} >&2; fi";

    /// <summary>
    /// Comment text must stay on its line: a title is built from branch and folder names, and a line
    /// break in one would turn the rest of the comment into a command.
    /// </summary>
    private static string OneLine(string text) =>
        string.Concat(text.Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? ' ' : c));
}
