using System.Globalization;
using System.Text.Json;

namespace VrcWorkbench.Infrastructure.MediaTools;

public sealed class MediaToolReleaseCatalog(HttpClient httpClient)
{
    private const string GitHubApi = "https://api.github.com/repos";

    public async Task<MediaToolManifest> GetLatestAsync(string toolId, CancellationToken cancellationToken = default)
    {
        var (repository, assetName, licenseName, licenseUrl, archiveKind, executablePath) = toolId switch
        {
            "yt-dlp" => ("yt-dlp/yt-dlp", "yt-dlp.exe", "Unlicense", "https://github.com/yt-dlp/yt-dlp/blob/master/LICENSE", MediaToolArchiveKind.SingleExecutable, "yt-dlp.exe"),
            "ffmpeg" => ("FFmpeg-Builds/FFmpeg-Builds", "ffmpeg-master-latest-win64-gpl.zip", "GNU GPL v2+ build", "https://ffmpeg.org/legal.html", MediaToolArchiveKind.Zip, "bin/ffmpeg.exe"),
            _ => throw new ArgumentOutOfRangeException(nameof(toolId), "No trusted release source is configured for this tool.")
        };

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{GitHubApi}/{repository}/releases/latest");
        request.Headers.UserAgent.ParseAdd("VrcVideoWorkbench/0.1 (+https://github.com/SHIROH4/vrc-video-workbench)");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (!string.Equals(response.RequestMessage?.RequestUri?.Host, "api.github.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The trusted release API redirected outside api.github.com.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

        var release = json.RootElement;
        var assets = release.GetProperty("assets").EnumerateArray().ToArray();
        var asset = assets.FirstOrDefault(item => string.Equals(item.GetProperty("name").GetString(), assetName, StringComparison.Ordinal));
        if (asset.ValueKind == JsonValueKind.Undefined)
            throw new InvalidDataException($"Trusted release {repository} does not contain {assetName}.");

        var digest = asset.TryGetProperty("digest", out var digestElement) ? digestElement.GetString() : null;
        if (string.IsNullOrWhiteSpace(digest) || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            var checksumName = toolId == "yt-dlp" ? "SHA2-256SUMS" : "checksums.sha256";
            var checksumAsset = assets.FirstOrDefault(item => string.Equals(item.GetProperty("name").GetString(), checksumName, StringComparison.Ordinal));
            if (checksumAsset.ValueKind == JsonValueKind.Undefined)
                throw new InvalidDataException($"Trusted release {repository} does not publish a SHA-256 checksum.");
            var checksumUrl = new Uri(checksumAsset.GetProperty("browser_download_url").GetString() ?? throw new InvalidDataException("Checksum URL is missing."));
            EnsureTrustedGitHubUri(checksumUrl);
            var checksumText = await DownloadChecksumAsync(checksumUrl, cancellationToken).ConfigureAwait(false);
            digest = ParseChecksum(checksumText, assetName);
        }

        var downloadUri = new Uri(asset.GetProperty("browser_download_url").GetString() ?? throw new InvalidDataException("Tool download URL is missing."));
        EnsureTrustedGitHubUri(downloadUri);
        var sha256 = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..] : digest;
        var releaseTag = release.GetProperty("tag_name").GetString() ?? "release";
        var version = toolId == "ffmpeg"
            ? $"{ReleaseTimestamp(release)}-{sha256[..12]}"
            : releaseTag;
        var manifest = new MediaToolManifest(toolId, version, downloadUri, sha256, licenseName, new Uri(licenseUrl), "win-x64", archiveKind, executablePath);
        manifest.Validate();
        return manifest;
    }

    private static string ParseChecksum(string checksumText, string filename)
    {
        foreach (var line in checksumText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var columns = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (columns.Length < 2) continue;
            var candidate = columns[^1].TrimStart('*');
            if (string.Equals(candidate, filename, StringComparison.Ordinal)) return columns[0];
        }
        throw new InvalidDataException($"Checksum file does not contain {filename}.");
    }

    private async Task<string> DownloadChecksumAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var finalUri = response.RequestMessage?.RequestUri;
        if (finalUri is null || finalUri.Scheme != Uri.UriSchemeHttps || !IsGitHubHost(finalUri.Host))
            throw new InvalidDataException("The trusted checksum download redirected to an unexpected host.");
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void EnsureTrustedGitHubUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The trusted release catalog returned a non-GitHub download URL.");
    }

    private static bool IsGitHubHost(string host) =>
        string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);

    private static string ReleaseTimestamp(JsonElement release)
    {
        var published = release.TryGetProperty("published_at", out var element) ? element.GetString() : null;
        return DateTimeOffset.TryParse(published, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp)
            ? timestamp.ToUniversalTime().ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture)
            : "latest";
    }
}
