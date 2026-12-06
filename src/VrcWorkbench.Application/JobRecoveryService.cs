using VrcWorkbench.Domain.Jobs;

namespace VrcWorkbench.Application;

public sealed class JobRecoveryService(IJobRepository repository)
{
    public async Task<int> RecoverAsync(CancellationToken cancellationToken = default)
    {
        var unfinished = await repository.GetUnfinishedAsync(cancellationToken).ConfigureAwait(false);
        var updated = 0;
        foreach (var job in unfinished)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (job.State == JobState.Queued) continue;
            if (job.State == JobState.CancelRequested) job.TransitionTo(JobState.Canceled);
            else job.TransitionTo(JobState.NeedsAttention, errorCode: "job.interrupted");
            await repository.SaveAsync(job, cancellationToken).ConfigureAwait(false);
            updated++;
        }
        return updated;
    }
}
