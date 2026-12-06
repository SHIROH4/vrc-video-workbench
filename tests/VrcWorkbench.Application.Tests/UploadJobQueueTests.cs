using System.Collections.Concurrent;
using VrcWorkbench.Application;
using VrcWorkbench.Domain.Jobs;
using VrcWorkbench.Domain.Media;
using Xunit;

namespace VrcWorkbench.Application.Tests;

public sealed class UploadJobQueueTests
{
    [Fact]
    public async Task Enqueue_persists_then_runs_pipeline()
    {
        var repository = new MemoryJobRepository();
        var pipeline = new CompletingPipeline(repository);
        await using var queue = new UploadJobQueue(repository, pipeline, workerCount: 1);
        await queue.StartAsync().ConfigureAwait(false);
        var id = await queue.EnqueueAsync(MediaSource.FromHttpUrl("https://example.com/video")).ConfigureAwait(false);
        await pipeline.Completed.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        Assert.Equal(JobState.Completed, (await repository.GetAsync(id, default).ConfigureAwait(false))!.State);
    }

    [Fact]
    public async Task Rejects_enqueue_before_start()
    {
        await using var queue = new UploadJobQueue(new MemoryJobRepository(), new NoopPipeline());
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync(MediaSource.FromLocalFile("video.mp4"))).ConfigureAwait(false);
    }

    private sealed class MemoryJobRepository : IJobRepository
    {
        private readonly ConcurrentDictionary<Guid, UploadJob> _jobs = new();
        public Task AddAsync(UploadJob job, CancellationToken cancellationToken) { _jobs[job.Id] = job; return Task.CompletedTask; }
        public Task<UploadJob?> GetAsync(Guid id, CancellationToken cancellationToken) { _jobs.TryGetValue(id, out var job); return Task.FromResult(job); }
        public Task SaveAsync(UploadJob job, CancellationToken cancellationToken) { _jobs[job.Id] = job; return Task.CompletedTask; }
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
}
