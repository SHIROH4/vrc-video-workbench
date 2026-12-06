using VrcWorkbench.Domain.Jobs;
using VrcWorkbench.Domain.Media;
using Xunit;

namespace VrcWorkbench.Application.Tests;

public sealed class JobRecoveryServiceTests
{
    [Fact]
    public async Task Recovers_interrupted_jobs_and_preserves_queued_work()
    {
        var repository = new MemoryJobRepository();
        var queued = UploadJob.Create(MediaSource.FromLocalFile("queued.mp4"));
        var interrupted = UploadJob.Create(MediaSource.FromHttpUrl("https://example.com/video"));
        interrupted.TransitionTo(JobState.Resolving);
        await repository.AddAsync(queued, default);
        await repository.AddAsync(interrupted, default);

        var recoveredCount = await new JobRecoveryService(repository).RecoverAsync();

        Assert.Equal(1, recoveredCount);
        Assert.Equal(JobState.Queued, (await repository.GetAsync(queued.Id, default))!.State);
        var restored = (await repository.GetAsync(interrupted.Id, default))!;
        Assert.Equal(JobState.NeedsAttention, restored.State);
        Assert.Equal("job.interrupted", restored.ErrorCode);
        restored.TransitionTo(JobState.Queued);
        Assert.Equal(JobState.Queued, restored.State);
    }

    private sealed class MemoryJobRepository : IJobRepository
    {
        private readonly Dictionary<Guid, UploadJob> _jobs = [];
        public Task AddAsync(UploadJob job, CancellationToken cancellationToken) { _jobs[job.Id] = job; return Task.CompletedTask; }
        public Task<UploadJob?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(_jobs.GetValueOrDefault(id));
        public Task SaveAsync(UploadJob job, CancellationToken cancellationToken) { _jobs[job.Id] = job; return Task.CompletedTask; }
        public Task<IReadOnlyList<UploadJob>> GetUnfinishedAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<UploadJob>>(_jobs.Values.Where(job => job.State is not JobState.Completed and not JobState.Failed and not JobState.Canceled).ToArray());
    }
}
