using COSXML;
using COSXML.Auth;
using COSXML.CosException;
using COSXML.Model.Bucket;
using COSXML.Model.Object;
using COSXML.Model.Tag;
using COSXML.Transfer;
using VrcWorkbench.Application;
using VrcWorkbench.Domain.Storage;

namespace VrcWorkbench.Storage.TencentCos;

public sealed class TencentCosSdkClientFactory : ITencentCosClientFactory
{
    public ITencentCosClient Create(string secretId, string secretKey, string region) =>
        new TencentCosSdkClient(secretId, secretKey, region);
}

internal sealed class TencentCosSdkClient : ITencentCosClient
{
    private const long MiB = 1024L * 1024;
    private const long MaxPartSize = 5_000_000_000L;
    private const long MaxObjectSize = 50_000_000_000_000L;
    private readonly CosXmlServer _cos;

    public TencentCosSdkClient(string secretId, string secretKey, string region)
    {
        var config = new CosXmlConfig.Builder()
            .SetRegion(region)
            .IsHttps(true)
            .SetConnectionLimit(16)
            .SetConnectionTimeoutMs(15_000)
            .SetReadWriteTimeoutMs(60_000)
            .Build();
        var credentials = new DefaultQCloudCredentialProvider(secretId, secretKey, 7 * 24 * 60 * 60);
        _cos = new CosXmlServer(config, credentials);
    }

    public async Task ValidateConnectionAsync(UploadTarget target, CancellationToken cancellationToken) =>
        await RunCosAsync(() => _cos.HeadBucket(new HeadBucketRequest(target.Bucket)), cancellationToken).ConfigureAwait(false);

    public async Task UploadAsync(UploadTarget target, ObjectKey key, string path,
        IProgress<TransferProgress>? progress, CancellationToken cancellationToken)
    {
        var length = new FileInfo(path).Length;
        if (length > MaxObjectSize)
            throw new CosStorageException("ObjectTooLarge", "该视频超过 COS 单对象上传限制（50,000 GB）。", false);
        var partSize = Math.Max(8 * MiB, (length + 9_999) / 10_000);
        if (partSize > MaxPartSize)
            throw new CosStorageException("ObjectTooLarge", "该视频超过 COS 单对象上传限制。", false);
        var transferConfig = new TransferConfig
        {
            DivisionForUpload = 16 * MiB,
            SliceSizeForUpload = partSize
        };
        var transferManager = new TransferManager(_cos, transferConfig);
        var upload = new COSXMLUploadTask(target.Bucket, key.Value)
        {
            MaxConcurrent = 3,
            UseResumableUpload = false,
            progressCallback = (completed, total) => progress?.Report(new TransferProgress(completed, total))
        };
        upload.SetSrcPath(path);
        using var registration = cancellationToken.Register(upload.Cancel);
        var uploadOperation = RunCosTaskAsync(() => transferManager.UploadAsync(upload));
        try
        {
            await uploadOperation.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            upload.Cancel();
            try { await uploadOperation.ConfigureAwait(false); }
            catch (Exception) { }
            throw new OperationCanceledException(cancellationToken);
        }
    }

    public async Task<IReadOnlyList<StoredCosObject>> ListObjectsAsync(UploadTarget target, int maxItems,
        CancellationToken cancellationToken)
    {
        var request = new GetBucketRequest(target.Bucket);
        request.SetPrefix(NormalizePrefix(target.KeyPrefix));
        request.SetMaxKeys(maxItems.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var result = await RunCosAsync(() => _cos.GetBucket(request), cancellationToken).ConfigureAwait(false);
        return (result.listBucket.contentsList ?? [])
            .Where(item => !item.key.EndsWith("/", StringComparison.Ordinal))
            .Select(item => new StoredCosObject(new ObjectKey(item.key), item.size,
                DateTimeOffset.TryParse(item.lastModified, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var modified) ? modified : null))
            .ToArray();
    }

    public Task<Uri> CreatePlaybackUrlAsync(UploadTarget target, ObjectKey key, TimeSpan lifetime,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var signature = new PreSignatureStruct
        {
            appid = target.Bucket[(target.Bucket.LastIndexOf('-') + 1)..],
            bucket = target.Bucket,
            region = target.Region,
            key = key.Value,
            httpMethod = "GET",
            isHttps = true,
            signDurationSecond = (long)lifetime.TotalSeconds,
            keyDurationSecond = Math.Max(600, (long)lifetime.TotalSeconds)
        };
        var url = _cos.GenerateSignURL(signature);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new CosStorageException("SignedUrlInvalid", "COS 返回的分享链接无效。", false);
        return Task.FromResult(uri);
    }

    public async Task DeleteAsync(UploadTarget target, ObjectKey key, CancellationToken cancellationToken) =>
        await RunCosAsync(() => _cos.DeleteObject(new DeleteObjectRequest(target.Bucket, key.Value)), cancellationToken)
            .ConfigureAwait(false);

    private static string NormalizePrefix(string prefix) => prefix.Trim('/') is { Length: > 0 } value ? value + "/" : string.Empty;

    private static async Task<T> RunCosAsync<T>(Func<T> operation, CancellationToken cancellationToken)
    {
        try { return await Task.Run(operation, cancellationToken).ConfigureAwait(false); }
        catch (CosServerException exception)
        {
            var transient = exception.statusCode == 429 || exception.statusCode >= 500;
            throw new CosStorageException(transient ? "CosTransient" : "CosRejected",
                transient ? "腾讯云 COS 暂时无法处理请求，请稍后重试。" : "COS 拒绝了请求，请检查密钥、桶权限和地域设置。",
                transient, exception);
        }
        catch (CosClientException exception)
        {
            throw new CosStorageException("CosNetworkFailure", "连接腾讯云 COS 失败，请检查网络后重试。", true, exception);
        }
    }

    private static async Task RunCosAsync(Action operation, CancellationToken cancellationToken)
    {
        try { await Task.Run(operation, cancellationToken).ConfigureAwait(false); }
        catch (CosServerException exception)
        {
            var transient = exception.statusCode == 429 || exception.statusCode >= 500;
            throw new CosStorageException(transient ? "CosTransient" : "CosRejected",
                transient ? "腾讯云 COS 暂时无法处理请求，请稍后重试。" : "COS 拒绝了请求，请检查密钥、桶权限和地域设置。",
                transient, exception);
        }
        catch (CosClientException exception)
        {
            throw new CosStorageException("CosNetworkFailure", "连接腾讯云 COS 失败，请检查网络后重试。", true, exception);
        }
    }

    private static async Task<T> RunCosTaskAsync<T>(Func<Task<T>> operation)
    {
        try { return await operation().ConfigureAwait(false); }
        catch (CosServerException exception)
        {
            var transient = exception.statusCode == 429 || exception.statusCode >= 500;
            throw new CosStorageException(transient ? "CosTransient" : "CosRejected",
                transient ? "腾讯云 COS 暂时无法处理请求，请稍后重试。" : "COS 拒绝了请求，请检查密钥、桶权限和地域设置。",
                transient, exception);
        }
        catch (CosClientException exception)
        {
            throw new CosStorageException("CosNetworkFailure", "连接腾讯云 COS 失败，请检查网络后重试。", true, exception);
        }
    }
}
