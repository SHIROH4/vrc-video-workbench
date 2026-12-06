using VrcWorkbench.Domain.Media;

namespace VrcWorkbench.Domain.Jobs;

public enum JobState { Queued, Resolving, Downloading, Probing, Transcoding, Uploading, Completed, CancelRequested, Canceled, Failed, NeedsAttention }

public sealed class UploadJob
{
    private static readonly IReadOnlyDictionary<JobState, HashSet<JobState>> Allowed = new Dictionary<JobState, HashSet<JobState>>
    {
        [JobState.Queued] = [JobState.Resolving, JobState.Probing, JobState.CancelRequested, JobState.Canceled],
        [JobState.Resolving] = [JobState.Downloading, JobState.Failed, JobState.NeedsAttention, JobState.CancelRequested],
        [JobState.Downloading] = [JobState.Probing, JobState.Failed, JobState.NeedsAttention, JobState.CancelRequested],
        [JobState.Probing] = [JobState.Transcoding, JobState.Uploading, JobState.Completed, JobState.Failed, JobState.NeedsAttention, JobState.CancelRequested],
        [JobState.Transcoding] = [JobState.Uploading, JobState.Failed, JobState.NeedsAttention, JobState.CancelRequested],
        [JobState.Uploading] = [JobState.Completed, JobState.Failed, JobState.NeedsAttention, JobState.CancelRequested],
        [JobState.CancelRequested] = [JobState.Canceled, JobState.Failed],
        [JobState.Failed] = [JobState.Queued],
        [JobState.NeedsAttention] = [JobState.Queued, JobState.Canceled],
        [JobState.Canceled] = [JobState.Queued],
        [JobState.Completed] = []
    };

    private UploadJob(Guid id, MediaSource source, DateTimeOffset now) { Id = id; Source = source; CreatedAt = UpdatedAt = now; }
    public Guid Id { get; }
    public MediaSource Source { get; }
    public JobState State { get; private set; } = JobState.Queued;
    public DateTimeOffset CreatedAt { get; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public string? ErrorCode { get; private set; }

    public static UploadJob Create(MediaSource source, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new UploadJob(Guid.NewGuid(), source, now ?? DateTimeOffset.UtcNow);
    }

    public static UploadJob Restore(Guid id, MediaSource source, JobState state,
        DateTimeOffset createdAt, DateTimeOffset updatedAt, string? errorCode)
    {
        if (id == Guid.Empty) throw new ArgumentException("Job ID cannot be empty.", nameof(id));
        if (!Enum.IsDefined(state)) throw new ArgumentOutOfRangeException(nameof(state));
        var job = new UploadJob(id, source, createdAt) { State = state, UpdatedAt = updatedAt, ErrorCode = errorCode };
        return job;
    }

    public void TransitionTo(JobState next, DateTimeOffset? now = null, string? errorCode = null)
    {
        if (!Allowed[State].Contains(next)) throw new InvalidJobTransitionException(State, next);
        if (next == JobState.Failed && string.IsNullOrWhiteSpace(errorCode)) throw new ArgumentException("Failure requires a stable error code.", nameof(errorCode));
        State = next;
        ErrorCode = next is JobState.Failed or JobState.NeedsAttention ? errorCode : null;
        UpdatedAt = now ?? DateTimeOffset.UtcNow;
    }
}

public sealed class InvalidJobTransitionException(JobState current, JobState requested) : InvalidOperationException($"Cannot transition a job from {current} to {requested}.")
{
    public JobState Current { get; } = current;
    public JobState Requested { get; } = requested;
}
