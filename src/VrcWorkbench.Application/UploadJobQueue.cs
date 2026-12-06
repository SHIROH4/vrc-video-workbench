using System.Collections.Concurrent;
using System.Threading.Channels;
using VrcWorkbench.Domain.Jobs;
using VrcWorkbench.Domain.Media;

namespace VrcWorkbench.Application;

public sealed class UploadJobQueue : IJobQueue
{
    private readonly IJobRepository _repository;
    private readonly IUploadPipeline _pipeline;
    private readonly Channel<Guid> _channel;
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _running = new();
    private readonly int _workerCount;
    private readonly object _startLock = new();
    private CancellationTokenSource? _shutdown;
    private Task[] _workers = [];

    public UploadJobQueue(IJobRepository repository, IUploadPipeline pipeline, int workerCount = 2, int capacity = 32)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(pipeline);
        if (workerCount < 1) throw new ArgumentOutOfRangeException(nameof(workerCount));
        if (capacity < workerCount) throw new ArgumentOutOfRangeException(nameof(capacity));
        _repository = repository;
        _pipeline = pipeline;
        _workerCount = workerCount;
        _channel = Channel.CreateBounded<Guid>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = workerCount == 1,
            SingleWriter = false
        });
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_startLock)
        {
            if (_shutdown is not null) return Task.CompletedTask;
            _shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _workers = Enumerable.Range(0, _workerCount).Select(_ => WorkerAsync(_shutdown.Token)).ToArray();
        }
        return Task.CompletedTask;
    }

    public async Task<Guid> EnqueueAsync(MediaSource source, CancellationToken cancellationToken = default)
    {
        if (_shutdown is null) throw new InvalidOperationException("Start the queue before adding jobs.");
        var job = UploadJob.Create(source);
        await _repository.AddAsync(job, cancellationToken).ConfigureAwait(false);
        try
        {
            await _channel.Writer.WriteAsync(job.Id, cancellationToken).ConfigureAwait(false);
            return job.Id;
        }
        catch
        {
            job.TransitionTo(JobState.Canceled);
            await _repository.SaveAsync(job, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<bool> CancelAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var job = await _repository.GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is null || job.State is JobState.Completed or JobState.Canceled or JobState.Failed) return false;

        if (job.State != JobState.CancelRequested)
        {
            job.TransitionTo(JobState.CancelRequested);
            await _repository.SaveAsync(job, cancellationToken).ConfigureAwait(false);
        }
        if (_running.TryGetValue(jobId, out var cancellation)) cancellation.Cancel();
        return true;
    }

    private async Task WorkerAsync(CancellationToken shutdownToken)
    {
        try
        {
            await foreach (var jobId in _channel.Reader.ReadAllAsync(shutdownToken).ConfigureAwait(false))
            {
                var job = await _repository.GetAsync(jobId, shutdownToken).ConfigureAwait(false);
                if (job is null || job.State != JobState.Queued) continue;

                using var jobCancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
                if (!_running.TryAdd(jobId, jobCancellation)) continue;
                try
                {
                    await _pipeline.ExecuteAsync(job, jobCancellation.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (jobCancellation.IsCancellationRequested)
                {
                    if (job.State == JobState.CancelRequested) job.TransitionTo(JobState.Canceled);
                    else if (job.State != JobState.Canceled && job.State != JobState.Completed)
                        job.TransitionTo(JobState.CancelRequested);
                    if (job.State == JobState.CancelRequested) job.TransitionTo(JobState.Canceled);
                    await _repository.SaveAsync(job, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    if (job.State != JobState.Completed && job.State != JobState.Canceled && job.State != JobState.Failed)
                    {
                        job.TransitionTo(JobState.Failed, errorCode: "job.pipeline.failed");
                        await _repository.SaveAsync(job, CancellationToken.None).ConfigureAwait(false);
                    }
                }
                finally { _running.TryRemove(jobId, out _); }
            }
        }
        catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_shutdown is null) return;
        _channel.Writer.TryComplete();
        _shutdown.Cancel();
        foreach (var source in _running.Values) source.Cancel();
        try { await Task.WhenAll(_workers).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        _shutdown.Dispose();
    }
}
