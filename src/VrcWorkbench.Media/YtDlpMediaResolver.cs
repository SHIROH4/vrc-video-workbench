using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using VrcWorkbench.Application;
using VrcWorkbench.Domain.Media;

namespace VrcWorkbench.Media;

public sealed class YtDlpMediaResolver(
    IExternalProcessRunner processRunner,
    IMediaToolLocator toolLocator) : IMediaResolver
{
    private static readonly TimeSpan ResolveTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromHours(24);

    public async Task<ResolvedMedia> ResolveAsync(MediaSource source, VideoQuality quality,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Kind != MediaSourceKind.HttpUrl)
            throw new ArgumentException("Only HTTP video URLs can be resolved.", nameof(source));
        ValidatePublicUrl(source.Value);
        var executable = await GetExecutableAsync("yt-dlp", cancellationToken).ConfigureAwait(false);
        var request = new ExternalProcessRequest(executable,
        [
            "--ignore-config", "--no-cache-dir", "--no-playlist", "--no-warnings", "--no-call-home",
            "--dump-single-json", "--skip-download", source.Value
        ], ResolveTimeout);
        var result = await processRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw MapFailure(result.StandardError + "\n" + result.StandardOutput);

        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("_type", out var type) &&
                type.ValueKind == JsonValueKind.String && type.GetString() is "playlist" or "multi_video")
                throw new MediaResolutionException("PlaylistUnsupported", "当前版本只接收单个视频链接，请打开具体视频页面后重试。");

            var title = GetString(root, "title");
            var duration = GetDouble(root, "duration");
            var width = GetInt(root, "width");
            var height = GetInt(root, "height");
            var videoCodec = GetString(root, "vcodec");
            var audioCodec = GetString(root, "acodec");
            var container = GetString(root, "ext");
            var size = GetLong(root, "filesize") ?? GetLong(root, "filesize_approx");
            var availableHeights = root.TryGetProperty("formats", out var formats) && formats.ValueKind == JsonValueKind.Array
                ? formats.EnumerateArray().Select(format => GetInt(format, "height"))
                    .Where(value => value is > 0).Select(value => value!.Value).Distinct().Order().ToArray()
                : [];
            var maximumHeight = availableHeights.LastOrDefault();
            if (maximumHeight == 0) maximumHeight = height ?? 0;
            var metadata = new MediaMetadata(title, duration is null ? null : TimeSpan.FromSeconds(Math.Max(0, duration.Value)),
                width, height, videoCodec, audioCodec, container, size);
            return new(source, quality, metadata, maximumHeight > 0 ? maximumHeight : null, availableHeights);
        }
        catch (JsonException)
        {
            throw new MediaResolutionException("InvalidMetadata", "平台返回的信息无法识别。请更新视频解析组件后重试。");
        }
    }

    public async Task<string> DownloadAsync(ResolvedMedia media, string destinationDirectory,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(media);
        ValidatePublicUrl(media.Source.Value);
        var executable = await GetExecutableAsync("yt-dlp", cancellationToken).ConfigureAwait(false);
        var ffmpeg = await toolLocator.GetExecutablePathAsync("ffmpeg", cancellationToken).ConfigureAwait(false);
        if (ffmpeg is null)
            throw new MediaResolutionException("MediaToolMissing", "高画质下载需要 FFmpeg 合并音视频流。请先到设置安装媒体处理组件。");
        var root = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(root);
        var taskDirectory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(taskDirectory);
        try
        {
            var outputTemplate = Path.Combine(taskDirectory, "%(id)s.%(ext)s");
            var request = new ExternalProcessRequest(executable,
            [
                "--ignore-config", "--no-cache-dir", "--no-playlist", "--no-warnings", "--no-call-home",
                "--newline", "--progress", "--progress-delta", "1", "--progress-template",
                "download:%(progress._percent_str)s", "--format", GetFormatSelector(media.Quality),
                "--ffmpeg-location", ffmpeg, "--output", outputTemplate, "--merge-output-format", "mp4", media.Source.Value
            ], DownloadTimeout, taskDirectory, StandardOutputProgress: new DownloadProgress(progress));
            var result = await processRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
                throw MapFailure(result.StandardError + "\n" + result.StandardOutput);

            var output = Directory.EnumerateFiles(taskDirectory)
                .Where(path => IsVideoFile(path) && !path.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                .Select(path => new FileInfo(path)).Where(file => file.Length > 0)
                .OrderByDescending(file => file.LastWriteTimeUtc).FirstOrDefault();
            if (output is null)
                throw new MediaResolutionException("DownloadOutputMissing", "下载已结束，但没有找到可用的视频文件。请重试或更新视频解析组件。");
            return output.FullName;
        }
        catch
        {
            if (Directory.Exists(taskDirectory))
            {
                try { Directory.Delete(taskDirectory, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    private async Task<string> GetExecutableAsync(string toolId, CancellationToken cancellationToken)
    {
        var path = await toolLocator.GetExecutablePathAsync(toolId, cancellationToken).ConfigureAwait(false);
        if (path is null)
            throw new MediaResolutionException("MediaToolMissing", "尚未安装视频解析组件。请到设置中安装 yt-dlp 后重试。");
        return path;
    }

    private static string GetFormatSelector(VideoQuality quality) => quality switch
    {
        VideoQuality.P720 => "bv*[height<=720]+ba/b[height<=720]",
        VideoQuality.P1080 => "bv*[height<=1080]+ba/b[height<=1080]",
        VideoQuality.SourceBest => "bv*+ba/b",
        _ => throw new ArgumentOutOfRangeException(nameof(quality))
    };

    private static void ValidatePublicUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
            throw new MediaResolutionException("InvalidUrl", "链接格式无效。请粘贴公开的视频页面链接。");
        var host = uri.DnsSafeHost.Trim('[', ']');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            IPAddress.TryParse(host, out var address) && IsNonPublicAddress(address))
            throw new MediaResolutionException("UnsafeUrl", "不支持访问本机或内网地址，请输入公开的视频页面链接。");
    }

    private static bool IsNonPublicAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        var bytes = address.MapToIPv6().GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var v4 = address.GetAddressBytes();
            return v4[0] == 10 || v4[0] == 127 || v4[0] == 0 || v4[0] == 169 && v4[1] == 254 ||
                v4[0] == 172 && v4[1] is >= 16 and <= 31 || v4[0] == 192 && v4[1] == 168;
        }
        return (bytes[0] & 0xfe) == 0xfc || bytes[0] == 0xfe && (bytes[1] & 0xc0) == 0x80;
    }

    private static MediaResolutionException MapFailure(string output)
    {
        var value = output.ToLowerInvariant();
        if (value.Contains("sign in", StringComparison.Ordinal) || value.Contains("login", StringComparison.Ordinal) ||
            value.Contains("private video", StringComparison.Ordinal) || value.Contains("authentication", StringComparison.Ordinal))
            return new("AuthenticationRequired", "该视频需要登录或当前账号无权访问。请确认你有访问权限后重试。");
        if (value.Contains("not available in your country", StringComparison.Ordinal) || value.Contains("geo-restricted", StringComparison.Ordinal) ||
            value.Contains("region", StringComparison.Ordinal) && value.Contains("restrict", StringComparison.Ordinal))
            return new("RegionRestricted", "该视频在当前地区不可用。应用不会绕过平台的地区限制。");
        if (value.Contains("requested format is not available", StringComparison.Ordinal) || value.Contains("no video formats found", StringComparison.Ordinal))
            return new("FormatUnavailable", "平台没有提供所选画质。请改选更低画质或“来源最高”后重试。");
        if (value.Contains("unsupported url", StringComparison.Ordinal) || value.Contains("no suitable extractor", StringComparison.Ordinal))
            return new("UnsupportedPlatform", "暂不支持此链接或平台页面格式已变化。请更新视频解析组件后重试。");
        if (value.Contains("http error 429", StringComparison.Ordinal) || value.Contains("too many requests", StringComparison.Ordinal))
            return new("RateLimited", "平台请求过于频繁，请稍后重试。");
        if (value.Contains("http error 404", StringComparison.Ordinal) || value.Contains("video unavailable", StringComparison.Ordinal) ||
            value.Contains("deleted", StringComparison.Ordinal))
            return new("VideoUnavailable", "视频已删除、失效或暂时不可用。");
        if (value.Contains("unable to download", StringComparison.Ordinal) || value.Contains("timed out", StringComparison.Ordinal) ||
            value.Contains("connection", StringComparison.Ordinal) || value.Contains("ssl", StringComparison.Ordinal))
            return new("NetworkFailure", "网络连接失败。请检查网络或代理设置后重试。");
        return new("PlatformFailure", "视频解析失败。平台可能暂时不可用，请更新视频解析组件后重试。");
    }

    private static bool IsVideoFile(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".mp4" or ".mkv" or ".webm" or ".mov" or ".flv" or ".avi" or ".m4v";

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static int? GetInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : null;
    private static long? GetLong(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : null;
    private static double? GetDouble(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;

    private sealed class DownloadProgress(IProgress<double>? progress) : IProgress<string>
    {
        private static readonly Regex Percent = new(@"(?<percent>\d{1,3}(?:\.\d+)?)%", RegexOptions.CultureInvariant | RegexOptions.Compiled);
        public void Report(string value)
        {
            var match = Percent.Match(value);
            if (match.Success && double.TryParse(match.Groups["percent"].Value, NumberStyles.Number,
                    CultureInfo.InvariantCulture, out var percent))
                progress?.Report(Math.Clamp(percent / 100d, 0d, 1d));
        }
    }
}

public sealed class MediaResolutionException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
