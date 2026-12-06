using Avalonia.Controls;
using Avalonia.Platform.Storage;
using VrcWorkbench.App.ViewModels;

namespace VrcWorkbench.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContext = new MainWindowViewModel();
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
            viewModel.AddFiles(files.Select(file => file.TryGetLocalPath()).Where(path => path is not null)!);
    }
}
