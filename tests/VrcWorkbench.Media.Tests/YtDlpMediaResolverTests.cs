using VrcWorkbench.Application;
using VrcWorkbench.Domain.Media;
using Xunit;

namespace VrcWorkbench.Media.Tests;

public sealed class YtDlpMediaResolverTests
{
    [Fact]
    public async Task Resolve_reads_metadata_and_available_heights()
    {
        var runner = new FakeRunner(_ => new(0, """{"title":"Demo","duration":91.5,"width":1920,"height":1080,"ext":"mp4","formats":[{"height":360},{"height":720},{"height":1080}]}""", "", TimeSpan.Zero));
        var resolver = new YtDlpMediaResolver(runner, new FakeLocator("yt-dlp.exe"));

        var result = await resolver.ResolveAsync(MediaSource.FromHttpUrl("https://www.bilibili.com/video/BV1234567890"),
            VideoQuality.P1080, null, CancellationToken.None);

        Assert.Equal("Demo", result.Metadata.Title);
        Assert.Equal(TimeSpan.FromSeconds(91.5), result.Metadata.Duration);
        Assert.Equal(1080, result.MaximumAvailableHeight);
        Assert.Equal([360, 720, 1080], result.AvailableHeights);
        Assert.Contains("--dump-single-json", runner.Requests[0].Arguments);
        Assert.Contains("--no-playlist", runner.Requests[0].Arguments);
    }

    [Theory]
    [InlineData(VideoQuality.P720, "bv*[height<=720]+ba/b[height<=720]")]
    [InlineData(VideoQuality.P1080, "bv*[height<=1080]+ba/b[height<=1080]")]
    [InlineData(VideoQuality.SourceBest, "bv*+ba/b")]
    public async Task Download_uses_selected_quality_and_reports_progress(VideoQuality quality, string expectedSelector)
    {
        string? outputPath = null;
        var runner = new FakeRunner(request =>
        {
            var outputIndex = request.Arguments.ToList().IndexOf("--output");
            outputPath = Path.Combine(request.WorkingDirectory!, "video.mp4");
            Directory.CreateDirectory(request.WorkingDirectory!);
            File.WriteAllBytes(outputPath, [1, 2, 3]);
            request.StandardOutputProgress?.Report("download: 43.2%");
            Assert.Equal(expectedSelector, request.Arguments[request.Arguments.ToList().IndexOf("--format") + 1]);
            Assert.True(outputIndex >= 0);
            return new(0, "download:100%", "", TimeSpan.Zero);
        });
        var resolver = new YtDlpMediaResolver(runner, new FakeLocator("yt-dlp.exe"));
        var media = new ResolvedMedia(MediaSource.FromHttpUrl("https://www.douyin.com/video/123"), quality,
            new MediaMetadata("title", null, null, null, null, null, null, null), 1080, [720, 1080]);
        var progress = new List<double>();
        var downloadRoot = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var result = await resolver.DownloadAsync(media, downloadRoot, new InlineProgress<double>(progress.Add), CancellationToken.None);

            Assert.Equal(outputPath, result);
            Assert.True(File.Exists(result));
            Assert.Contains(progress, value => Math.Abs(value - 0.432) < 0.001);
            Assert.Single(runner.Requests);
        }
        finally
        {
            if (Directory.Exists(downloadRoot)) Directory.Delete(downloadRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("ERROR: Sign in to confirm you’re not a bot", "AuthenticationRequired")]
    [InlineData("ERROR: This video is not available in your country", "RegionRestricted")]
    [InlineData("ERROR: Requested format is not available", "FormatUnavailable")]
    [InlineData("ERROR: Unsupported URL", "UnsupportedPlatform")]
    [InlineData("ERROR: HTTP Error 429", "RateLimited")]
    public async Task Resolve_maps_platform_errors_without_echoing_raw_output(string stderr, string expectedCode)
    {
        var resolver = new YtDlpMediaResolver(new FakeRunner(_ => new(1, "", stderr, TimeSpan.Zero)), new FakeLocator("yt-dlp.exe"));

        var error = await Assert.ThrowsAsync<MediaResolutionException>(() => resolver.ResolveAsync(
            MediaSource.FromHttpUrl("https://example.com/video?token=private"), VideoQuality.P1080, null, CancellationToken.None));

        Assert.Equal(expectedCode, error.Code);
        Assert.DoesNotContain("private", error.Message);
    }

    [Theory]
    [InlineData("http://127.0.0.1/video")]
    [InlineData("http://192.168.1.4/video")]
    [InlineData("http://localhost/video")]
    public async Task Resolve_rejects_non_public_addresses(string url)
    {
        var runner = new FakeRunner(_ => throw new Xunit.Sdk.XunitException("Runner must not be called."));
        var resolver = new YtDlpMediaResolver(runner, new FakeLocator("yt-dlp.exe"));

        var error = await Assert.ThrowsAsync<MediaResolutionException>(() => resolver.ResolveAsync(
            MediaSource.FromHttpUrl(url), VideoQuality.P1080, null, CancellationToken.None));

        Assert.Equal("UnsafeUrl", error.Code);
        Assert.Empty(runner.Requests);
    }

    private sealed class FakeRunner(Func<ExternalProcessRequest, ExternalProcessResult> run) : IExternalProcessRunner
    {
        public List<ExternalProcessRequest> Requests { get; } = [];
        public Task<ExternalProcessResult> RunAsync(ExternalProcessRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            return Task.FromResult(run(request));
        }
    }

    private sealed class FakeLocator(string path) : IMediaToolLocator
    {
        public Task<string?> GetExecutablePathAsync(string toolId, CancellationToken cancellationToken = default) => Task.FromResult<string?>(path);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
