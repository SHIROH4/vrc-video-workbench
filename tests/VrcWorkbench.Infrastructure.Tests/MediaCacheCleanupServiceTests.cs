using Xunit;

namespace VrcWorkbench.Infrastructure.Tests;

public sealed class MediaCacheCleanupServiceTests
{
    [Fact]
    public async Task Removes_only_unreferenced_temporary_files_inside_configured_roots()
    {
        var root = Path.Combine(Path.GetTempPath(), $"vrc-cache-{Guid.NewGuid():N}");
        var nested = Path.Combine(root, "nested");
        Directory.CreateDirectory(nested);
        var stalePart = Path.Combine(nested, "download.part");
        var activeTemp = Path.Combine(nested, "active.tmp");
        var completedVideo = Path.Combine(nested, "completed.mp4");
        File.WriteAllBytes(stalePart, [1, 2, 3]);
        File.WriteAllBytes(activeTemp, [4, 5]);
        File.WriteAllBytes(completedVideo, [6]);

        try
        {
            var service = new MediaCacheCleanupService(root);
            var result = await service.CleanTemporaryFilesAsync(new HashSet<string>([activeTemp], StringComparer.OrdinalIgnoreCase));

            Assert.Equal(1, result.FilesDeleted);
            Assert.Equal(3, result.BytesReclaimed);
            Assert.False(File.Exists(stalePart));
            Assert.True(File.Exists(activeTemp));
            Assert.True(File.Exists(completedVideo));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
