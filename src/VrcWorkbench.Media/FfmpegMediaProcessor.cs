using System.Globalization;
using System.Text.Json;
using VrcWorkbench.Application;
using VrcWorkbench.Domain.Media;

namespace VrcWorkbench.Media;

public sealed class FfmpegMediaProcessor(
    IExternalProcessRunner processRunner,
    IMediaToolLocator toolLocator,
    string processingRoot) : IMediaProcessor
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan TranscodeTimeout = TimeSpan.FromHours(24);

    public async Task<MediaMetadata> ProbeAsync(string path, CancellationToken cancellationToken) =>
        (await ProbeDetailedAsync(path, cancellationToken).ConfigureAwait(false)).Metadata;

    public async Task<MediaProbeResult> ProbeDetailedAsync(string path, CancellationToken cancellationToken)
    {
        var inputPath = ValidateInput(path);
        var ffmpegPath = await GetFfmpegPathAsync(cancellationToken).ConfigureAwait(false);
        var ffprobePath = Path.Combine(Path.GetDirectoryName(ffmpegPath)!, "ffprobe.exe");
        if (!File.Exists(ffprobePath))
            throw new MediaProcessingException("MediaToolMissing", "未找到 FFprobe，请在设置中安装或更新媒体处理组件。");

        var arguments = new[]
        {
            "-v", "error",
            "-show_entries", "format=format_name,duration,size:format_tags=major_brand,title:stream=index,codec_type,codec_name,profile,width,height,pix_fmt,avg_frame_rate,r_frame_rate,sample_rate,channels",
            "-show_streams", "-show_format", "-of", "json", inputPath
        };
        var result = await processRunner.RunAsync(new(ffprobePath, arguments, ProbeTimeout), cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new MediaProcessingException("MediaProbeFailed", "无法读取视频信息，请确认文件有效且格式受支持。");

        try
        {
            var probe = MediaProbeJsonParser.Parse(inputPath, result.StandardOutput);
            if (!probe.HasVideo)
                throw new MediaProcessingException("VideoStreamMissing", "文件中没有可处理的视频流。");
            return probe;
        }
        catch (JsonException exception)
        {
            throw new MediaProcessingException("MediaProbeInvalid", "FFprobe 返回了无法识别的媒体信息。", exception);
        }
    }

    public async Task<ProcessedMedia> ProcessAsync(string path, TranscodeProfile profile,
        IProgress<double>? progress, CancellationToken cancellationToken, MediaProbeResult? sourceProbe = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.EnsureValid();
        var inputPath = ValidateInput(path);
        if (sourceProbe is not null && !string.Equals(Path.GetFullPath(sourceProbe.FilePath), inputPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The supplied probe result belongs to a different file.", nameof(sourceProbe));
        var inputProbe = sourceProbe ?? await ProbeDetailedAsync(inputPath, cancellationToken).ConfigureAwait(false);
        if (inputProbe.IsCompatible)
            return new(inputPath, inputProbe.Metadata, WasTranscoded: false);

        var ffmpegPath = await GetFfmpegPathAsync(cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(processingRoot);
        var id = Guid.NewGuid().ToString("N");
        var temporaryPath = Path.Combine(processingRoot, $".{id}.partial.mp4");
        var finalPath = Path.Combine(processingRoot, $"{id}.mp4");
        try
        {
            var arguments = new List<string>
            {
                "-hide_banner", "-nostdin", "-y", "-i", inputPath,
                "-map", "0:v:0", "-map", "0:a?", "-map_metadata", "0",
                "-sn", "-dn", "-c:v", "libx264", "-preset", profile.Preset,
                "-crf", profile.Crf.ToString(CultureInfo.InvariantCulture),
                "-pix_fmt", "yuv420p", "-c:a", "aac",
                "-b:a", $"{profile.AudioBitrateKbps}k", "-movflags", "+faststart",
                "-progress", "pipe:1", "-nostats", "-f", "mp4", temporaryPath
            };
            var lineProgress = new InlineProgress<string>(line => ReportProgress(line, inputProbe.Metadata.Duration, progress));
            var process = await processRunner.RunAsync(new(ffmpegPath, arguments, TranscodeTimeout,
                StandardOutputProgress: lineProgress), cancellationToken).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new MediaProcessingException("TranscodeFailed", "视频转码失败；源文件未修改。请检查磁盘空间或更换转码预设。");
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(temporaryPath) || new FileInfo(temporaryPath).Length == 0)
                throw new MediaProcessingException("TranscodeOutputMissing", "FFmpeg 未生成有效的视频文件；源文件未修改。");

            var transcodedProbe = await ProbeDetailedAsync(temporaryPath, cancellationToken).ConfigureAwait(false);
            if (!transcodedProbe.IsCompatible)
                throw new MediaProcessingException("TranscodeOutputIncompatible", "转码结果未达到目标播放格式；源文件未修改。");
            File.Move(temporaryPath, finalPath);
            progress?.Report(1);
            return new(finalPath, transcodedProbe.Metadata, WasTranscoded: true);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    private async Task<string> GetFfmpegPathAsync(CancellationToken cancellationToken)
    {
        var path = await toolLocator.GetExecutablePathAsync("ffmpeg", cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new MediaProcessingException("MediaToolMissing", "FFmpeg 尚未安装，请先在设置中同意并安装媒体处理组件。");
        return Path.GetFullPath(path);
    }

    private static string ValidateInput(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("视频文件不存在。", fullPath);
        if (new FileInfo(fullPath).Length == 0) throw new MediaProcessingException("MediaFileEmpty", "视频文件为空。");
        return fullPath;
    }

    private static void ReportProgress(string line, TimeSpan? duration, IProgress<double>? progress)
    {
        if (progress is null || duration is null || duration <= TimeSpan.Zero) return;
        var separator = line.IndexOf('=');
        if (separator <= 0 || !line.AsSpan(0, separator).SequenceEqual("out_time")) return;
        if (TimeSpan.TryParse(line[(separator + 1)..].Trim(), CultureInfo.InvariantCulture, out var elapsed))
            progress.Report(Math.Clamp(elapsed.TotalSeconds / duration.Value.TotalSeconds, 0, 0.99));
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class InlineProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}

public sealed class MediaProcessingException(string code, string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException)
{
    public string Code { get; } = code;
}
