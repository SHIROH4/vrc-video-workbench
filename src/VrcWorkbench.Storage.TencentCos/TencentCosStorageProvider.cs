using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using VrcWorkbench.Application;
using VrcWorkbench.Domain.Storage;

namespace VrcWorkbench.Storage.TencentCos;

public interface ITencentCosClientFactory
{
    ITencentCosClient Create(string secretId, string secretKey, string region);
}

public interface ITencentCosClient
{
    Task ValidateConnectionAsync(UploadTarget target, CancellationToken cancellationToken);
    Task UploadAsync(UploadTarget target, ObjectKey key, string path,
        IProgress<TransferProgress>? progress, CancellationToken cancellationToken);
    Task<IReadOnlyList<StoredCosObject>> ListObjectsAsync(UploadTarget target, int maxItems, CancellationToken cancellationToken);
    Task<Uri> CreatePlaybackUrlAsync(UploadTarget target, ObjectKey key, TimeSpan lifetime, CancellationToken cancellationToken);
    Task DeleteAsync(UploadTarget target, ObjectKey key, CancellationToken cancellationToken);
}

public sealed class TencentCosStorageProvider(ICredentialStore credentialStore, ITencentCosClientFactory clientFactory) : IObjectStorageProvider
{
    public const string SecretIdTarget = "VrcVideoWorkbench/TencentCos/SecretId";
    public const string SecretKeyTarget = "VrcVideoWorkbench/TencentCos/SecretKey";
    private static readonly Regex UnsafeFilenameCharacters = new("[^\\p{L}\\p{N}._ -]", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public async Task<UploadReceipt> UploadAsync(string path, UploadTarget target,
        IProgress<TransferProgress>? progress, CancellationToken cancellationToken, TimeSpan? playbackLinkLifetime = null)
    {
        target.EnsureValid();
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath)) throw new CosStorageException("SourceMissing", "找不到要上传的视频文件，请重新选择或下载。", false);
        var key = CreateObjectKey(target, fullPath);
        var client = CreateClient(target);
        await RetryAsync(() => client.UploadAsync(target, key, fullPath, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
        var lifetime = playbackLinkLifetime ?? TimeSpan.FromHours(24);
        if (lifetime < TimeSpan.FromHours(1) || lifetime > TimeSpan.FromDays(7))
            throw new ArgumentOutOfRangeException(nameof(playbackLinkLifetime));
        var url = await RetryAsync(() => client.CreatePlaybackUrlAsync(target, key, lifetime, cancellationToken), cancellationToken).ConfigureAwait(false);
        return new(key, url, DateTimeOffset.UtcNow.Add(lifetime));
    }

    public Task ValidateConnectionAsync(UploadTarget target, CancellationToken cancellationToken)
    {
        target.EnsureValid();
        return RetryAsync(() => CreateClient(target).ValidateConnectionAsync(target, cancellationToken), cancellationToken);
    }

    public Task<IReadOnlyList<StoredCosObject>> ListObjectsAsync(UploadTarget target, int maxItems, CancellationToken cancellationToken)
    {
        target.EnsureValid();
        if (maxItems is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(maxItems));
        return RetryAsync(() => CreateClient(target).ListObjectsAsync(target, maxItems, cancellationToken), cancellationToken);
    }

    public Task<Uri> CreatePlaybackUrlAsync(UploadTarget target, ObjectKey key, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        target.EnsureValid();
        key.EnsureValid();
        EnsureKeyWithinPrefix(target, key);
        if (lifetime < TimeSpan.FromHours(1) || lifetime > TimeSpan.FromDays(7))
            throw new ArgumentOutOfRangeException(nameof(lifetime), "Playback links must expire between one hour and seven days.");
        return RetryAsync(() => CreateClient(target).CreatePlaybackUrlAsync(target, key, lifetime, cancellationToken), cancellationToken);
    }

    public Task DeleteAsync(UploadTarget target, ObjectKey key, CancellationToken cancellationToken)
    {
        target.EnsureValid();
        key.EnsureValid();
        EnsureKeyWithinPrefix(target, key);
        return RetryAsync(() => CreateClient(target).DeleteAsync(target, key, cancellationToken), cancellationToken);
    }

    private ITencentCosClient CreateClient(UploadTarget target)
    {
        var secretId = credentialStore.Read(SecretIdTarget);
        var secretKey = credentialStore.Read(SecretKeyTarget);
        if (string.IsNullOrWhiteSpace(secretId) || string.IsNullOrWhiteSpace(secretKey))
            throw new CosStorageException("CredentialsMissing", "请先在设置中保存腾讯云 SecretId 和 SecretKey。", false);
        return clientFactory.Create(secretId, secretKey, target.Region);
    }

    private static ObjectKey CreateObjectKey(UploadTarget target, string path)
    {
        var basename = Path.GetFileNameWithoutExtension(path);
        basename = UnsafeFilenameCharacters.Replace(basename, "_").Trim(' ', '.');
        if (string.IsNullOrWhiteSpace(basename)) basename = "video";
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension.Length is < 2 or > 8 || extension.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '.'))
            extension = ".mp4";
        var datePath = DateTimeOffset.UtcNow.ToString("yyyy/MM", CultureInfo.InvariantCulture);
        var prefix = target.KeyPrefix.Trim('/');
        var uniqueName = $"{Guid.NewGuid():N}-";
        var keyPrefix = string.Join('/', new[] { prefix, datePath, uniqueName }.Where(part => part.Length > 0));
        var separatorBytes = keyPrefix.Length > 0 ? 1 : 0;
        var basenameBudget = 850 - Encoding.UTF8.GetByteCount(keyPrefix) - separatorBytes - Encoding.UTF8.GetByteCount(extension);
        var safeBasename = new StringBuilder();
        var usedBytes = 0;
        foreach (var rune in basename.EnumerateRunes())
        {
            if (usedBytes + rune.Utf8SequenceLength > basenameBudget) break;
            safeBasename.Append(rune.ToString());
            usedBytes += rune.Utf8SequenceLength;
        }
        if (safeBasename.Length == 0) safeBasename.Append("video");
        var key = string.Join('/', new[] { prefix, datePath, $"{uniqueName}{safeBasename}{extension}" }.Where(part => part.Length > 0));
        var result = new ObjectKey(key);
        result.EnsureValid();
        return result;
    }

    private static void EnsureKeyWithinPrefix(UploadTarget target, ObjectKey key)
    {
        var prefix = target.KeyPrefix.Trim('/');
        if (prefix.Length > 0 && !key.Value.StartsWith(prefix + "/", StringComparison.Ordinal))
            throw new ArgumentException("COS object is outside the configured key prefix.", nameof(key));
    }

    private static async Task RetryAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await RetryAsync(async () => { await action().ConfigureAwait(false); return true; }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<T> RetryAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return await action().ConfigureAwait(false); }
            catch (CosStorageException exception) when (exception.IsTransient && attempt < 2)
            {
                var delay = TimeSpan.FromMilliseconds(250 * (1 << attempt) + Random.Shared.Next(0, 150));
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}

public sealed class CosStorageException(string code, string message, bool isTransient, Exception? innerException = null)
    : Exception(message, innerException)
{
    public string Code { get; } = code;
    public bool IsTransient { get; } = isTransient;
}
