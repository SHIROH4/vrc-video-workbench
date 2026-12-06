using System.Globalization;
using System.Text.Json;
using VrcWorkbench.Application;
using VrcWorkbench.Domain.Media;

namespace VrcWorkbench.Media;

public static class MediaProbeJsonParser
{
    public static MediaProbeResult Parse(string filePath, string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var format = root.TryGetProperty("format", out var formatElement) ? formatElement : default;
        var streams = root.TryGetProperty("streams", out var streamArray) && streamArray.ValueKind == JsonValueKind.Array
            ? streamArray.EnumerateArray().Select(ParseStream).ToArray()
            : [];
        var video = streams.FirstOrDefault(stream => stream.CodecType.Equals("video", StringComparison.OrdinalIgnoreCase));
        var audioStreams = streams.Where(stream => stream.CodecType.Equals("audio", StringComparison.OrdinalIgnoreCase)).ToArray();
        var audio = audioStreams.FirstOrDefault();
        var formatName = GetString(format, "format_name");
        var majorBrand = GetString(format, "tags", "major_brand");
        var duration = GetDouble(format, "duration");
        var size = GetLong(format, "size");
        var container = GetContainerName(filePath, formatName, majorBrand);
        var file = new FileInfo(filePath);
        if (size is null && file.Exists) size = file.Length;
        var isCompatible = IsCompatible(filePath, formatName, majorBrand, video, audioStreams);
        var metadata = new MediaMetadata(
            GetString(format, "tags", "title") ?? Path.GetFileNameWithoutExtension(filePath),
            duration is >= 0 ? TimeSpan.FromSeconds(duration.Value) : null,
            video?.Width,
            video?.Height,
            video?.CodecName,
            audio?.CodecName,
            container,
            size);

        return new(filePath, metadata, formatName, majorBrand, video?.PixelFormat,
            video?.AverageFrameRate, video?.RealFrameRate,
            video is not null, audio is not null, isCompatible, streams);
    }

    private static MediaStreamInfo ParseStream(JsonElement element) => new(
        GetInt(element, "index") ?? -1,
        GetString(element, "codec_type") ?? "unknown",
        GetString(element, "codec_name"),
        GetInt(element, "width"),
        GetInt(element, "height"),
        GetString(element, "pix_fmt"),
        GetString(element, "avg_frame_rate"),
        GetString(element, "r_frame_rate"),
        GetInt(element, "sample_rate"),
        GetInt(element, "channels"));

    private static bool IsCompatible(string path, string? formatName, string? majorBrand,
        MediaStreamInfo? video, IReadOnlyList<MediaStreamInfo> audioStreams)
    {
        if (video is null || !string.Equals(video.CodecName, "h264", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(video.PixelFormat, "yuv420p", StringComparison.OrdinalIgnoreCase) ||
            audioStreams.Any(audio => !string.Equals(audio.CodecName, "aac", StringComparison.OrdinalIgnoreCase)))
            return false;

        if (!string.IsNullOrWhiteSpace(majorBrand))
        {
            var brand = majorBrand.Trim().ToLowerInvariant();
            return brand is "isom" or "iso2" or "iso5" or "iso6" or "mp41" or "mp42" or "avc1" or "m4v" or "3gp4" or "3gp5" or "f4v";
        }

        var isMp4Extension = string.Equals(Path.GetExtension(path), ".mp4", StringComparison.OrdinalIgnoreCase);
        return isMp4Extension && (formatName?.Split(',').Contains("mp4", StringComparer.OrdinalIgnoreCase) ?? false);
    }

    private static string? GetContainerName(string filePath, string? formatName, string? majorBrand)
    {
        if (!string.IsNullOrWhiteSpace(majorBrand))
        {
            var brand = majorBrand.Trim().ToLowerInvariant();
            if (brand is "isom" or "iso2" or "iso5" or "iso6" or "mp41" or "mp42" or "avc1" or "m4v" or "3gp4" or "3gp5" or "f4v")
                return "mp4";
            if (brand == "qt") return "mov";
        }
        if (string.Equals(Path.GetExtension(filePath), ".mp4", StringComparison.OrdinalIgnoreCase) &&
            (formatName?.Split(',').Contains("mp4", StringComparer.OrdinalIgnoreCase) ?? false)) return "mp4";
        return formatName?.Split(',').FirstOrDefault()?.Trim();
    }

    private static string? GetString(JsonElement element, params string[] path)
    {
        foreach (var segment in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(segment, out element)) return null;
        }
        return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    }

    private static int? GetInt(JsonElement element, string property)
    {
        var text = GetString(element, property);
        if (text is not null && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedText)) return parsedText;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.TryGetInt32(out var parsed)
            ? parsed
            : null;
    }

    private static long? GetLong(JsonElement element, string property)
    {
        var text = GetString(element, property);
        if (text is not null && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedText)) return parsedText;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.TryGetInt64(out var parsed)
            ? parsed
            : null;
    }

    private static double? GetDouble(JsonElement element, string property)
    {
        var text = GetString(element, property);
        return text is not null && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }
}
