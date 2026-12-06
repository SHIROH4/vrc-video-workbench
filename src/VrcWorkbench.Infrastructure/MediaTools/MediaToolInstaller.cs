using System.IO.Compression;
using System.Security.Cryptography;
using VrcWorkbench.Application;

namespace VrcWorkbench.Infrastructure.MediaTools;

public interface IMediaToolInstaller
{
    Task<InstalledMediaTool> InstallAsync(MediaToolManifest manifest, bool licenseAccepted, CancellationToken cancellationToken = default);
    Task<InstalledMediaTool?> GetInstalledAsync(string toolId, CancellationToken cancellationToken = default);
}

public sealed class MediaToolInstaller(HttpClient httpClient, string toolsRoot) : IMediaToolInstaller, IMediaToolLocator
{
    private const long MaxDownloadBytes = 350L * 1024 * 1024;
    private const long MaxExpandedBytes = 800L * 1024 * 1024;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, VerifiedExecutable> _verifiedExecutables = new(StringComparer.OrdinalIgnoreCase);

    public async Task<InstalledMediaTool> InstallAsync(MediaToolManifest manifest, bool licenseAccepted, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        manifest.Validate();
        if (!licenseAccepted) throw new InvalidOperationException("The tool license must be accepted before installation.");

        var toolRoot = Path.GetFullPath(Path.Combine(toolsRoot, manifest.Id));
        Directory.CreateDirectory(toolRoot);
        var gate = Locks.GetOrAdd(toolRoot, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var versionRoot = Path.Combine(toolRoot, manifest.Version);
            var installedManifestPath = Path.Combine(versionRoot, ".manifest.json");
            if (File.Exists(installedManifestPath))
            {
                var installed = await GetInstalledAsync(manifest.Id, cancellationToken).ConfigureAwait(false);
                var installedMetadata = await ReadInstalledMetadataAsync(installedManifestPath, cancellationToken).ConfigureAwait(false);
                if (installed is not null && installed.Version == manifest.Version &&
                    string.Equals(installedMetadata.PackageSha256, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    return installed;
                }
            }

            var stagingRoot = Path.Combine(toolRoot, $".staging-{Guid.NewGuid():N}");
            Directory.CreateDirectory(stagingRoot);
            var downloadPath = Path.Combine(stagingRoot, "package.download");
            try
            {
                await DownloadAsync(manifest.DownloadUri, downloadPath, cancellationToken).ConfigureAwait(false);
                var packageHash = await ComputeSha256Async(downloadPath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(packageHash, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"SHA-256 validation failed for {manifest.Id} {manifest.Version}.");

                var payloadRoot = Path.Combine(stagingRoot, "payload");
                Directory.CreateDirectory(payloadRoot);
                if (manifest.ArchiveKind == MediaToolArchiveKind.Zip)
                    ExtractZipSafely(downloadPath, payloadRoot);
                else
                {
                    var filename = Path.GetFileName(manifest.ExecutableRelativePath);
                    File.Copy(downloadPath, Path.Combine(payloadRoot, filename));
                }

                var installedExecutableRelativePath = LocateExecutableRelativePath(payloadRoot, manifest);
                var stagedExecutablePath = ResolveInside(payloadRoot, installedExecutableRelativePath);
                if (!File.Exists(stagedExecutablePath))
                    throw new InvalidDataException($"Package does not contain {manifest.ExecutableRelativePath}.");
                var executableHash = await ComputeSha256Async(stagedExecutablePath, cancellationToken).ConfigureAwait(false);
                var installedMetadata = new InstalledMetadata(manifest.Version, installedExecutableRelativePath, manifest.Sha256, executableHash);
                await using (var metadataStream = new FileStream(Path.Combine(payloadRoot, ".manifest.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
                    await System.Text.Json.JsonSerializer.SerializeAsync(metadataStream, installedMetadata, cancellationToken: cancellationToken).ConfigureAwait(false);
                File.Delete(downloadPath);

                var backupRoot = Directory.Exists(versionRoot) ? versionRoot + $".backup-{Guid.NewGuid():N}" : null;
                if (backupRoot is not null) Directory.Move(versionRoot, backupRoot);
                try
                {
                    Directory.Move(payloadRoot, versionRoot);
                    await SetCurrentVersionAsync(toolRoot, manifest.Version, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    if (Directory.Exists(versionRoot)) Directory.Delete(versionRoot, recursive: true);
                    if (backupRoot is not null && Directory.Exists(backupRoot)) Directory.Move(backupRoot, versionRoot);
                    throw;
                }
                if (backupRoot is not null && Directory.Exists(backupRoot))
                {
                    try { Directory.Delete(backupRoot, recursive: true); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* The active install is valid; stale backup cleanup can be retried later. */ }
                }
                return new(manifest.Id, manifest.Version, ResolveInside(versionRoot, installedExecutableRelativePath), executableHash, packageHash);
            }
            finally
            {
                if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, recursive: true);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<InstalledMediaTool?> GetInstalledAsync(string toolId, CancellationToken cancellationToken = default)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(toolId, "^[a-z0-9][a-z0-9-]{0,39}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            throw new ArgumentException("Tool id is invalid.", nameof(toolId));
        var toolRoot = Path.GetFullPath(Path.Combine(toolsRoot, toolId));
        var pointerPath = Path.Combine(toolRoot, "current.json");
        if (!File.Exists(pointerPath)) return null;
        await using var pointerStream = File.OpenRead(pointerPath);
        var pointer = await System.Text.Json.JsonSerializer.DeserializeAsync<CurrentVersion>(
            pointerStream, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (pointer is null || !System.Text.RegularExpressions.Regex.IsMatch(pointer.Version, "^[A-Za-z0-9][A-Za-z0-9.+_-]{0,63}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant) ||
            !IsSha256(pointer.Sha256) || !IsSha256(pointer.PackageSha256) || string.IsNullOrWhiteSpace(pointer.ExecutableRelativePath)) return null;
        var executablePath = ResolveInside(toolRoot, Path.Combine(pointer.Version, pointer.ExecutableRelativePath));
        if (!File.Exists(executablePath)) return null;
        var executableInfo = new FileInfo(executablePath);
        if (_verifiedExecutables.TryGetValue(executablePath, out var cached) &&
            cached.Length == executableInfo.Length && cached.LastWriteTimeUtc == executableInfo.LastWriteTimeUtc &&
            string.Equals(cached.PackageSha256, pointer.PackageSha256, StringComparison.OrdinalIgnoreCase))
            return cached.Tool;

        var actualHash = await ComputeSha256Async(executablePath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(actualHash, pointer.Sha256, StringComparison.OrdinalIgnoreCase)) return null;
        var installed = new InstalledMediaTool(toolId, pointer.Version, executablePath, actualHash, pointer.PackageSha256);
        _verifiedExecutables[executablePath] = new(executableInfo.Length, executableInfo.LastWriteTimeUtc, pointer.PackageSha256, installed);
        return installed;
    }

    public async Task<string?> GetExecutablePathAsync(string toolId, CancellationToken cancellationToken = default) =>
        (await GetInstalledAsync(toolId, cancellationToken).ConfigureAwait(false))?.ExecutablePath;

    private async Task DownloadAsync(Uri uri, string destination, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("Tool downloads must remain on HTTPS after redirects.");
        if (response.Content.Headers.ContentLength is > MaxDownloadBytes)
            throw new InvalidDataException("The tool package exceeds the 350 MiB download limit.");
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[128 * 1024];
        long total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > MaxDownloadBytes) throw new InvalidDataException("The tool package exceeds the 350 MiB download limit.");
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    private static void ExtractZipSafely(string archivePath, string destination)
    {
        var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count > 20_000) throw new InvalidDataException("The tool archive contains too many entries.");
        long expandedBytes = 0;
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var outputPath = Path.GetFullPath(Path.Combine(destination, entry.FullName));
            if (!outputPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The tool archive contains a path outside its installation directory.");
            var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixType == 0xA000) throw new InvalidDataException("Symbolic links are not allowed in tool archives.");
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            using var input = entry.Open();
            using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[128 * 1024];
            while (true)
            {
                var read = input.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                expandedBytes += read;
                if (expandedBytes > MaxExpandedBytes) throw new InvalidDataException("The expanded tool archive exceeds the 800 MiB limit.");
                output.Write(buffer, 0, read);
            }
        }
    }

    private static string ResolveInside(string root, string relativePath)
    {
        var fullRoot = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(root, relativePath));
        if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Path must remain inside the tool installation directory.", nameof(relativePath));
        return fullPath;
    }

    private static string LocateExecutableRelativePath(string root, MediaToolManifest manifest)
    {
        var expected = ResolveInside(root, manifest.ExecutableRelativePath);
        if (File.Exists(expected)) return manifest.ExecutableRelativePath;
        if (manifest.ArchiveKind != MediaToolArchiveKind.Zip) return manifest.ExecutableRelativePath;

        var expectedSuffix = manifest.ExecutableRelativePath.Replace('\\', '/');
        var matches = Directory.EnumerateFiles(root, Path.GetFileName(expectedSuffix), SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path))
            .Where(relative =>
            {
                var normalized = relative.Replace('\\', '/');
                var expectedSegments = expectedSuffix.Split('/');
                var actualSegments = normalized.Split('/');
                return actualSegments.Length == expectedSegments.Length + 1 &&
                    normalized.EndsWith('/' + expectedSuffix, StringComparison.OrdinalIgnoreCase);
            })
            .ToArray();
        return matches.Length == 1
            ? matches[0]
            : throw new InvalidDataException($"Package must contain exactly one {manifest.ExecutableRelativePath} entry, optionally under one archive root folder.");
    }

    private static async Task SetCurrentVersionAsync(string toolRoot, string version, CancellationToken cancellationToken)
    {
        var pointerPath = Path.Combine(toolRoot, "current.json");
        var tempPath = pointerPath + $".{Guid.NewGuid():N}.tmp";
        var installedManifest = Path.Combine(toolRoot, version, ".manifest.json");
        var metadata = await ReadInstalledMetadataAsync(installedManifest, cancellationToken).ConfigureAwait(false);
        var pointer = new CurrentVersion(version, metadata.ExecutableRelativePath, metadata.ExecutableSha256, metadata.PackageSha256);
        await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            await System.Text.Json.JsonSerializer.SerializeAsync(stream, pointer, cancellationToken: cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, pointerPath, overwrite: true);
    }

    private static bool IsSha256(string value) => System.Text.RegularExpressions.Regex.IsMatch(value, "^[a-fA-F0-9]{64}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<InstalledMetadata> ReadInstalledMetadataAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return await System.Text.Json.JsonSerializer.DeserializeAsync<InstalledMetadata>(stream, cancellationToken: cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("Installed tool metadata is invalid.");
    }

    private sealed record CurrentVersion(string Version, string ExecutableRelativePath, string Sha256, string PackageSha256);
    private sealed record InstalledMetadata(string Version, string ExecutableRelativePath, string PackageSha256, string ExecutableSha256);
    private sealed record VerifiedExecutable(long Length, DateTime LastWriteTimeUtc, string PackageSha256, InstalledMediaTool Tool);
}
