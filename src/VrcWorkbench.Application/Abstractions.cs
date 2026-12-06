using VrcWorkbench.Domain.Jobs;
using VrcWorkbench.Domain.Media;
using VrcWorkbench.Domain.Storage;

namespace VrcWorkbench.Application;

public sealed record ResolvedMedia(MediaSource Source, VideoQuality Quality, MediaMetadata Metadata,
    int? MaximumAvailableHeight, IReadOnlyList<int> AvailableHeights);
public sealed record UserPreferences(VideoQuality Quality = VideoQuality.P1080, int MaxConcurrentDownloads = 2)
{
    public string CosBucket { get; init; } = string.Empty;
    public string CosRegion { get; init; } = string.Empty;
    public string CosKeyPrefix { get; init; } = "vrc-video-workbench";
    public int SignedUrlHours { get; init; } = 24;

    public UserPreferences EnsureValid() => this with
    {
        Quality = Enum.IsDefined(Quality) ? Quality : VideoQuality.P1080,
        MaxConcurrentDownloads = Math.Clamp(MaxConcurrentDownloads, 1, 4),
        CosBucket = CosBucket?.Trim() ?? string.Empty,
        CosRegion = CosRegion?.Trim() ?? string.Empty,
        CosKeyPrefix = (CosKeyPrefix?.Trim('/') ?? string.Empty).Replace('\\', '/'),
        SignedUrlHours = Math.Clamp(SignedUrlHours, 1, 168)
    };
}

public sealed record StoredCosObject(ObjectKey Key, long SizeBytes, DateTimeOffset? LastModified);
public sealed record MediaTaskSnapshot(Guid Id, DateTimeOffset CreatedAt, string Name, string Source,
    string SourceType, string State, string Detail, string? MediaSummary, string? OutputFilePath,
    int ProgressPercent, VideoQuality Quality, string? RemoteObjectKey, string? ShareUrl, string? ShareUrlExpiresAt);
public sealed record ProcessedMedia(string FilePath, MediaMetadata Metadata, bool WasTranscoded);
public sealed record MediaStreamInfo(int Index, string CodecType, string? CodecName,
    int? Width = null, int? Height = null, string? PixelFormat = null,
    string? AverageFrameRate = null, string? RealFrameRate = null,
    int? SampleRate = null, int? Channels = null);
public sealed record MediaProbeResult(string FilePath, MediaMetadata Metadata,
    string? FormatName, string? MajorBrand, string? PixelFormat,
    string? AverageFrameRate, string? RealFrameRate,
    bool HasVideo, bool HasAudio, bool IsCompatible,
    IReadOnlyList<MediaStreamInfo> Streams);
public sealed record UploadReceipt(ObjectKey Key, Uri PlaybackUrl, DateTimeOffset? ExpiresAt);
public sealed record TransferProgress(long BytesTransferred, long? TotalBytes);
public sealed record ExternalProcessRequest(string ExecutablePath, IReadOnlyList<string> Arguments,
    TimeSpan Timeout, string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string?>? EnvironmentVariables = null,
    IProgress<string>? StandardOutputProgress = null);
public sealed record ExternalProcessResult(int ExitCode, string StandardOutput, string StandardError, TimeSpan Duration);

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

public interface IUserPreferencesStore
{
    UserPreferences Load();
    void Save(UserPreferences preferences);
}

public interface IMediaTaskStore
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(MediaTaskSnapshot task, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MediaTaskSnapshot>> GetAllAsync(CancellationToken cancellationToken = default);
    Task DeleteAsync(Guid taskId, CancellationToken cancellationToken = default);
}

public interface IMediaProcessor
{
    Task<MediaMetadata> ProbeAsync(string path, CancellationToken cancellationToken);
    Task<MediaProbeResult> ProbeDetailedAsync(string path, CancellationToken cancellationToken);
    Task<ProcessedMedia> ProcessAsync(string path, TranscodeProfile profile,
        IProgress<double>? progress, CancellationToken cancellationToken, MediaProbeResult? sourceProbe = null);
}

public interface IExternalProcessRunner
{
    Task<ExternalProcessResult> RunAsync(ExternalProcessRequest request, CancellationToken cancellationToken = default);
}

public interface IMediaToolLocator
{
    Task<string?> GetExecutablePathAsync(string toolId, CancellationToken cancellationToken = default);
}

public interface IObjectStorageProvider
{
    Task<UploadReceipt> UploadAsync(string path, UploadTarget target,
        IProgress<TransferProgress>? progress, CancellationToken cancellationToken, TimeSpan? playbackLinkLifetime = null);
    Task ValidateConnectionAsync(UploadTarget target, CancellationToken cancellationToken);
    Task<IReadOnlyList<StoredCosObject>> ListObjectsAsync(UploadTarget target, int maxItems, CancellationToken cancellationToken);
    Task<Uri> CreatePlaybackUrlAsync(UploadTarget target, ObjectKey key, TimeSpan lifetime, CancellationToken cancellationToken);
    Task DeleteAsync(UploadTarget target, ObjectKey key, CancellationToken cancellationToken);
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
