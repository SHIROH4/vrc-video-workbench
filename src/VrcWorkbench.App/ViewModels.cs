using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using VrcWorkbench.Infrastructure.MediaTools;

namespace VrcWorkbench.App.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    private readonly IMediaToolInstaller _toolInstaller;
    private readonly MediaToolReleaseCatalog _releaseCatalog;
    private readonly Func<MediaToolManifest, Task<bool>> _licenseConsent;
    private CancellationTokenSource? _toolOperationCancellation;

    public MainWindowViewModel(IMediaToolInstaller toolInstaller, MediaToolReleaseCatalog releaseCatalog, Func<MediaToolManifest, Task<bool>> licenseConsent)
    {
        _toolInstaller = toolInstaller;
        _releaseCatalog = releaseCatalog;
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

    public ObservableCollection<VideoTaskItem> Tasks { get; } = [];
    public ObservableCollection<VideoTaskItem> Library { get; } = [];
    public ObservableCollection<MediaToolItem> Tools { get; } = [];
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

    public void AddFiles(IEnumerable<string> paths)
    {
        foreach (var path in paths.Where(File.Exists))
        {
            var task = new VideoTaskItem(Path.GetFileName(path), path, "本地文件", "等待中", "已加入队列");
            Tasks.Insert(0, task);
            SelectedTask ??= task;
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

        var task = new VideoTaskItem(uri.Host, uri.AbsoluteUri, "在线视频", "等待中", "解析将在后续步骤接入");
        Tasks.Insert(0, task);
        SelectedTask ??= task;
        SourceUrl = string.Empty;
        StatusMessage = "链接已加入任务队列";
        RefreshCounters();
    }

    [RelayCommand]
    private void Navigate(string section) => CurrentSection = section;

    [RelayCommand]
    private void CancelSelected()
    {
        if (SelectedTask is null) return;
        SelectedTask.State = "已取消";
        SelectedTask.Detail = "任务已取消";
        StatusMessage = "任务已取消";
    }

    [RelayCommand]
    private void RetrySelected()
    {
        if (SelectedTask is null) return;
        SelectedTask.State = "等待中";
        SelectedTask.Detail = "已重新加入队列";
        StatusMessage = "任务已重新排队";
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
    public string Name { get; } = name;
    public string Source { get; } = source;
    public string SourceType { get; } = sourceType;
    [ObservableProperty] private string _state = state;
    [ObservableProperty] private string _detail = detail;
}
