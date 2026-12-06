using System.Collections.Concurrent;
using VrcWorkbench.Domain.Jobs;
using VrcWorkbench.Domain.Media;
using Xunit;

namespace VrcWorkbench.Application.Tests;

public sealed class UploadJobQueueTests
{
    [Fact]
    public async Task DynamicLimiter_enforces_and_updates_concurrency_at_runtime()
    {
        var limiter = new DynamicConcurrencyLimiter(2);
        using var first = await limiter.AcquireAsync();
        using var second = await limiter.AcquireAsync();
        var waiting = limiter.AcquireAsync().AsTask();
        Assert.False(waiting.IsCompleted);

        limiter.Limit = 1;
        first.Dispose();
        Assert.False(waiting.IsCompleted);
        second.Dispose();
        using var third = await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, limiter.Limit);
    }

    [Fact]
    public async Task Enqueue_persists_then_runs_pipeline()
    {
        var repository = new MemoryJobRepository();
        var pipeline = new CompletingPipeline(repository);
        await using var queue = new UploadJobQueue(repository, pipeline, workerCount: 1);
        await queue.StartAsync();
        var id = await queue.EnqueueAsync(MediaSource.FromHttpUrl("https://example.com/video"));
        await pipeline.Completed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(JobState.Completed, (await repository.GetAsync(id, default))!.State);
    }

    [Fact]
    public async Task Rejects_enqueue_before_start()
    {
        await using var queue = new UploadJobQueue(new MemoryJobRepository(), new NoopPipeline());
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync(MediaSource.FromLocalFile("video.mp4")));
    }

    [Fact]
    public async Task Bounded_queue_applies_backpressure_when_worker_and_capacity_are_full()
    {
        var repository = new MemoryJobRepository();
        var pipeline = new BlockingPipeline();
        await using var queue = new UploadJobQueue(repository, pipeline, workerCount: 1, capacity: 1);
        await queue.StartAsync();
        await queue.EnqueueAsync(MediaSource.FromLocalFile("first.mp4"));
        await pipeline.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await queue.EnqueueAsync(MediaSource.FromLocalFile("second.mp4"));
        var third = queue.EnqueueAsync(MediaSource.FromLocalFile("third.mp4"));

        Assert.False(third.IsCompleted);
        pipeline.Release.SetResult();
        await third.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Cancel_running_job_persists_canceled_state()
    {
        var repository = new MemoryJobRepository();
        var pipeline = new CancellablePipeline();
        await using var queue = new UploadJobQueue(repository, pipeline, workerCount: 1);
        await queue.StartAsync();
        var jobId = await queue.EnqueueAsync(MediaSource.FromLocalFile("cancel-me.mp4"));
        await pipeline.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(await queue.CancelAsync(jobId));
        await pipeline.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while ((await repository.GetAsync(jobId, default))!.State != JobState.Canceled && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(10);
        Assert.Equal(JobState.Canceled, (await repository.GetAsync(jobId, default))!.State);
    }

    private sealed class MemoryJobRepository : IJobRepository
    {
        private readonly ConcurrentDictionary<Guid, UploadJob> _jobs = new();
        public Task AddAsync(UploadJob job, CancellationToken cancellationToken) { _jobs[job.Id] = job; return Task.CompletedTask; }
        public Task<UploadJob?> GetAsync(Guid id, CancellationToken cancellationToken) { _jobs.TryGetValue(id, out var job); return Task.FromResult(job); }
        public Task SaveAsync(UploadJob job, CancellationToken cancellationToken) { _jobs[job.Id] = job; return Task.CompletedTask; }
        public Task<IReadOnlyList<UploadJob>> GetUnfinishedAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<UploadJob>>(_jobs.Values.Where(job => job.State is not JobState.Completed and not JobState.Failed and not JobState.Canceled).ToArray());
    }

    private sealed class CompletingPipeline(MemoryJobRepository repository) : IUploadPipeline
    {
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task ExecuteAsync(UploadJob job, CancellationToken cancellationToken)
        {
            job.TransitionTo(JobState.Probing);
            job.TransitionTo(JobState.Uploading);
            job.TransitionTo(JobState.Completed);
            await repository.SaveAsync(job, cancellationToken).ConfigureAwait(false);
            Completed.SetResult();
        }
    }

    private sealed class NoopPipeline : IUploadPipeline
    {
        public Task ExecuteAsync(UploadJob job, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class BlockingPipeline : IUploadPipeline
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ExecuteAsync(UploadJob job, CancellationToken cancellationToken)
        {
            if (!Started.Task.IsCompleted)
            {
                Started.SetResult();
                await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            job.TransitionTo(JobState.Probing);
            job.TransitionTo(JobState.Completed);
        }
    }

    private sealed class CancellablePipeline : IUploadPipeline
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ExecuteAsync(UploadJob job, CancellationToken cancellationToken)
        {
            job.TransitionTo(JobState.Probing);
            Started.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false); }
            finally { Stopped.TrySetResult(); }
        }
    }
}
