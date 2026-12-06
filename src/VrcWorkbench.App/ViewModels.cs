using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;

namespace VrcWorkbench.App.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    [ObservableProperty] private string _currentSection = "任务队列";
    [ObservableProperty] private string _sourceUrl = string.Empty;
    [ObservableProperty] private string _statusMessage = "就绪";
    [ObservableProperty] private string _settingsNote = "配置和本地数据将在后续步骤接入。";
    [ObservableProperty] private VideoTaskItem? _selectedTask;

    public ObservableCollection<VideoTaskItem> Tasks { get; } = [];
    public ObservableCollection<VideoTaskItem> Library { get; } = [];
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

    private void RefreshCounters()
    {
        OnPropertyChanged(nameof(TaskCount));
        OnPropertyChanged(nameof(HasTasks));
    }
}

public partial class VideoTaskItem(string name, string source, string sourceType, string state, string detail) : ObservableObject
{
    public string Name { get; } = name;
    public string Source { get; } = source;
    public string SourceType { get; } = sourceType;
    [ObservableProperty] private string _state = state;
    [ObservableProperty] private string _detail = detail;
}
