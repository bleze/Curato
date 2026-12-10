namespace Curato.Api;

/// <summary>
/// Wakes <see cref="GeocodeWarmupBackgroundService"/>. Raised by the library
/// view, the only place place names are ever shown, so the warmup runs while
/// someone is using Curato and never on a timer: a timer would open the
/// library database on the photo disks every pass and keep them from ever
/// spinning down on a NAS. Requests coalesce: any number of them while a
/// pass is running (or before it starts) cause exactly one more pass.
/// </summary>
public sealed class GeocodeWarmupSignal
{
    private readonly SemaphoreSlim _pending = new(0, 1);

    public void Request()
    {
        try
        {
            _pending.Release();
        }
        catch (SemaphoreFullException)
        {
            // A pass is already pending.
        }
    }

    public Task WaitAsync(CancellationToken cancellationToken) => _pending.WaitAsync(cancellationToken);
}
