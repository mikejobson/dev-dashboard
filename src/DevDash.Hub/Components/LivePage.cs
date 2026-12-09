using DevDash.Hub.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace DevDash.Hub.Components;

/// <summary>
/// Base for pages that refresh themselves when a snapshot or GitHub poll lands. The re-render travels
/// to the browser over the Blazor circuit's SignalR connection.
/// </summary>
public abstract class LivePage : ComponentBase, IDisposable
{
    private int _reloadQueued;
    private bool _disposed;
    private Timer? _ticker;
    private Func<bool>? _tickWhile;

    [Inject] protected DashboardNotifier Notifier { get; set; } = default!;

    [Inject] protected TimeProvider Time { get; set; } = default!;

    [Inject] private ILogger<LivePage> Log { get; set; } = default!;

    /// <summary>Where a failed refresh is reported, for the layout to show. Absent outside MainLayout (a test rendering a page on its own).</summary>
    [CascadingParameter] public LiveStatus? Live { get; set; }

    protected bool Loaded { get; private set; }

    protected DateTimeOffset Now => Time.GetUtcNow();

    protected abstract Task LoadAsync();

    protected override async Task OnInitializedAsync()
    {
        Notifier.Changed += OnChanged;
        await LoadAsync();
        Loaded = true;
    }

    protected async Task ReloadAsync()
    {
        await LoadAsync();
        StateHasChanged();
    }

    /// <summary>
    /// Re-renders once a second for as long as <paramref name="condition"/> holds, for text that counts
    /// ("Refreshed 3 s ago"). Call it again whenever the condition may have become true; it stops itself.
    /// </summary>
    protected void TickWhile(Func<bool> condition)
    {
        _tickWhile = condition;
        if (_ticker is null && !_disposed && condition())
        {
            _ticker = new Timer(_ => OnTick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }
    }

    private void OnTick()
    {
        try
        {
            _ = InvokeAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (_tickWhile?.Invoke() != true)
                {
                    _ticker?.Dispose();
                    _ticker = null;
                }

                StateHasChanged();
            });
        }
        catch (Exception)
        {
            // The circuit went away between ticks.
        }
    }

    private void OnChanged(DashboardChange change)
    {
        // Coalesce bursts (several agents, or a snapshot and a poll together) into one reload.
        if (_disposed || Interlocked.Exchange(ref _reloadQueued, 1) == 1)
        {
            return;
        }

        _ = InvokeAsync(async () =>
        {
            await Task.Delay(200);
            Interlocked.Exchange(ref _reloadQueued, 0);
            await RefreshAsync();
        });
    }

    /// <summary>
    /// Loads again after a change, or when "Try again" is pressed. A page or circuit that has gone away is nothing to
    /// report; anything else is logged and shown, and the page keeps what it last loaded.
    /// </summary>
    internal async Task RefreshAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await LoadAsync();
            StateHasChanged();
            Live?.Clear();
        }
        catch (Exception ex) when (_disposed || IsDisconnect(ex))
        {
            // The circuit went away mid-refresh; nothing to update.
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "Refreshing {Page} failed", GetType().Name);
            Live?.Fail(Now, ex.Message, RefreshAsync);
            try
            {
                StateHasChanged();
            }
            catch (Exception again) when (IsDisconnect(again) || again is InvalidOperationException)
            {
                // Nothing to draw on.
            }
        }
    }

    /// <summary>What a refresh throws when the browser or the circuit has gone, rather than because loading failed.</summary>
    internal static bool IsDisconnect(Exception ex) =>
        ex is JSDisconnectedException or ObjectDisposedException or TaskCanceledException or OperationCanceledException;

    public void Dispose()
    {
        _disposed = true;
        _ticker?.Dispose();
        Notifier.Changed -= OnChanged;
        GC.SuppressFinalize(this);
    }
}
