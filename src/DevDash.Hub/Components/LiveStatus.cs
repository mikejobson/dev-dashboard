namespace DevDash.Hub.Components;

/// <summary>
/// Whether the page on screen could refresh itself the last time the dashboard changed. MainLayout owns one per
/// circuit and hands it to the page (a cascading value); <see cref="LivePage"/> reports to it, and the layout shows
/// "could not refresh" above the page while the last try failed. Before, a failed refresh was swallowed and the
/// page silently stopped updating.
/// </summary>
public sealed class LiveStatus
{
    /// <summary>When the last refresh failed; null when it worked.</summary>
    public DateTimeOffset? FailedAt { get; private set; }

    public string? Error { get; private set; }

    /// <summary>Tries the page's refresh again. Set while <see cref="Error"/> is.</summary>
    public Func<Task>? Retry { get; private set; }

    public event Action? Changed;

    public void Fail(DateTimeOffset at, string error, Func<Task> retry)
    {
        (FailedAt, Error, Retry) = (at, error, retry);
        Changed?.Invoke();
    }

    public void Clear()
    {
        if (Error is null)
        {
            return;
        }

        (FailedAt, Error, Retry) = (null, null, null);
        Changed?.Invoke();
    }
}
