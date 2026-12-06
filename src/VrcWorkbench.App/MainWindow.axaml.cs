using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using System.Diagnostics;
using VrcWorkbench.App.ViewModels;
using VrcWorkbench.Infrastructure;
using VrcWorkbench.Infrastructure.MediaTools;
using VrcWorkbench.Media;
using VrcWorkbench.Storage.TencentCos;

namespace VrcWorkbench.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        var toolsRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VrcVideoWorkbench", "tools");
        var downloadClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var catalogClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var toolInstaller = new MediaToolInstaller(downloadClient, toolsRoot);
        var processingRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VrcVideoWorkbench", "processing");
        var appDataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VrcVideoWorkbench");
        var downloadsRoot = Path.Combine(appDataRoot, "downloads");
        var processRunner = new ExternalProcessRunner();
        var credentialStore = new WindowsCredentialStore();
        DataContext = new MainWindowViewModel(
            toolInstaller,
            new MediaToolReleaseCatalog(catalogClient),
            new FfmpegMediaProcessor(processRunner, toolInstaller, processingRoot),
            new YtDlpMediaResolver(processRunner, toolInstaller),
            new UserPreferencesStore(Path.Combine(appDataRoot, "preferences.json")),
            new TencentCosStorageProvider(credentialStore, new TencentCosSdkClientFactory()),
            credentialStore,
            new SqliteMediaTaskStore(Path.Combine(appDataRoot, "tasks.db")),
            new MediaCacheCleanupService(downloadsRoot, processingRoot),
            downloadsRoot,
            ShowLicenseConsentAsync);
        Opened += async (_, _) =>
        {
            if (DataContext is MainWindowViewModel viewModel)
                await viewModel.InitializeAsync().ConfigureAwait(true);
        };
    }

    private bool _allowClose;
    private bool _closeInProgress;

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        if (_allowClose) { base.OnClosing(e); return; }
        e.Cancel = true;
        if (_closeInProgress) return;
        _closeInProgress = true;
        if (DataContext is MainWindowViewModel viewModel)
            await viewModel.ShutdownAsync().ConfigureAwait(true);
        _allowClose = true;
        Close();
    }

    private async void PickFiles_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择视频文件",
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("视频文件")
            {
                Patterns = ["*.mp4", "*.webm", "*.mov", "*.mkv", "*.avi", "*.m4v"]
            }]
        }).ConfigureAwait(true);
        if (DataContext is MainWindowViewModel viewModel)
            await viewModel.AddFilesAsync(files.Select(file => file.TryGetLocalPath()).Where(path => path is not null)!)
                .ConfigureAwait(true);
    }

    private async void CopyResult_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel { SelectedTask: { } task } viewModel) return;
        var text = !string.IsNullOrWhiteSpace(task.ShareUrl) ? task.ShareUrl : task.OutputFilePath;
        if (string.IsNullOrWhiteSpace(text)) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        try
        {
            await clipboard.SetTextAsync(text).ConfigureAwait(true);
            viewModel.StatusMessage = "结果已复制到剪贴板";
        }
        catch (Exception) { viewModel.StatusMessage = "无法访问系统剪贴板；请手动复制结果"; }
    }

    private void OpenResult_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel { SelectedTask: { } task } viewModel || !File.Exists(task.OutputFilePath)) return;
        try { Process.Start(new ProcessStartInfo { FileName = task.OutputFilePath, UseShellExecute = true }); }
        catch (Exception) { viewModel.StatusMessage = "无法打开该视频文件；请检查默认播放器和文件权限"; }
    }

    private async void InstallTool_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { Tag: string toolId } && DataContext is MainWindowViewModel viewModel)
            await viewModel.InstallOrUpdateToolCommand.ExecuteAsync(toolId).ConfigureAwait(true);
    }

    private async void CreateCosLink_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { Tag: CloudObjectItem item } && DataContext is MainWindowViewModel viewModel)
            await viewModel.CreatePlaybackUrlAsync(item).ConfigureAwait(true);
    }

    private async void DeleteCosObject_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CloudObjectItem item } || DataContext is not MainWindowViewModel viewModel) return;
        if (!await ConfirmCosDeleteAsync(item).ConfigureAwait(true)) return;
        await viewModel.DeleteCloudObjectAsync(item).ConfigureAwait(true);
    }

    private async Task<bool> ConfirmCosDeleteAsync(CloudObjectItem item)
    {
        var dialog = new Window
        {
            Title = "删除 COS 对象",
            Width = 460,
            Height = 220,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var content = new StackPanel { Margin = new Avalonia.Thickness(24), Spacing = 14 };
        content.Children.Add(new TextBlock
        {
            Text = $"确定从 COS 删除“{item.DisplayName}”吗？此操作无法撤销。",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            FontSize = 14
        });
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8
        };
        var cancel = new Button { Content = "取消", Padding = new Avalonia.Thickness(14, 8) };
        cancel.Click += (_, _) => dialog.Close(false);
        var confirm = new Button
        {
            Content = "删除对象",
            Padding = new Avalonia.Thickness(14, 8),
            Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#8B3A32")),
            Foreground = Avalonia.Media.Brushes.White
        };
        confirm.Click += (_, _) => dialog.Close(true);
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        content.Children.Add(buttons);
        dialog.Content = content;
        return await dialog.ShowDialog<bool>(this).ConfigureAwait(true);
    }

    private async Task<bool> ShowLicenseConsentAsync(MediaToolManifest manifest)
    {
        var dialog = new Window
        {
            Title = "第三方媒体工具许可",
            Width = 560,
            Height = 400,
            MinWidth = 480,
            MinHeight = 340,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var content = new StackPanel { Margin = new Avalonia.Thickness(24), Spacing = 14 };
        content.Children.Add(new TextBlock
        {
            Text = $"下载并运行 {manifest.Id} {manifest.Version}",
            FontSize = 19,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
            Foreground = Avalonia.Media.Brushes.Black
        });
        content.Children.Add(new TextBlock
        {
            Text = manifest.Id == "ffmpeg"
                ? "该工具用于读取媒体信息、转换视频格式及处理音视频流。此发行包采用 GPL 构建，以提供项目计划使用的 H.264 编码器。"
                : "该工具用于解析用户提供的视频页面并下载用户有权访问的媒体内容。",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            FontSize = 13
        });
        content.Children.Add(new TextBlock { Text = $"许可证：{manifest.LicenseName}\n许可文本：{manifest.LicenseUri}\n官方下载：{manifest.DownloadUri}\nSHA-256：{manifest.Sha256}", TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 11 });
        content.Children.Add(new TextBlock
        {
            Text = "同意后，应用会下载该版本、校验 SHA-256，并将程序安装到当前 Windows 用户的本地应用数据目录。取消不会下载文件。",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            FontSize = 12
        });

        var buttons = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Spacing = 8 };
        var cancel = new Button { Content = "取消", Padding = new Avalonia.Thickness(14, 8) };
        cancel.Click += (_, _) => dialog.Close(false);
        var accept = new Button { Content = "同意并下载", Padding = new Avalonia.Thickness(14, 8), Background = Avalonia.Media.Brushes.Black, Foreground = Avalonia.Media.Brushes.White };
        accept.Click += (_, _) => dialog.Close(true);
        buttons.Children.Add(cancel);
        buttons.Children.Add(accept);
        content.Children.Add(buttons);
        dialog.Content = content;
        return await dialog.ShowDialog<bool>(this).ConfigureAwait(true);
    }
}
