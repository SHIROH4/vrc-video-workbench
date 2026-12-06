using System.Diagnostics;
using System.Security.Cryptography;
using VrcWorkbench.Application;
using VrcWorkbench.Domain.Media;
using VrcWorkbench.Infrastructure.MediaTools;
using Xunit;
using Xunit.Abstractions;

namespace VrcWorkbench.Media.Tests;

public sealed class FfmpegIntegrationTests(ITestOutputHelper output)
{
    private static readonly string? FfmpegPath = Environment.GetEnvironmentVariable("VRC_TEST_FFMPEG_PATH");

    [FfmpegAvailableFact]
    public async Task RealFfmpeg_TranscodesAviToValidatedMp4AndLeavesSourceUntouched()
    {
        var root = CreateTempDirectory();
        try
        {
            var input = Path.Combine(root, "source.avi");
            await GenerateAsync(root, [
                "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24",
                "-f", "lavfi", "-i", "sine=frequency=1000:sample_rate=48000",
                "-t", "4", "-c:v", "mpeg4", "-q:v", "5", "-c:a", "libmp3lame", "-b:a", "128k", input
            ]);
            var sourceHash = await HashAsync(input);
            var processor = CreateProcessor(root);
            var sourceProbe = await processor.ProbeDetailedAsync(input, CancellationToken.None);
            Assert.False(sourceProbe.IsCompatible);

            var stopwatch = Stopwatch.StartNew();
            var result = await processor.ProcessAsync(input, new TranscodeProfile(), null, CancellationToken.None, sourceProbe);
            stopwatch.Stop();
            var outputProbe = await processor.ProbeDetailedAsync(result.FilePath, CancellationToken.None);

            Assert.True(result.WasTranscoded);
            Assert.True(outputProbe.IsCompatible);
            Assert.Equal("h264", result.Metadata.VideoCodec);
            Assert.Equal("aac", result.Metadata.AudioCodec);
            Assert.Equal(sourceHash, await HashAsync(input));
            Assert.True(new FileInfo(result.FilePath).Length > 0);
            output.WriteLine("AVI 4 sec, {0} -> {1} bytes; transcode {2} ms", sourceProbe.Metadata.SizeBytes, result.Metadata.SizeBytes, stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [FfmpegAvailableFact]
    public async Task RealFfmpeg_PreservesSilentVideoAndSkipsCompatibleMp4()
    {
        var root = CreateTempDirectory();
        try
        {
            var compatibleInput = Path.Combine(root, "compatible.mp4");
            await GenerateAsync(root, [
                "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
                "-t", "2", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-movflags", "+faststart", compatibleInput
            ]);
            var silentInput = Path.Combine(root, "silent.webm");
            await GenerateAsync(root, [
                "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24",
                "-t", "2", "-c:v", "libvpx-vp9", "-deadline", "realtime", "-cpu-used", "8", "-an", silentInput
            ]);
            var processor = CreateProcessor(root);

            var compatible = await processor.ProcessAsync(compatibleInput, new TranscodeProfile(), null, CancellationToken.None);
            var silentSource = await processor.ProbeDetailedAsync(silentInput, CancellationToken.None);
            var silentResult = await processor.ProcessAsync(silentInput, new TranscodeProfile(), null, CancellationToken.None, silentSource);
            var silentOutput = await processor.ProbeDetailedAsync(silentResult.FilePath, CancellationToken.None);

            Assert.False(compatible.WasTranscoded);
            Assert.Equal(compatibleInput, compatible.FilePath);
            Assert.False(silentSource.HasAudio);
            Assert.True(silentResult.WasTranscoded);
            Assert.False(silentOutput.HasAudio);
            Assert.True(silentOutput.IsCompatible);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [FfmpegAvailableFact]
    public async Task RealFfmpeg_ProbesVariableFrameRateAndLongerInput()
    {
        var root = CreateTempDirectory();
        try
        {
            var input = Path.Combine(root, "vfr.mp4");
            await GenerateAsync(root, [
                "-f", "lavfi", "-i", "testsrc2=size=160x90:rate=30",
                "-t", "60", "-vf", "select=if(lt(t\\,2)\\,not(mod(n\\,2))\\,not(mod(n\\,5)))",
                "-fps_mode", "vfr", "-an", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", input
            ]);
            var probe = await CreateProcessor(root).ProbeDetailedAsync(input, CancellationToken.None);

            Assert.True(probe.HasVideo);
            Assert.True(probe.Metadata.Duration >= TimeSpan.FromSeconds(59));
            Assert.False(string.IsNullOrWhiteSpace(probe.AverageFrameRate));
            Assert.False(string.IsNullOrWhiteSpace(probe.RealFrameRate));
            Assert.NotEqual(probe.AverageFrameRate, probe.RealFrameRate);
            output.WriteLine("VFR input duration={0}, avg={1}, nominal={2}", probe.Metadata.Duration, probe.AverageFrameRate, probe.RealFrameRate);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static FfmpegMediaProcessor CreateProcessor(string root)
    {
        var ffmpegPath = FfmpegPath ?? throw new InvalidOperationException("VRC_TEST_FFMPEG_PATH is missing.");
        return new(new ExternalProcessRunner(), new EnvironmentToolLocator(ffmpegPath), Path.Combine(root, "processing"));
    }

    private static async Task GenerateAsync(string workingDirectory, IReadOnlyList<string> arguments)
    {
        var result = await new ExternalProcessRunner().RunAsync(new(
            FfmpegPath!, ["-hide_banner", "-loglevel", "error", "-nostdin", "-y", .. arguments],
            TimeSpan.FromMinutes(2), workingDirectory));
        Assert.True(result.ExitCode == 0, result.StandardError);
    }

    private static async Task<string> HashAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream));
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vrc-ffmpeg-integration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class EnvironmentToolLocator(string ffmpegPath) : IMediaToolLocator
    {
        public Task<string?> GetExecutablePathAsync(string toolId, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(toolId == "ffmpeg" ? ffmpegPath : null);
    }

    private sealed class FfmpegAvailableFactAttribute : FactAttribute
    {
        public FfmpegAvailableFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(FfmpegPath) || !File.Exists(FfmpegPath))
                Skip = "Set VRC_TEST_FFMPEG_PATH to run real FFmpeg integration tests.";
        }
    }
}
