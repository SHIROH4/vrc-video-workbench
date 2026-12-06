using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using VrcWorkbench.Application;
using VrcWorkbench.Domain.Media;
using VrcWorkbench.Domain.Storage;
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
    private readonly Func<MediaToolManifest, Task<bool>> _licenseConsent;
    private CancellationTokenSource? _toolOperationCancellation;
    private readonly Dictionary<VideoTaskItem, CancellationTokenSource> _localTaskCancellations = [];
    private readonly SemaphoreSlim _transcodeGate = new(1, 1);
    private readonly SemaphoreSlim _probeGate = new(2, 2);
    private readonly DynamicConcurrencyLimiter _downloadGate;
    private readonly string _downloadsRoot;

    public MainWindowViewModel(IMediaToolInstaller toolInstaller, MediaToolReleaseCatalog releaseCatalog,
        IMediaProcessor mediaProcessor, IMediaResolver mediaResolver, IUserPreferencesStore preferencesStore,
        IObjectStorageProvider objectStorageProvider, ICredentialStore credentialStore, string downloadsRoot,
        Func<MediaToolManifest, Task<bool>> licenseConsent)
    {
        _toolInstaller = toolInstaller;
        _releaseCatalog = releaseCatalog;
        _mediaProcessor = mediaProcessor;
        _mediaResolver = mediaResolver;
        _preferencesStore = preferencesStore;
        _objectStorageProvider = objectStorageProvider;
        _credentialStore = credentialStore;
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

    public void AddFiles(IEnumerable<string> paths)
    {
        foreach (var path in paths.Where(File.Exists))
        {
            var task = new VideoTaskItem(Path.GetFileName(path), path, "本地文件", "探测中", "正在读取媒体信息");
            Tasks.Insert(0, task);
            SelectedTask ??= task;
            _ = ProcessLocalFileAsync(task);
        }
        RefreshCounters();
        if (Tasks.Count > 0) StatusMessage = "文件已加入任务队列";
    }

    [RelayCommand]
    private void AddUrl()
    {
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
        _ = ProcessOnlineFileAsync(task);
    }

    [RelayCommand]
    private void Navigate(string section) => CurrentSection = section;

    [RelayCommand]
    private void CancelSelected()
    {
        if (SelectedTask is null) return;
        if (_localTaskCancellations.TryGetValue(SelectedTask, out var cancellation))
        {
            SelectedTask.Detail = "正在取消媒体处理…";
            cancellation.Cancel();
            return;
        }
        SelectedTask.State = "已取消";
        SelectedTask.Detail = "任务已取消";
        StatusMessage = "任务已取消";
    }

    [RelayCommand]
    private void RetrySelected()
    {
        if (SelectedTask is null) return;
        if (SelectedTask.SourceType == "本地文件" && File.Exists(SelectedTask.Source))
        {
            _ = ProcessLocalFileAsync(SelectedTask);
            return;
        }
        if (SelectedTask.SourceType == "在线视频")
        {
            SelectedTask.State = "等待中";
            SelectedTask.Detail = "已重新加入下载队列";
            _ = ProcessOnlineFileAsync(SelectedTask);
            return;
        }
        SelectedTask.State = "等待中";
        SelectedTask.Detail = "已重新加入队列";
        StatusMessage = "任务已重新排队";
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
            using var lease = await _downloadGate.AcquireAsync(operation.Token).ConfigureAwait(true);
            task.State = "解析中";
            task.Detail = "正在读取标题、时长和可用画质";
            var source = MediaSource.FromHttpUrl(task.Source);
            var resolved = await _mediaResolver.ResolveAsync(source, task.Quality, null, operation.Token).ConfigureAwait(true);
            task.Name = resolved.Metadata.Title ?? new Uri(task.Source).Host;
            task.MediaSummary = FormatOnlineSummary(resolved);
            task.Detail = "信息已解析，正在下载视频";
            task.State = "下载中";
            var progress = new Progress<double>(value => task.ProgressPercent = (int)Math.Round(value * 100));
            var downloadedPath = await _mediaResolver.DownloadAsync(resolved, _downloadsRoot, progress, operation.Token).ConfigureAwait(true);
            task.OutputFilePath = downloadedPath;
            task.State = "已下载";
            task.Detail = "下载完成；文件已保存，后续可进行格式处理和上传";
            task.ProgressPercent = 100;
            StatusMessage = "在线视频下载完成";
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
        catch (Exception exception)
        {
            task.State = "失败";
            task.Detail = exception is TimeoutException
                ? "解析或下载超时，请检查网络连接后重试"
                : "在线视频处理失败，请检查网络和 yt-dlp 安装状态";
            StatusMessage = "在线视频处理失败";
        }
        finally
        {
            task.IsProcessing = false;
            _localTaskCancellations.Remove(task);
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
            task.Detail = "COS 上传失败；请检查桶设置、密钥和网络";
            CosStatusMessage = task.Detail;
        }
        finally
        {
            task.IsProcessing = false;
            _localTaskCancellations.Remove(task);
            operation.Dispose();
            IsCosBusy = false;
        }
    }

    private async Task ProcessLocalFileAsync(VideoTaskItem task)
    {
        if (_localTaskCancellations.ContainsKey(task)) return;
        var operation = new CancellationTokenSource();
        _localTaskCancellations.Add(task, operation);
        task.State = "探测中";
        task.Detail = "正在读取媒体信息";
        task.ProgressPercent = 0;
        task.IsProcessing = true;
        try
        {
            await _probeGate.WaitAsync(operation.Token).ConfigureAwait(true);
            MediaProbeResult probe;
            try
            {
                probe = await _mediaProcessor.ProbeDetailedAsync(task.Source, operation.Token).ConfigureAwait(true);
            }
            finally
            {
                _probeGate.Release();
            }
            task.MediaSummary = FormatMediaSummary(probe);
            if (probe.IsCompatible)
            {
                task.OutputFilePath = task.Source;
                task.State = "已就绪";
                task.Detail = "文件已符合目标格式，无需转码";
                task.ProgressPercent = 100;
                StatusMessage = "本地视频探测完成";
                return;
            }

            task.State = "排队转码";
            task.Detail = "视频与目标播放格式不兼容，等待转码资源";
            await _transcodeGate.WaitAsync(operation.Token).ConfigureAwait(true);
            try
            {
                task.State = "转码中";
                task.Detail = "正在生成 MP4 · H.264 · AAC 文件";
                var progress = new Progress<double>(value => task.ProgressPercent = (int)Math.Round(value * 100));
                var processed = await _mediaProcessor.ProcessAsync(task.Source, new TranscodeProfile(), progress, operation.Token, probe).ConfigureAwait(true);
                task.OutputFilePath = processed.FilePath;
                task.MediaSummary = FormatMetadata(processed.Metadata);
                task.State = "已就绪";
                task.Detail = "转码和输出校验完成；源文件未修改";
                task.ProgressPercent = 100;
                StatusMessage = "本地视频处理完成";
            }
            finally
            {
                _transcodeGate.Release();
            }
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
            task.Detail = exception.Message;
            StatusMessage = "本地视频处理失败";
        }
        catch (Exception exception)
        {
            task.State = "失败";
            task.Detail = exception is FileNotFoundException
                ? "找不到本地视频文件，请确认文件仍在原位置"
                : "媒体处理失败，请检查 FFmpeg 安装状态和磁盘空间";
            StatusMessage = "本地视频处理失败";
        }
        finally
        {
            task.IsProcessing = false;
            _localTaskCancellations.Remove(task);
            operation.Dispose();
        }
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
    partial void OnShareUrlChanged(string value) => OnPropertyChanged(nameof(HasShareUrl));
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
