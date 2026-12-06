using VrcWorkbench.Application;
using VrcWorkbench.Domain.Media;
using Xunit;

namespace VrcWorkbench.Media.Tests;

public sealed class FfmpegMediaProcessorTests
{
    [Fact]
    public void Parser_IdentifiesCompatibleMp4AndReadsStreamMetadata()
    {
        var probe = MediaProbeJsonParser.Parse("movie.mp4", CompatibleJson);

        Assert.True(probe.IsCompatible);
        Assert.True(probe.HasVideo);
        Assert.True(probe.HasAudio);
        Assert.Equal(TimeSpan.FromSeconds(12.5), probe.Metadata.Duration);
        Assert.Equal(1920, probe.Metadata.Width);
        Assert.Equal("h264", probe.Metadata.VideoCodec);
        Assert.Equal("aac", probe.Metadata.AudioCodec);
        Assert.Equal("yuv420p", probe.PixelFormat);
        Assert.Equal(2, probe.Streams.Count);
    }

    [Fact]
    public void Parser_DetectsNoAudioAndRequiresYuv420pForCompatibility()
    {
        var noAudio = MediaProbeJsonParser.Parse("silent.mp4", CompatibleJson.Replace(",\"codec_type\":\"audio\",\"codec_name\":\"aac\",\"sample_rate\":\"48000\",\"channels\":2", "", StringComparison.Ordinal));
        var nonStandardPixel = MediaProbeJsonParser.Parse("wide.mp4", CompatibleJson.Replace("yuv420p", "yuv444p", StringComparison.Ordinal));

        Assert.True(noAudio.IsCompatible);
        Assert.False(noAudio.HasAudio);
        Assert.False(nonStandardPixel.IsCompatible);
    }

    [Fact]
    public async Task ProcessAsync_TranscodesToValidatedMp4WithoutChangingSource()
    {
        var root = CreateTempDirectory();
        try
        {
            var input = Path.Combine(root, "source.mkv");
            await File.WriteAllTextAsync(input, "source stays unchanged");
            var tools = CreateToolDirectory(root);
            var runner = new FakeProcessRunner(request =>
            {
                var executable = Path.GetFileName(request.ExecutablePath);
                if (executable.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
                {
                    var output = request.Arguments[^1];
                    File.WriteAllText(output, "transcoded output");
                    request.StandardOutputProgress?.Report("out_time=00:00:05.000000");
                    request.StandardOutputProgress?.Report("progress=continue");
                    return new(0, "", "", TimeSpan.FromSeconds(2));
                }

                var sourcePath = request.Arguments[^1];
                var json = sourcePath.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase)
                    ? IncompatibleJson
                    : CompatibleJson;
                return new(0, json, "", TimeSpan.FromMilliseconds(10));
            });
            var processor = new FfmpegMediaProcessor(runner, new FakeToolLocator(tools), Path.Combine(root, "processing"));
            var reportedProgress = new List<double>();

            var processed = await processor.ProcessAsync(input, new TranscodeProfile(), new InlineProgress<double>(reportedProgress.Add), CancellationToken.None);

            Assert.True(processed.WasTranscoded);
            Assert.EndsWith(".mp4", processed.FilePath, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("transcoded output", await File.ReadAllTextAsync(processed.FilePath));
            Assert.Equal("source stays unchanged", await File.ReadAllTextAsync(input));
            Assert.Contains(reportedProgress, value => Math.Abs(value - 0.4) < 0.01);
            var ffmpegRequest = runner.LastFfmpegRequest;
            Assert.NotNull(ffmpegRequest);
            Assert.Contains("libx264", ffmpegRequest.Arguments);
            Assert.Contains("+faststart", ffmpegRequest.Arguments);
            Assert.DoesNotContain(Directory.EnumerateFiles(Path.Combine(root, "processing")), file => file.EndsWith(".partial.mp4", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessAsync_RemovesPartialOutputWhenCancelled()
    {
        var root = CreateTempDirectory();
        try
        {
            var input = Path.Combine(root, "source.webm");
            await File.WriteAllTextAsync(input, "source");
            var tools = CreateToolDirectory(root);
            var runner = new FakeProcessRunner(request =>
            {
                if (Path.GetFileName(request.ExecutablePath).Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllText(request.Arguments[^1], "partial");
                    throw new OperationCanceledException();
                }
                var sourcePath = request.Arguments[^1];
                return new(0, sourcePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ? IncompatibleJson : CompatibleJson, "", TimeSpan.Zero);
            });
            var processingRoot = Path.Combine(root, "processing");
            var processor = new FfmpegMediaProcessor(runner, new FakeToolLocator(tools), processingRoot);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ProcessAsync(input, new TranscodeProfile(), null, CancellationToken.None));

            Assert.Empty(Directory.GetFiles(processingRoot));
            Assert.Equal("source", await File.ReadAllTextAsync(input));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessAsync_ReturnsCompatibleInputWithoutCreatingTranscodeOutput()
    {
        var root = CreateTempDirectory();
        try
        {
            var input = Path.Combine(root, "compatible.mp4");
            await File.WriteAllTextAsync(input, "already compatible");
            var tools = CreateToolDirectory(root);
            var runner = new FakeProcessRunner(_ => new(0, CompatibleJson, "", TimeSpan.Zero));
            var processingRoot = Path.Combine(root, "processing");
            var processor = new FfmpegMediaProcessor(runner, new FakeToolLocator(tools), processingRoot);

            var processed = await processor.ProcessAsync(input, new TranscodeProfile(), null, CancellationToken.None);

            Assert.False(processed.WasTranscoded);
            Assert.Equal(input, processed.FilePath);
            Assert.False(Directory.Exists(processingRoot));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateToolDirectory(string root)
    {
        var path = Path.Combine(root, "tools");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "ffmpeg.exe"), "fake tool");
        File.WriteAllText(Path.Combine(path, "ffprobe.exe"), "fake tool");
        return Path.Combine(path, "ffmpeg.exe");
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vrc-media-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private const string CompatibleJson = """
        {
          "format": {"format_name":"mov,mp4,m4a,3gp,3g2,mj2","duration":"12.500000","size":"4096","tags":{"major_brand":"mp42","title":"sample"}},
          "streams": [
            {"index":0,"codec_type":"video","codec_name":"h264","width":1920,"height":1080,"pix_fmt":"yuv420p","avg_frame_rate":"30/1","r_frame_rate":"30/1"},
            {"index":1,"codec_type":"audio","codec_name":"aac","sample_rate":"48000","channels":2}
          ]
        }
        """;

    private static readonly string IncompatibleJson = CompatibleJson.Replace("mp42", "matroska", StringComparison.Ordinal);

    private sealed class FakeToolLocator(string ffmpegPath) : IMediaToolLocator
    {
        public Task<string?> GetExecutablePathAsync(string toolId, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(toolId == "ffmpeg" ? ffmpegPath : null);
    }

    private sealed class FakeProcessRunner(Func<ExternalProcessRequest, ExternalProcessResult> run) : IExternalProcessRunner
    {
        public ExternalProcessRequest? LastFfmpegRequest { get; private set; }

        public Task<ExternalProcessResult> RunAsync(ExternalProcessRequest request, CancellationToken cancellationToken = default)
        {
            if (Path.GetFileName(request.ExecutablePath).Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
                LastFfmpegRequest = request;
            return Task.FromResult(run(request));
        }
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
