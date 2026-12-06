using System.Text.RegularExpressions;

namespace VrcWorkbench.Infrastructure.MediaTools;

public enum MediaToolArchiveKind
{
    SingleExecutable,
    Zip
}

public sealed record MediaToolManifest(
    string Id,
    string Version,
    Uri DownloadUri,
    string Sha256,
    string LicenseName,
    Uri LicenseUri,
    string Architecture,
    MediaToolArchiveKind ArchiveKind,
    string ExecutableRelativePath)
{
    public void Validate()
    {
        if (!Regex.IsMatch(Id, "^[a-z0-9][a-z0-9-]{0,39}$", RegexOptions.CultureInvariant))
            throw new ArgumentException("Tool id must contain lowercase letters, numbers, or hyphens.", nameof(Id));
        if (string.IsNullOrWhiteSpace(Version) || !Regex.IsMatch(Version, "^[A-Za-z0-9][A-Za-z0-9.+_-]{0,63}$", RegexOptions.CultureInvariant))
            throw new ArgumentException("Tool version is invalid.", nameof(Version));
        if (DownloadUri.Scheme != Uri.UriSchemeHttps || LicenseUri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Tool and license URLs must use HTTPS.");
        if (!Regex.IsMatch(Sha256, "^[a-fA-F0-9]{64}$", RegexOptions.CultureInvariant))
            throw new ArgumentException("SHA-256 must contain exactly 64 hexadecimal characters.", nameof(Sha256));
        if (string.IsNullOrWhiteSpace(LicenseName) || string.IsNullOrWhiteSpace(Architecture))
            throw new ArgumentException("License and architecture metadata are required.");
        if (string.IsNullOrWhiteSpace(ExecutableRelativePath) || Path.IsPathRooted(ExecutableRelativePath))
            throw new ArgumentException("Executable path must be relative to the installed tool directory.", nameof(ExecutableRelativePath));
        if (!Enum.IsDefined(ArchiveKind)) throw new ArgumentOutOfRangeException(nameof(ArchiveKind));
        if (ArchiveKind == MediaToolArchiveKind.SingleExecutable && ExecutableRelativePath.IndexOfAny(['/', '\\']) >= 0)
            throw new ArgumentException("A single executable package must install to the tool directory root.", nameof(ExecutableRelativePath));
    }
}

public sealed record InstalledMediaTool(string Id, string Version, string ExecutablePath, string Sha256, string PackageSha256);
