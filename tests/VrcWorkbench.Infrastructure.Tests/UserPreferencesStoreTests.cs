using VrcWorkbench.Application;
using VrcWorkbench.Domain.Media;
using Xunit;

namespace VrcWorkbench.Infrastructure.Tests;

public sealed class UserPreferencesStoreTests
{
    [Fact]
    public void SaveAndLoad_preserves_quality_and_concurrency()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new UserPreferencesStore(Path.Combine(root, "config", "preferences.json"));
            var expected = new UserPreferences(VideoQuality.P720, 4)
            {
                CosBucket = "examplebucket-1250000000",
                CosRegion = "ap-guangzhou",
                CosKeyPrefix = "vrc-video-workbench",
                SignedUrlHours = 72
            };

            store.Save(expected);

            Assert.Equal(expected, store.Load());
            Assert.DoesNotContain("SecretKey", File.ReadAllText(Path.Combine(root, "config", "preferences.json")));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Path.Combine(root, "config", "preferences.json"))!, "*.tmp"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Load_recovers_from_corrupt_settings_and_clamps_values()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "preferences.json");
            var store = new UserPreferencesStore(path);
            File.WriteAllText(path, "not-json");
            Assert.Equal(new UserPreferences(), store.Load());

            File.WriteAllText(path, """{"Quality":99,"MaxConcurrentDownloads":999}""");
            Assert.Equal(new UserPreferences(VideoQuality.P1080, 4), store.Load());
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
