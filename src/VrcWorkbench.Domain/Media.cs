namespace VrcWorkbench.Domain.Media;

public enum MediaSourceKind { LocalFile, HttpUrl }

public sealed record MediaSource
{
    private MediaSource(MediaSourceKind kind, string value) { Kind = kind; Value = value; }
    public MediaSourceKind Kind { get; }
    public string Value { get; }

    public static MediaSource FromLocalFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new(MediaSourceKind.LocalFile, Path.GetFullPath(path));
    }

    public static MediaSource FromHttpUrl(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException("Media URL must be HTTP(S) without embedded credentials.", nameof(value));
        return new(MediaSourceKind.HttpUrl, uri.AbsoluteUri);
    }
}

public sealed record MediaMetadata(string? Title, TimeSpan? Duration, int? Width, int? Height,
    string? VideoCodec, string? AudioCodec, string? Container, long? SizeBytes);

public enum VideoQuality { SourceBest, P720, P1080 }

public sealed record TranscodeProfile(int Crf = 20, string Preset = "medium", int AudioBitrateKbps = 192)
{
    public void EnsureValid()
    {
        if (Crf is < 0 or > 51) throw new ArgumentOutOfRangeException(nameof(Crf));
        if (Preset is not ("veryfast" or "medium" or "slow")) throw new ArgumentException("Unsupported preset.", nameof(Preset));
        if (AudioBitrateKbps is < 64 or > 512) throw new ArgumentOutOfRangeException(nameof(AudioBitrateKbps));
    }
}
