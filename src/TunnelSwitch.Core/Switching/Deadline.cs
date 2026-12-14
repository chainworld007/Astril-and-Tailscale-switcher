namespace TunnelSwitch.Core.Switching;

/// <summary>A step timeout that stops counting while the machine sleeps.</summary>
internal sealed class Deadline : IDisposable
{
    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _cts;
    private DateTimeOffset _due;
    private DateTimeOffset? _pausedAt;

    public Deadline(TimeProvider time, TimeSpan timeout)
    {
        _time = time;
        _due = time.GetUtcNow() + timeout;
        _cts = new CancellationTokenSource(timeout, time);
    }

    public CancellationToken Token => _cts.Token;

    public bool Expired
    {
        get
        {
            lock (_gate)
            {
                return _pausedAt is null && (_cts.IsCancellationRequested || _time.GetUtcNow() >= _due);
            }
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (_pausedAt is not null || _cts.IsCancellationRequested)
            {
                return;
            }

            _pausedAt = _time.GetUtcNow();
            _cts.CancelAfter(System.Threading.Timeout.InfiniteTimeSpan);
        }
    }

    public void Resume(TimeSpan grace)
    {
        lock (_gate)
        {
            if (_pausedAt is not { } pausedAt || _cts.IsCancellationRequested)
            {
                return;
            }

            var remaining = _due - pausedAt;
            if (remaining < TimeSpan.Zero)
            {
                remaining = TimeSpan.Zero;
            }

            remaining += grace;
            _due = _time.GetUtcNow() + remaining;
            _pausedAt = null;
            _cts.CancelAfter(remaining);
        }
    }

    public void Dispose() => _cts.Dispose();
}
