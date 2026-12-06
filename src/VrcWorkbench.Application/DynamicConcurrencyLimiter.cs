namespace VrcWorkbench.Application;

public sealed class DynamicConcurrencyLimiter(int limit)
{
    private readonly object _sync = new();
    private TaskCompletionSource _changed = NewSignal();
    private int _limit = Math.Clamp(limit, 1, 4);
    private int _active;

    public int Limit
    {
        get { lock (_sync) return _limit; }
        set
        {
            lock (_sync)
            {
                _limit = Math.Clamp(value, 1, 4);
                Pulse();
            }
        }
    }

    public async ValueTask<IDisposable> AcquireAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task wait;
            lock (_sync)
            {
                if (_active < _limit)
                {
                    _active++;
                    return new Lease(this);
                }
                wait = _changed.Task;
            }
            await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void Release()
    {
        lock (_sync)
        {
            _active--;
            Pulse();
        }
    }

    private void Pulse()
    {
        var previous = _changed;
        _changed = NewSignal();
        previous.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Lease(DynamicConcurrencyLimiter owner) : IDisposable
    {
        private DynamicConcurrencyLimiter? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
    }
}
