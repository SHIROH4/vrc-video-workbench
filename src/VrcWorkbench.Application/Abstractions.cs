using VrcWorkbench.Domain.Jobs;
using VrcWorkbench.Domain.Media;
using VrcWorkbench.Domain.Storage;

namespace VrcWorkbench.Application;

public sealed record ResolvedMedia(MediaMetadata Metadata, string? DirectMediaUrl = null);
public sealed record ProcessedMedia(string FilePath, MediaMetadata Metadata, bool WasTranscoded);
public sealed record UploadReceipt(ObjectKey Key, Uri PlaybackUrl, DateTimeOffset? ExpiresAt);
public sealed record TransferProgress(long BytesTransferred, long? TotalBytes);

public interface IJobRepository
{
    Task AddAsync(UploadJob job, CancellationToken cancellationToken);
    Task<UploadJob?> GetAsync(Guid id, CancellationToken cancellationToken);
    Task SaveAsync(UploadJob job, CancellationToken cancellationToken);
    Task<IReadOnlyList<UploadJob>> GetUnfinishedAsync(CancellationToken cancellationToken);
}

public interface ICredentialStore
{
    void Write(string target, string secret);
    string? Read(string target);
    void Delete(string target);
}

public interface IMediaResolver
{
    Task<ResolvedMedia> ResolveAsync(MediaSource source, VideoQuality quality,
        IProgress<double>? progress, CancellationToken cancellationToken);
    Task<string> DownloadAsync(ResolvedMedia media, string destinationDirectory,
        IProgress<double>? progress, CancellationToken cancellationToken);
}

public interface IMediaProcessor
{
    Task<MediaMetadata> ProbeAsync(string path, CancellationToken cancellationToken);
    Task<ProcessedMedia> ProcessAsync(string path, TranscodeProfile profile,
        IProgress<double>? progress, CancellationToken cancellationToken);
}

public interface IObjectStorageProvider
{
    Task<UploadReceipt> UploadAsync(string path, UploadTarget target,
        IProgress<TransferProgress>? progress, CancellationToken cancellationToken);
}

public interface IUploadPipeline
{
    Task ExecuteAsync(UploadJob job, CancellationToken cancellationToken);
}

public interface IJobQueue : IAsyncDisposable
{
    Task StartAsync(CancellationToken cancellationToken = default);
    Task<Guid> EnqueueAsync(MediaSource source, CancellationToken cancellationToken = default);
    Task<bool> CancelAsync(Guid jobId, CancellationToken cancellationToken = default);
}
