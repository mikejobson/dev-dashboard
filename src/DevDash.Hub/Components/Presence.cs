using DevDash.Hub.Services;

namespace DevDash.Hub.Components;

/// <summary>
/// How a machine's data is labelled when its agent has stopped reporting (PLAN.md §30): what is shown is its last
/// scan, so the words say so beside its name ("offline · seen 3d ago") and its rows are muted. A grey dot alone
/// was the only cue before, and a machine that had been off for days looked live.
/// </summary>
public static class Presence
{
    /// <summary>"offline · seen 3d ago", or null while the machine is online.</summary>
    public static string? Offline(SnapshotStore snapshots, MachineView? machine, DateTimeOffset now) =>
        machine is null || snapshots.IsOnline(machine) ? null : $"offline · seen {Fmt.Ago(machine.LastSeenAt, now)}";

    /// <summary>The same, for a machine named only by its id (a finding, an action).</summary>
    public static string? Offline(SnapshotStore snapshots, string? machineId, DateTimeOffset now) =>
        machineId is null ? null : Offline(snapshots, snapshots.Get(machineId), now);

    /// <summary>"offline" for a row of an offline machine, so the stylesheet mutes it; empty otherwise.</summary>
    public static string RowClass(SnapshotStore snapshots, MachineView? machine) =>
        machine is not null && !snapshots.IsOnline(machine) ? "offline" : "";

    /// <summary>The tooltip: when the data is from.</summary>
    public static string Title(MachineView machine) =>
        $"This machine's agent last reported at {Fmt.Date(machine.LastSeenAt)}. What is shown is from then.";
}
