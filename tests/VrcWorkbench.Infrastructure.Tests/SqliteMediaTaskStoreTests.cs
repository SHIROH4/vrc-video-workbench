using Microsoft.Data.Sqlite;
using VrcWorkbench.Application;
using VrcWorkbench.Domain.Media;
using Xunit;

namespace VrcWorkbench.Infrastructure.Tests;

public sealed class SqliteMediaTaskStoreTests
{
    [Fact]
    public async Task Saves_and_restores_task_state_and_result_metadata()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"vrc-task-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, "tasks.db");
        try
        {
            var store = new SqliteMediaTaskStore(path);
            await store.InitializeAsync();
            await store.InitializeAsync();
            var task = new MediaTaskSnapshot(Guid.NewGuid(), DateTimeOffset.UtcNow, "Video", "https://example.com/watch?v=1",
                "在线视频", "已完成", "COS 上传成功", "1080p", "C:\\media\\video.mp4", 100,
                VideoQuality.P1080, "vrc-video-workbench/2026/12/video.mp4", "https://share.example/video", "2026-12-07 10:00");

            await store.SaveAsync(task);
            var restored = Assert.Single(await store.GetAllAsync());

            Assert.Equal(task, restored);
            SqliteConnection.ClearAllPools();
            var databaseFiles = new[] { path, $"{path}-wal" }.Where(File.Exists);
            foreach (var databaseFile in databaseFiles)
            {
                var contents = System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(databaseFile));
                Assert.DoesNotContain("https://example.com/watch?v=1", contents, StringComparison.Ordinal);
                Assert.DoesNotContain("https://share.example/video", contents, StringComparison.Ordinal);
            }
            await store.DeleteAsync(task.Id);
            Assert.Empty(await store.GetAllAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
