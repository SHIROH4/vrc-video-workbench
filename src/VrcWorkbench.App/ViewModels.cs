using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using VrcWorkbench.Application;
using VrcWorkbench.Domain.Media;
using VrcWorkbench.Domain.Storage;
using VrcWorkbench.Infrastructure;
using VrcWorkbench.Infrastructure.MediaTools;
using VrcWorkbench.Media;
using VrcWorkbench.Storage.TencentCos;

namespace VrcWorkbench.App.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    private readonly IMediaToolInstaller _toolInstaller;
    private readonly MediaToolReleaseCatalog _releaseCatalog;
    private readonly IMediaProcessor _mediaProcessor;
    private readonly IMediaResolver _mediaResolver;
    private readonly IUserPreferencesStore _preferencesStore;
    private readonly ICredentialStore _credentialStore;
    private readonly IObjectStorageProvider _objectStorageProvider;
    private readonly IMediaTaskStore _taskStore;
    private readonly MediaCacheCleanupService _cacheCleanup;
    private readonly Func<MediaToolManifest, Task<bool>> _licenseConsent;
    private CancellationTokenSource? _toolOperationCancellation;
    private readonly Dictionary<VideoTaskItem, CancellationTokenSource> _localTaskCancellations = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Task, byte> _backgroundOperations = new();
    private readonly SemaphoreSlim _transcodeGate = new(1, 1);
    private readonly SemaphoreSlim _probeGate = new(2, 2);
    private readonly DynamicConcurrencyLimiter _downloadGate;
    private readonly string _downloadsRoot;
    private bool _isShuttingDown;
    private bool _isInitialized;

    public MainWindowViewModel(IMediaToolInstaller toolInstaller, MediaToolReleaseCatalog releaseCatalog,
        IMediaProcessor mediaProcessor, IMediaResolver mediaResolver, IUserPreferencesStore preferencesStore,
        IObjectStorageProvider objectStorageProvider, ICredentialStore credentialStore, IMediaTaskStore taskStore,
        MediaCacheCleanupService cacheCleanup, string downloadsRoot,
        Func<MediaToolManifest, Task<bool>> licenseConsent)
    {
        _toolInstaller = toolInstaller;
        _releaseCatalog = releaseCatalog;
        _mediaProcessor = mediaProcessor;
        _mediaResolver = mediaResolver;
        _preferencesStore = preferencesStore;
        _objectStorageProvider = objectStorageProvider;
        _credentialStore = credentialStore;
        _taskStore = taskStore;
        _cacheCleanup = cacheCleanup;
        _downloadsRoot = downloadsRoot;
        var preferences = preferencesStore.Load().EnsureValid();
        _downloadGate = new DynamicConcurrencyLimiter(preferences.MaxConcurrentDownloads);
        _selectedQuality = QualityFor(preferences.Quality);
        _maxConcurrentDownloads = preferences.MaxConcurrentDownloads.ToString();
        _cosBucket = preferences.CosBucket;
        _cosRegion = preferences.CosRegion;
        _cosKeyPrefix = preferences.CosKeyPrefix;
        _signedUrlHours = preferences.SignedUrlHours.ToString();
        HasSavedCosCredentials = !string.IsNullOrWhiteSpace(credentialStore.Read(TencentCosStorageProvider.SecretIdTarget)) &&
            !string.IsNullOrWhiteSpace(credentialStore.Read(TencentCosStorageProvider.SecretKeyTarget));
        CosStatusMessage = HasSavedCosCredentials ? "COS 密钥已保存到 Windows 凭据管理器" : "尚未保存 COS 密钥";
        _licenseConsent = licenseConsent;
        Tools.Add(new("yt-dlp", "视频解析组件", "正在读取本机状态"));
        Tools.Add(new("ffmpeg", "媒体处理组件", "正在读取本机状态"));
        _ = RefreshToolsAsync();
    }

    [ObservableProperty] private string _currentSection = "任务队列";
    [ObservableProperty] private string _sourceUrl = string.Empty;
    [ObservableProperty] private string _statusMessage = "就绪";
    [ObservableProperty] private VideoTaskItem? _selectedTask;
    [ObservableProperty] private bool _isUpdatingTools;
    [ObservableProperty] private string _toolDiagnostics = "工具状态尚未检查";
    [ObservableProperty] private string _selectedQuality = "1080p";
    [ObservableProperty] private string _maxConcurrentDownloads = "2";
    [ObservableProperty] private string _cosBucket = string.Empty;
    [ObservableProperty] private string _cosRegion = string.Empty;
    [ObservableProperty] private string _cosKeyPrefix = "vrc-video-workbench";
    [ObservableProperty] private string _signedUrlHours = "24";
    [ObservableProperty] private string _secretIdInput = string.Empty;
    [ObservableProperty] private string _secretKeyInput = string.Empty;
    [ObservableProperty] private bool _hasSavedCosCredentials;
    [ObservableProperty] private bool _isCosBusy;
    [ObservableProperty] private string _cosStatusMessage = "COS 尚未配置";

    public ObservableCollection<VideoTaskItem> Tasks { get; } = [];
    public ObservableCollection<VideoTaskItem> Library { get; } = [];
    public ObservableCollection<CloudObjectItem> CloudObjects { get; } = [];
    public ObservableCollection<MediaToolItem> Tools { get; } = [];
    public IReadOnlyList<string> QualityOptions { get; } = ["720p", "1080p", "来源最高"];
    public IReadOnlyList<string> DownloadConcurrencyOptions { get; } = ["1", "2", "3", "4"];
    public IReadOnlyList<string> SignedUrlHoursOptions { get; } = ["1", "6", "24", "72", "168"];
    public string CloudObjectCount => $"{CloudObjects.Count} 个对象";
    public bool HasCloudObjects => CloudObjects.Count > 0;
    public string TaskCount => $"{Tasks.Count} 项任务";
    public bool HasTasks => Tasks.Count > 0;
    public bool IsTasksSection => CurrentSection == "任务队列";
    public bool IsLibrarySection => CurrentSection == "媒体库";
    public bool IsSettingsSection => CurrentSection == "设置";

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_isInitialized) return;
        _isInitialized = true;
        try
        {
            await _taskStore.InitializeAsync(cancellationToken).ConfigureAwait(true);
            var snapshots = await _taskStore.GetAllAsync(cancellationToken).ConfigureAwait(true);
            foreach (var snapshot in snapshots)
            {
                var task = RestoreTask(snapshot);
                Tasks.Add(task);
                if (WasInterrupted(snapshot.State))
                {
                    task.State = "中断待重试";
                    task.Detail = $"应用上次未正常结束；上次阶段：{snapshot.State}。可重试任务，已完成的本地输出会保留";
                    await PersistTaskAsync(task, cancellationToken).ConfigureAwait(true);
                }
                else if (!string.IsNullOrWhiteSpace(task.OutputFilePath) && !File.Exists(task.OutputFilePath) &&
                         snapshot.State is "已下载" or "已就绪")
                {
                    task.State = "需要重新处理";
                    task.Detail = "本地结果文件已不存在；重试后重新下载或处理";
                    await PersistTaskAsync(task, cancellationToken).ConfigureAwait(true);
                }
            }
            SelectedTask = Tasks.FirstOrDefault();
            RefreshCounters();
            StatusMessage = Tasks.Count == 0 ? "就绪" : $"已恢复 {Tasks.Count} 条任务记录";
        }
        catch (Exception)
        {
            StatusMessage = "无法读取本机任务历史；新任务仍可继续处理";
        }
    }

    public async Task ShutdownAsync()
    {
        if (_isShuttingDown) return;
        _isShuttingDown = true;
        _toolOperationCancellation?.Cancel();
        foreach (var cancellation in _localTaskCancellations.Values) cancellation.Cancel();
        var running = _backgroundOperations.Keys.ToArray();
        try { await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(true); }
        catch (Exception) { }
    }

    partial void OnCurrentSectionChanged(string value)
    {
        OnPropertyChanged(nameof(IsTasksSection));
        OnPropertyChanged(nameof(IsLibrarySection));
        OnPropertyChanged(nameof(IsSettingsSection));
    }

    partial void OnSelectedQualityChanged(string value) => SavePreferences();

    partial void OnMaxConcurrentDownloadsChanged(string value)
    {
        if (!int.TryParse(value, out var limit) || limit is < 1 or > 4) return;
        _downloadGate.Limit = limit;
        SavePreferences();
    }

    public async Task AddFilesAsync(IEnumerable<string> paths)
    {
        if (_isShuttingDown) return;
        foreach (var path in paths.Where(File.Exists))
        {
            if (Tasks.Count >= 200) { StatusMessage = "任务列表已达到 200 项上限，请先清理历史记录"; break; }
            var task = new VideoTaskItem(Path.GetFileName(path), path, "本地文件", "探测中", "正在读取媒体信息");
            Tasks.Insert(0, task);
            SelectedTask ??= task;
            await PersistTaskAsync(task).ConfigureAwait(true);
            StartBackgroundOperation(() => ProcessLocalFileAsync(task));
        }
        RefreshCounters();
        if (Tasks.Count > 0) StatusMessage = "文件已加入任务队列";
    }

    [RelayCommand]
    private async Task AddUrlAsync()
    {
        if (_isShuttingDown) return;
        if (Tasks.Count >= 200) { StatusMessage = "任务列表已达到 200 项上限，请先清理历史记录"; return; }
        if (!Uri.TryCreate(SourceUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            StatusMessage = "请输入有效的 HTTP 或 HTTPS 视频链接";
            return;
        }

        MediaSource source;
        try { source = MediaSource.FromHttpUrl(uri.AbsoluteUri); }
        catch (ArgumentException)
        {
            StatusMessage = "链接格式无效，请移除链接中的用户名或密码";
            return;
        }
        var task = new VideoTaskItem(uri.Host, source.Value, "在线视频", "等待中", "等待解析")
        {
            Quality = ParseQuality(SelectedQuality)
        };
        Tasks.Insert(0, task);
        SelectedTask ??= task;
        SourceUrl = string.Empty;
        StatusMessage = "链接已加入任务队列";
        RefreshCounters();
        await PersistTaskAsync(task).ConfigureAwait(true);
        StartBackgroundOperation(() => ProcessOnlineFileAsync(task));
    }

    [RelayCommand]
    private void Navigate(string section) => CurrentSection = section;

    [RelayCommand]
    private async Task CancelSelectedAsync()
    {
        if (SelectedTask is null || !SelectedTask.IsProcessing) return;
        if (_localTaskCancellations.TryGetValue(SelectedTask, out var cancellation))
        {
            SelectedTask.Detail = "正在取消媒体处理…";
            cancellation.Cancel();
            await PersistTaskAsync(SelectedTask).ConfigureAwait(true);
            return;
        }
    }

    [RelayCommand]
    private async Task RetrySelectedAsync()
    {
        if (SelectedTask is null || SelectedTask.IsProcessing || _isShuttingDown) return;
        if (Tasks.Count(task => task.IsProcessing) >= 10) { StatusMessage = "当前运行任务较多，请稍后再重试"; return; }
        var selectedTask = SelectedTask;
        if (File.Exists(selectedTask.OutputFilePath) && ShouldRetryUpload(selectedTask))
        {
            await UploadSelectedTaskAsync().ConfigureAwait(true);
            return;
        }
        if (selectedTask.State == "中断待重试" && selectedTask.SourceType == "在线视频" &&
            File.Exists(selectedTask.OutputFilePath) && selectedTask.Detail.Contains("上次阶段：", StringComparison.Ordinal) &&
            (selectedTask.Detail.Contains("探测中", StringComparison.Ordinal) ||
             selectedTask.Detail.Contains("排队转码", StringComparison.Ordinal) ||
             selectedTask.Detail.Contains("转码中", StringComparison.Ordinal)))
        {
            var interruptedTask = selectedTask;
            PrepareRetry(interruptedTask);
            await PersistTaskAsync(interruptedTask).ConfigureAwait(true);
            StartBackgroundOperation(() => ProcessExistingMediaAsync(interruptedTask, interruptedTask.OutputFilePath));
            return;
        }
        if (selectedTask.State == "失败" && selectedTask.SourceType == "在线视频" &&
            File.Exists(selectedTask.OutputFilePath) && selectedTask.Detail.StartsWith("媒体处理失败", StringComparison.Ordinal))
        {
            var failedTask = selectedTask;
            PrepareRetry(failedTask);
            await PersistTaskAsync(failedTask).ConfigureAwait(true);
            StartBackgroundOperation(() => ProcessExistingMediaAsync(failedTask, failedTask.OutputFilePath));
            return;
        }
        if (selectedTask.SourceType == "本地文件" && File.Exists(selectedTask.Source))
        {
            var task = selectedTask;
            PrepareRetry(task);
            await PersistTaskAsync(task).ConfigureAwait(true);
            StartBackgroundOperation(() => ProcessLocalFileAsync(task));
            return;
        }
        if (selectedTask.SourceType == "在线视频")
        {
            var task = selectedTask;
            task.State = "等待中";
            task.Detail = "已重新加入下载队列";
            PrepareRetry(task);
            await PersistTaskAsync(task).ConfigureAwait(true);
            StartBackgroundOperation(() => ProcessOnlineFileAsync(task));
            return;
        }
        if (selectedTask.SourceType == "本地文件")
        {
            selectedTask.State = "失败";
            selectedTask.Detail = "原始文件已不存在，无法重新处理";
            StatusMessage = selectedTask.Detail;
        }
        else
        {
            selectedTask.State = "等待中";
            selectedTask.Detail = "已重新加入队列";
            StatusMessage = "任务已重新排队";
        }
        await PersistTaskAsync(selectedTask).ConfigureAwait(true);
    }

    private async Task ProcessOnlineFileAsync(VideoTaskItem task)
    {
        if (_localTaskCancellations.ContainsKey(task)) return;
        var operation = new CancellationTokenSource();
        _localTaskCancellations.Add(task, operation);
        task.State = "等待下载资源";
        task.Detail = "等待可用的下载并发槽位";
        task.ProgressPercent = 0;
        task.IsProcessing = true;
        try
        {
            await PersistTaskAsync(task, operation.Token).ConfigureAwait(true);
            string downloadedPath;
            using (await _downloadGate.AcquireAsync(operation.Token).ConfigureAwait(true))
            {
                task.State = "解析中";
                task.Detail = "正在读取标题、时长和可用画质";
                await PersistTaskAsync(task, operation.Token).ConfigureAwait(true);
                var source = MediaSource.FromHttpUrl(task.Source);
                var resolved = await _mediaResolver.ResolveAsync(source, task.Quality, null, operation.Token).ConfigureAwait(true);
                task.Name = resolved.Metadata.Title ?? new Uri(task.Source).Host;
                task.MediaSummary = FormatOnlineSummary(resolved);
                task.Detail = "信息已解析，正在下载视频";
                task.State = "下载中";
                await PersistTaskAsync(task, operation.Token).ConfigureAwait(true);
                var progress = new Progress<double>(value => task.ProgressPercent = (int)Math.Round(value * 100));
                downloadedPath = await _mediaResolver.DownloadAsync(resolved, _downloadsRoot, progress, operation.Token).ConfigureAwait(true);
            }
            task.OutputFilePath = downloadedPath;
            task.State = "探测中";
            task.Detail = "下载完成，正在验证 VRChat 播放兼容性";
            await PersistTaskAsync(task, operation.Token).ConfigureAwait(true);
            await PrepareMediaOutputAsync(task, downloadedPath, operation.Token).ConfigureAwait(true);
            task.State = "已就绪";
            task.Detail = "下载和媒体格式处理完成；可上传到 COS";
            task.ProgressPercent = 100;
            StatusMessage = "在线视频已准备就绪";
        }
        catch (OperationCanceledException)
        {
            task.State = "已取消";
            task.Detail = "下载已取消；未完成的临时文件已清理";
            StatusMessage = "在线视频下载已取消";
        }
        catch (MediaResolutionException exception)
        {
            task.State = "失败";
            task.Detail = exception.Message;
            StatusMessage = "在线视频处理失败";
        }
        catch (MediaProcessingException exception)
        {
            task.State = "失败";
            task.Detail = $"媒体处理失败：{exception.Message}";
            StatusMessage = "在线视频格式处理失败";
        }
        catch (Exception exception)
        {
            task.State = "失败";
            task.Detail = exception is TimeoutException
                ? "解析或下载超时，请检查网络连接后重试"
                : exception is IOException or UnauthorizedAccessException
                    ? "下载文件无法写入；请检查磁盘空间和下载目录权限"
                    : "在线视频处理失败，请检查网络和 yt-dlp 安装状态";
            StatusMessage = "在线视频处理失败";
        }
        finally
        {
            task.IsProcessing = false;
            _localTaskCancellations.Remove(task);
            await PersistTaskAsync(task).ConfigureAwait(true);
            operation.Dispose();
        }
    }

    private static string FormatOnlineSummary(ResolvedMedia resolved)
    {
        var metadata = resolved.Metadata;
        var duration = metadata.Duration is { } value ? $"{(int)value.TotalMinutes}:{value.Seconds:00}" : "时长未知";
        var height = resolved.MaximumAvailableHeight is { } available ? $"最高 {available}p" : "画质信息未知";
        var requested = resolved.Quality switch { VideoQuality.P720 => "上限 720p", VideoQuality.P1080 => "上限 1080p", _ => "来源最高" };
        return string.Join(" · ", new[] { duration, height, requested }.Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    private static VideoQuality ParseQuality(string value) => value switch
    {
        "720p" => VideoQuality.P720,
        "来源最高" => VideoQuality.SourceBest,
        _ => VideoQuality.P1080
    };

    private static string QualityFor(VideoQuality quality) => quality switch
    {
        VideoQuality.P720 => "720p",
        VideoQuality.SourceBest => "来源最高",
        _ => "1080p"
    };

    private void SavePreferences()
    {
        if (!int.TryParse(MaxConcurrentDownloads, out var concurrency)) concurrency = 2;
        if (!int.TryParse(SignedUrlHours, out var expiryHours)) expiryHours = 24;
        try
        {
            _preferencesStore.Save(new UserPreferences(ParseQuality(SelectedQuality), concurrency)
            {
                CosBucket = CosBucket,
                CosRegion = CosRegion,
                CosKeyPrefix = CosKeyPrefix,
                SignedUrlHours = expiryHours
            });
        }
        catch (Exception) { ToolDiagnostics = "偏好设置暂时无法保存；本次会话设置仍然生效。"; }
    }

    private UploadTarget GetUploadTarget()
    {
        var target = new UploadTarget(CosBucket.Trim(), CosRegion.Trim(), CosKeyPrefix.Trim().Trim('/'));
        target.EnsureValid();
        return target;
    }

    [RelayCommand]
    private void SaveCosSettings()
    {
        try
        {
            _ = GetUploadTarget();
            SavePreferences();
            CosStatusMessage = "COS 桶设置已保存到本机";
        }
        catch (ArgumentException exception) { CosStatusMessage = exception.Message; }
    }

    [RelayCommand]
    private void SaveCosCredentials()
    {
        if (string.IsNullOrWhiteSpace(SecretIdInput) || string.IsNullOrWhiteSpace(SecretKeyInput))
        {
            CosStatusMessage = "请输入 SecretId 和 SecretKey";
            return;
        }
        try
        {
            _credentialStore.Write(TencentCosStorageProvider.SecretIdTarget, SecretIdInput.Trim());
            _credentialStore.Write(TencentCosStorageProvider.SecretKeyTarget, SecretKeyInput.Trim());
            SecretIdInput = string.Empty;
            SecretKeyInput = string.Empty;
            HasSavedCosCredentials = true;
            CosStatusMessage = "密钥已安全保存到当前 Windows 用户的凭据管理器";
        }
        catch (Exception)
        {
            CosStatusMessage = "无法写入 Windows 凭据管理器；请检查当前 Windows 用户权限";
        }
    }

    [RelayCommand]
    private void RemoveCosCredentials()
    {
        try
        {
            _credentialStore.Delete(TencentCosStorageProvider.SecretIdTarget);
            _credentialStore.Delete(TencentCosStorageProvider.SecretKeyTarget);
            HasSavedCosCredentials = false;
            CosStatusMessage = "COS 密钥已从 Windows 凭据管理器删除";
        }
        catch (Exception) { CosStatusMessage = "无法删除 Windows 凭据；请检查当前 Windows 用户权限"; }
    }

    [RelayCommand]
    private async Task ValidateCosConnectionAsync()
    {
        if (IsCosBusy) return;
        IsCosBusy = true;
        try
        {
            var target = GetUploadTarget();
            SavePreferences();
            using var networkLease = await _downloadGate.AcquireAsync().ConfigureAwait(true);
            await _objectStorageProvider.ValidateConnectionAsync(target, CancellationToken.None).ConfigureAwait(true);
            CosStatusMessage = "连接成功；COS 桶和凭据可用";
        }
        catch (CosStorageException exception) { CosStatusMessage = exception.Message; }
        catch (ArgumentException exception) { CosStatusMessage = exception.Message; }
        catch (Exception) { CosStatusMessage = "COS 连接失败，请检查凭据、Region、桶权限和网络"; }
        finally { IsCosBusy = false; }
    }

    [RelayCommand]
    private async Task RefreshCloudObjectsAsync()
    {
        if (IsCosBusy) return;
        IsCosBusy = true;
        try
        {
            var target = GetUploadTarget();
            SavePreferences();
            using var networkLease = await _downloadGate.AcquireAsync().ConfigureAwait(true);
            var objects = await _objectStorageProvider.ListObjectsAsync(target, 100, CancellationToken.None).ConfigureAwait(true);
            CloudObjects.Clear();
            foreach (var item in objects) CloudObjects.Add(new CloudObjectItem(item));
            OnPropertyChanged(nameof(CloudObjectCount));
            OnPropertyChanged(nameof(HasCloudObjects));
            CosStatusMessage = objects.Count == 100 ? "已加载前 100 个对象" : $"已加载 {objects.Count} 个对象";
        }
        catch (CosStorageException exception) { CosStatusMessage = exception.Message; }
        catch (ArgumentException exception) { CosStatusMessage = exception.Message; }
        catch (Exception) { CosStatusMessage = "读取 COS 媒体库失败，请检查密钥和 ListBucket 权限"; }
        finally { IsCosBusy = false; }
    }

    public async Task<string?> CreatePlaybackUrlAsync(CloudObjectItem item)
    {
        try
        {
            var lifetime = TimeSpan.FromHours(int.TryParse(SignedUrlHours, out var hours) ? Math.Clamp(hours, 1, 168) : 24);
            var url = await _objectStorageProvider.CreatePlaybackUrlAsync(GetUploadTarget(), item.Key, lifetime, CancellationToken.None).ConfigureAwait(true);
            item.PlaybackUrl = url.ToString();
            item.LinkExpiresAt = DateTimeOffset.UtcNow.Add(lifetime).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            return item.PlaybackUrl;
        }
        catch (CosStorageException exception) { CosStatusMessage = exception.Message; }
        catch (ArgumentException exception) { CosStatusMessage = exception.Message; }
        catch (Exception) { CosStatusMessage = "生成分享链接失败，请检查密钥权限"; }
        return null;
    }

    public async Task DeleteCloudObjectAsync(CloudObjectItem item)
    {
        if (IsCosBusy) return;
        IsCosBusy = true;
        try
        {
            using var networkLease = await _downloadGate.AcquireAsync().ConfigureAwait(true);
            await _objectStorageProvider.DeleteAsync(GetUploadTarget(), item.Key, CancellationToken.None).ConfigureAwait(true);
            CloudObjects.Remove(item);
            OnPropertyChanged(nameof(CloudObjectCount));
            OnPropertyChanged(nameof(HasCloudObjects));
            CosStatusMessage = "COS 对象已删除";
        }
        catch (CosStorageException exception) { CosStatusMessage = exception.Message; }
        catch (ArgumentException exception) { CosStatusMessage = exception.Message; }
        catch (Exception) { CosStatusMessage = "删除 COS 对象失败，请检查密钥权限"; }
        finally { IsCosBusy = false; }
    }

    [RelayCommand]
    private async Task CleanTemporaryCacheAsync()
    {
        if (Tasks.Any(task => task.IsProcessing))
        {
            StatusMessage = "有任务正在运行；全部结束后再清理临时文件";
            return;
        }
        var protectedPaths = Tasks.SelectMany(task => new[] { task.Source, task.OutputFilePath })
            .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = await _cacheCleanup.CleanTemporaryFilesAsync(protectedPaths).ConfigureAwait(true);
        StatusMessage = result.FilesDeleted == 0
            ? "没有可清理的临时文件"
            : $"已清理 {result.FilesDeleted} 个临时文件，释放 {result.BytesReclaimed / 1024d / 1024d:0.0} MB";
    }

    [RelayCommand]
    private async Task ClearCompletedHistoryAsync()
    {
        var completed = Tasks.Where(task => !task.IsProcessing && (task.State is "已完成" or "已取消" or "失败")).ToArray();
        try
        {
            foreach (var task in completed)
            {
                await _taskStore.DeleteAsync(task.Id).ConfigureAwait(true);
                Tasks.Remove(task);
                Library.Remove(task);
            }
        }
        catch (Exception) { StatusMessage = "无法清理全部已完成任务记录；未清理的任务仍保留在列表中"; return; }
        if (completed.Contains(SelectedTask)) SelectedTask = Tasks.FirstOrDefault();
        RefreshCounters();
        StatusMessage = completed.Length == 0 ? "没有可清理的已结束任务" : $"已清理 {completed.Length} 条任务记录；本地视频文件保留";
    }

    [RelayCommand]
    private async Task UploadSelectedTaskAsync()
    {
        var task = SelectedTask;
        if (task is null || IsCosBusy || task.IsProcessing || string.IsNullOrWhiteSpace(task.OutputFilePath) || !File.Exists(task.OutputFilePath))
        {
            if (task is not null && !File.Exists(task.OutputFilePath)) task.Detail = "请先等待视频下载或本地处理完成";
            return;
        }
        var operation = new CancellationTokenSource();
        _localTaskCancellations[task] = operation;
        IsCosBusy = true;
        task.IsProcessing = true;
        task.State = "上传中";
        task.Detail = "正在将视频上传到腾讯云 COS";
        task.ProgressPercent = 0;
        try
        {
            await PersistTaskAsync(task, operation.Token).ConfigureAwait(true);
            task.Detail = "等待可用的网络并发槽位";
            await PersistTaskAsync(task, operation.Token).ConfigureAwait(true);
            using var networkLease = await _downloadGate.AcquireAsync(operation.Token).ConfigureAwait(true);
            var target = GetUploadTarget();
            var progress = new Progress<TransferProgress>(value =>
            {
                if (value.TotalBytes is > 0)
                    task.ProgressPercent = (int)Math.Clamp(Math.Round(value.BytesTransferred * 100d / value.TotalBytes.Value), 0, 100);
            });
            var lifetime = TimeSpan.FromHours(int.TryParse(SignedUrlHours, out var configuredHours) ? Math.Clamp(configuredHours, 1, 168) : 24);
            var receipt = await _objectStorageProvider.UploadAsync(task.OutputFilePath, target, progress, operation.Token, lifetime).ConfigureAwait(true);
            task.RemoteObjectKey = receipt.Key.Value;
            task.ShareUrl = receipt.PlaybackUrl.ToString();
            task.ShareUrlExpiresAt = receipt.ExpiresAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            task.State = "已完成";
            task.Detail = "COS 上传成功；分享链接已生成";
            task.ProgressPercent = 100;
            CosStatusMessage = $"上传完成，分享链接有效期 {lifetime.TotalHours:0} 小时";
            if (!Library.Contains(task)) Library.Insert(0, task);
        }
        catch (OperationCanceledException)
        {
            task.State = "已取消";
            task.Detail = "COS 上传已取消；可重试同一视频";
            CosStatusMessage = "COS 上传已取消";
        }
        catch (CosStorageException exception)
        {
            task.State = "失败";
            task.Detail = exception.Message;
            CosStatusMessage = exception.Message;
        }
        catch (Exception)
        {
            task.State = "失败";
            task.Detail = "COS 上传失败；请检查文件是否仍存在、磁盘状态和桶设置";
            CosStatusMessage = task.Detail;
        }
        finally
        {
            task.IsProcessing = false;
            _localTaskCancellations.Remove(task);
            operation.Dispose();
            IsCosBusy = false;
            await PersistTaskAsync(task).ConfigureAwait(true);
        }
    }

    private async Task ProcessLocalFileAsync(VideoTaskItem task)
        => await ProcessExistingMediaAsync(task, task.Source).ConfigureAwait(true);

    private async Task ProcessExistingMediaAsync(VideoTaskItem task, string mediaPath)
    {
        if (_isShuttingDown || _localTaskCancellations.ContainsKey(task)) return;
        var operation = new CancellationTokenSource();
        _localTaskCancellations.Add(task, operation);
        task.State = "探测中";
        task.Detail = "正在读取媒体信息";
        task.ProgressPercent = 0;
        task.IsProcessing = true;
        try
        {
            await PersistTaskAsync(task, operation.Token).ConfigureAwait(true);
            var outputPath = await PrepareMediaOutputAsync(task, mediaPath, operation.Token).ConfigureAwait(true);
            task.OutputFilePath = outputPath;
            task.State = "已就绪";
            task.Detail = outputPath.Equals(mediaPath, StringComparison.OrdinalIgnoreCase)
                ? "文件已符合目标格式，无需转码"
                : "转码和输出校验完成；源文件未修改";
            task.ProgressPercent = 100;
            StatusMessage = task.SourceType == "在线视频" ? "在线视频已准备就绪" : "本地视频处理完成";
        }
        catch (OperationCanceledException)
        {
            task.State = "已取消";
            task.Detail = "媒体处理已取消；源文件未修改";
            StatusMessage = "本地媒体处理已取消";
        }
        catch (MediaProcessingException exception)
        {
            task.State = "失败";
            task.Detail = $"媒体处理失败：{exception.Message}";
            StatusMessage = "本地视频处理失败";
        }
        catch (Exception exception)
        {
            task.State = "失败";
            task.Detail = exception is FileNotFoundException
                ? "找不到本地视频文件，请确认文件仍在原位置"
                : exception is IOException or UnauthorizedAccessException
                    ? "无法读取或写入媒体文件；请检查磁盘空间和文件权限"
                    : "媒体处理失败，请检查 FFmpeg 安装状态和磁盘空间";
            StatusMessage = "本地视频处理失败";
        }
        finally
        {
            task.IsProcessing = false;
            _localTaskCancellations.Remove(task);
            await PersistTaskAsync(task).ConfigureAwait(true);
            operation.Dispose();
        }
    }

    private async Task<string> PrepareMediaOutputAsync(VideoTaskItem task, string mediaPath,
        CancellationToken cancellationToken)
    {
        task.State = "探测中";
        task.Detail = "正在读取媒体信息并检查播放兼容性";
        task.OutputFilePath = mediaPath;
        await PersistTaskAsync(task, cancellationToken).ConfigureAwait(true);
        await _probeGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        MediaProbeResult probe;
        try
        {
            probe = await _mediaProcessor.ProbeDetailedAsync(mediaPath, cancellationToken).ConfigureAwait(true);
        }
        finally { _probeGate.Release(); }
        task.MediaSummary = FormatMediaSummary(probe);
        await PersistTaskAsync(task, cancellationToken).ConfigureAwait(true);
        if (probe.IsCompatible) return mediaPath;

        task.State = "排队转码";
        task.Detail = "视频与目标播放格式不兼容，等待转码资源";
        await PersistTaskAsync(task, cancellationToken).ConfigureAwait(true);
        await _transcodeGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            task.State = "转码中";
            task.Detail = "正在生成 MP4 · H.264 · AAC 文件";
            await PersistTaskAsync(task, cancellationToken).ConfigureAwait(true);
            var progress = new Progress<double>(value => task.ProgressPercent = (int)Math.Round(value * 100));
            var processed = await _mediaProcessor.ProcessAsync(mediaPath, new TranscodeProfile(), progress,
                cancellationToken, probe).ConfigureAwait(true);
            task.MediaSummary = FormatMetadata(processed.Metadata);
            task.OutputFilePath = processed.FilePath;
            return processed.FilePath;
        }
        finally { _transcodeGate.Release(); }
    }

    private static string FormatMediaSummary(MediaProbeResult probe) =>
        FormatMetadata(probe.Metadata) + (probe.HasAudio ? " · 含音轨" : " · 无音轨");

    private static string FormatMetadata(MediaMetadata metadata)
    {
        var resolution = metadata.Width is not null && metadata.Height is not null ? $"{metadata.Width} × {metadata.Height}" : "分辨率未知";
        var codecs = string.Join(" / ", new[] { metadata.VideoCodec, metadata.AudioCodec }.Where(codec => !string.IsNullOrWhiteSpace(codec)));
        return string.Join(" · ", new[] { resolution, codecs, metadata.Container }.Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    [RelayCommand]
    private async Task RefreshToolsAsync()
    {
        if (IsUpdatingTools) return;
        foreach (var tool in Tools)
        {
            try
            {
                var installed = await _toolInstaller.GetInstalledAsync(tool.Id).ConfigureAwait(true);
                tool.Version = installed?.Version ?? "尚未安装";
                tool.Status = installed is null ? "首次使用时需要安装" : "已安装 · SHA-256 校验通过";
                tool.ExecutablePath = installed?.ExecutablePath ?? string.Empty;
            }
            catch (Exception exception)
            {
                tool.Version = "状态异常";
                tool.Status = "无法验证本机工具";
                tool.ExecutablePath = string.Empty;
                ToolDiagnostics = $"{tool.Name}：{exception.GetType().Name}";
            }
        }
        if (!Tools.Any(tool => tool.Status == "无法验证本机工具"))
            ToolDiagnostics = "本机工具状态检查完成；安装记录会在使用前重新校验。";
    }

    [RelayCommand]
    private async Task InstallOrUpdateToolAsync(string toolId)
    {
        var tool = Tools.FirstOrDefault(item => item.Id == toolId);
        if (tool is null || IsUpdatingTools) return;
        var hasInstalledVersion = tool.Version is not ("尚未安装" or "状态异常" or "");
        IsUpdatingTools = true;
        _toolOperationCancellation = new CancellationTokenSource();
        var cancellationToken = _toolOperationCancellation.Token;
        tool.Status = "正在获取官方版本与校验信息…";
        try
        {
            var manifest = await _releaseCatalog.GetLatestAsync(tool.Id, cancellationToken).ConfigureAwait(true);
            var installed = await _toolInstaller.GetInstalledAsync(tool.Id, cancellationToken).ConfigureAwait(true);
            if (installed?.Version == manifest.Version &&
                string.Equals(installed.PackageSha256, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                tool.Version = installed.Version;
                tool.Status = "已是最新版本 · SHA-256 校验通过";
                tool.ExecutablePath = installed.ExecutablePath;
                return;
            }

            if (!await _licenseConsent(manifest).ConfigureAwait(true))
            {
                tool.Status = "安装已取消；尚未下载任何文件";
                return;
            }

            tool.Status = $"正在下载并验证 {manifest.Version}…";
            var result = await _toolInstaller.InstallAsync(manifest, licenseAccepted: true, cancellationToken: cancellationToken).ConfigureAwait(true);
            tool.Version = result.Version;
            tool.ExecutablePath = result.ExecutablePath;
            tool.Status = "安装完成 · SHA-256 校验通过";
            ToolDiagnostics = $"{tool.Name} 已安装。可执行文件哈希：{result.Sha256}";
        }
        catch (Exception exception)
        {
            if (exception is OperationCanceledException)
            {
                tool.Status = hasInstalledVersion ? "操作已取消；原有版本已保留" : "操作已取消；尚未安装工具";
                ToolDiagnostics = "工具下载或安装已取消。";
            }
            else
            {
                tool.Status = hasInstalledVersion ? "操作失败；原有版本已保留" : "操作失败；尚未安装工具";
                ToolDiagnostics = $"{tool.Name}：{exception.GetType().Name}。请检查网络后重试。";
            }
        }
        finally
        {
            _toolOperationCancellation.Dispose();
            _toolOperationCancellation = null;
            IsUpdatingTools = false;
        }
    }

    [RelayCommand]
    private void CancelToolOperation() => _toolOperationCancellation?.Cancel();

    private void RefreshCounters()
    {
        OnPropertyChanged(nameof(TaskCount));
        OnPropertyChanged(nameof(HasTasks));
    }

    private void StartBackgroundOperation(Func<Task> operation)
    {
        var task = operation();
        _backgroundOperations.TryAdd(task, 0);
        _ = task.ContinueWith(completed => _backgroundOperations.TryRemove(completed, out _),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task PersistTaskAsync(VideoTaskItem task, CancellationToken cancellationToken = default)
    {
        try
        {
            await _taskStore.SaveAsync(new MediaTaskSnapshot(task.Id, task.CreatedAt, task.Name, task.Source,
                task.SourceType, task.State, task.Detail, task.MediaSummary, task.OutputFilePath,
                task.ProgressPercent, task.Quality, task.RemoteObjectKey, task.ShareUrl, task.ShareUrlExpiresAt),
                cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { ToolDiagnostics = "任务仍可继续处理，但任务历史暂时无法保存到本机数据库。"; }
    }

    private static VideoTaskItem RestoreTask(MediaTaskSnapshot snapshot)
    {
        var task = new VideoTaskItem(snapshot.Name, snapshot.Source, snapshot.SourceType, snapshot.State, snapshot.Detail)
        {
            Id = snapshot.Id,
            CreatedAt = snapshot.CreatedAt,
            Quality = snapshot.Quality,
            MediaSummary = snapshot.MediaSummary ?? string.Empty,
            OutputFilePath = snapshot.OutputFilePath ?? string.Empty,
            ProgressPercent = snapshot.ProgressPercent,
            RemoteObjectKey = snapshot.RemoteObjectKey ?? string.Empty,
            ShareUrl = snapshot.ShareUrl ?? string.Empty,
            ShareUrlExpiresAt = snapshot.ShareUrlExpiresAt
        };
        return task;
    }

    private static bool WasInterrupted(string state) => state is
        "等待中" or "等待下载资源" or "解析中" or "下载中" or "探测中" or "排队转码" or "转码中" or "上传中" or "正在取消媒体处理…";

    private static void PrepareRetry(VideoTaskItem task)
    {
        task.State = "等待中";
        task.Detail = "已重新加入任务队列";
        task.ProgressPercent = 0;
        task.ShareUrl = string.Empty;
        task.ShareUrlExpiresAt = null;
        task.RemoteObjectKey = string.Empty;
    }

    private static bool ShouldRetryUpload(VideoTaskItem task) =>
        task.State == "失败" && task.Detail.StartsWith("COS 上传失败", StringComparison.Ordinal) ||
        task.State == "已取消" && task.Detail.StartsWith("COS 上传已取消", StringComparison.Ordinal) ||
        task.State == "中断待重试" && task.Detail.Contains("上次阶段：上传中", StringComparison.Ordinal);
}

public partial class MediaToolItem(string id, string name, string status) : ObservableObject
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    [ObservableProperty] private string _status = status;
    [ObservableProperty] private string _version = "";
    [ObservableProperty] private string _executablePath = "";
}

public partial class VideoTaskItem(string name, string source, string sourceType, string state, string detail) : ObservableObject
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    [ObservableProperty] private string _name = name;
    public string Source { get; } = source;
    public string SourceType { get; } = sourceType;
    public VideoQuality Quality { get; init; } = VideoQuality.P1080;
    [ObservableProperty] private string _state = state;
    [ObservableProperty] private string _detail = detail;
    [ObservableProperty] private string _mediaSummary = "";
    [ObservableProperty] private string _outputFilePath = "";
    [ObservableProperty] private int _progressPercent;
    [ObservableProperty] private bool _isProcessing;
    [ObservableProperty] private string _remoteObjectKey = string.Empty;
    [ObservableProperty] private string _shareUrl = string.Empty;
    [ObservableProperty] private string? _shareUrlExpiresAt;
    public bool HasShareUrl => !string.IsNullOrWhiteSpace(ShareUrl);
    public bool HasShareUrlExpiresAt => !string.IsNullOrWhiteSpace(ShareUrlExpiresAt);
    public bool HasOutputFile => !string.IsNullOrWhiteSpace(OutputFilePath) && File.Exists(OutputFilePath);
    public bool HasResultToCopy => HasShareUrl || HasOutputFile;
    partial void OnOutputFilePathChanged(string value)
    {
        OnPropertyChanged(nameof(HasOutputFile));
        OnPropertyChanged(nameof(HasResultToCopy));
    }
    partial void OnShareUrlChanged(string value)
    {
        OnPropertyChanged(nameof(HasShareUrl));
        OnPropertyChanged(nameof(HasResultToCopy));
    }
    partial void OnShareUrlExpiresAtChanged(string? value) => OnPropertyChanged(nameof(HasShareUrlExpiresAt));
}

public partial class CloudObjectItem(StoredCosObject storedObject) : ObservableObject
{
    public ObjectKey Key { get; } = storedObject.Key;
    public string DisplayName { get; } = Path.GetFileName(storedObject.Key.Value);
    public long SizeBytes { get; } = storedObject.SizeBytes;
    public string SizeLabel { get; } = storedObject.SizeBytes >= 1024 * 1024
        ? $"{storedObject.SizeBytes / 1024d / 1024d:0.0} MB"
        : $"{storedObject.SizeBytes / 1024d:0} KB";
    public string LastModified { get; } = storedObject.LastModified?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "时间未知";
    public string Details { get; } = $"{(storedObject.SizeBytes >= 1024 * 1024 ? $"{storedObject.SizeBytes / 1024d / 1024d:0.0} MB" : $"{storedObject.SizeBytes / 1024d:0} KB")} · {storedObject.LastModified?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "时间未知"}";
    [ObservableProperty] private string _playbackUrl = string.Empty;
    [ObservableProperty] private string _linkExpiresAt = string.Empty;
    public bool HasPlaybackUrl => !string.IsNullOrWhiteSpace(PlaybackUrl);
    partial void OnPlaybackUrlChanged(string value) => OnPropertyChanged(nameof(HasPlaybackUrl));
}
