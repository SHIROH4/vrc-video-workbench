using VrcWorkbench.Application;
using VrcWorkbench.Domain.Storage;
using VrcWorkbench.Storage.TencentCos;
using System.Text;
using Xunit;

namespace VrcWorkbench.Storage.Tests;

public sealed class TencentCosStorageProviderTests
{
    [Fact]
    public async Task Upload_usesSavedCredentials_createsScopedKey_reportsProgress_andReturnsExpiringUrl()
    {
        var credentials = new MemoryCredentials();
        credentials.Write(TencentCosStorageProvider.SecretIdTarget, "test-id");
        credentials.Write(TencentCosStorageProvider.SecretKeyTarget, "test-secret");
        var client = new FakeCosClient();
        var factory = new FakeFactory(client);
        var provider = new TencentCosStorageProvider(credentials, factory);
        var source = CreateTemporaryVideo();
        var progressValues = new List<TransferProgress>();
        var lifetime = TimeSpan.FromHours(72);

        try
        {
            var receipt = await provider.UploadAsync(source, Target(), new InlineProgress<TransferProgress>(progressValues.Add),
                CancellationToken.None, lifetime);

            Assert.Equal("test-id", factory.LastSecretId);
            Assert.Equal("test-secret", factory.LastSecretKey);
            Assert.Equal("ap-guangzhou", factory.LastRegion);
            Assert.StartsWith("vrc-video-workbench/", receipt.Key.Value, StringComparison.Ordinal);
            Assert.Contains("My video", receipt.Key.Value);
            Assert.Equal("https://share.example/video", receipt.PlaybackUrl.ToString());
            Assert.InRange(receipt.ExpiresAt!.Value - DateTimeOffset.UtcNow, lifetime - TimeSpan.FromSeconds(2), lifetime + TimeSpan.FromSeconds(2));
            Assert.Equal(new TransferProgress(50, 100), Assert.Single(progressValues));
            Assert.Equal(receipt.Key, client.UploadedKey);
        }
        finally { File.Delete(source); }
    }

    [Fact]
    public async Task Upload_truncatesUnicodeFilename_toCosObjectKeyByteLimit()
    {
        var client = new FakeCosClient();
        var provider = CreateProvider(client);
        var source = Path.Combine(Path.GetTempPath(), $"{new string('片', 180)}-{Guid.NewGuid():N}.mp4");
        File.WriteAllBytes(source, [1, 2, 3]);

        try
        {
            var receipt = await provider.UploadAsync(source,
                Target() with { KeyPrefix = new string('p', 512) }, null, CancellationToken.None);

            Assert.InRange(Encoding.UTF8.GetByteCount(receipt.Key.Value), 1, 850);
            receipt.Key.EnsureValid();
        }
        finally { File.Delete(source); }
    }

    [Fact]
    public async Task StorageOperations_validate_list_sign_and_delete_objects()
    {
        var client = new FakeCosClient();
        var provider = CreateProvider(client);
        var key = new ObjectKey("vrc-video-workbench/2026/12/video.mp4");

        await provider.ValidateConnectionAsync(Target(), CancellationToken.None);
        var objects = await provider.ListObjectsAsync(Target(), 50, CancellationToken.None);
        var link = await provider.CreatePlaybackUrlAsync(Target(), key, TimeSpan.FromHours(6), CancellationToken.None);
        await provider.DeleteAsync(Target(), key, CancellationToken.None);

        Assert.True(client.Validated);
        Assert.Equal(50, client.ListLimit);
        Assert.Contains(objects, item => item.Key == key);
        Assert.Equal(TimeSpan.FromHours(6), client.LastSignedUrlLifetime);
        Assert.Equal(key, client.DeletedKey);
        Assert.Equal("https://share.example/video", link.ToString());
    }

    [Fact]
    public async Task Upload_retries_only_transient_failures_with_bounded_attempts()
    {
        var client = new FakeCosClient { TransientUploadFailures = 2 };
        var provider = CreateProvider(client);
        var source = CreateTemporaryVideo();
        try
        {
            await provider.UploadAsync(source, Target(), null, CancellationToken.None);
            Assert.Equal(3, client.UploadAttempts);
        }
        finally { File.Delete(source); }
    }

    [Fact]
    public async Task Upload_does_not_retry_permission_failures()
    {
        var client = new FakeCosClient { UploadException = new CosStorageException("CosRejected", "Safe", false) };
        var provider = CreateProvider(client);
        var source = CreateTemporaryVideo();
        try
        {
            var exception = await Assert.ThrowsAsync<CosStorageException>(() =>
                provider.UploadAsync(source, Target(), null, CancellationToken.None));
            Assert.Equal("CosRejected", exception.Code);
            Assert.Equal(1, client.UploadAttempts);
        }
        finally { File.Delete(source); }
    }

    [Fact]
    public async Task Provider_rejects_missing_credentials_and_out_of_prefix_keys()
    {
        var provider = new TencentCosStorageProvider(new MemoryCredentials(), new FakeFactory(new FakeCosClient()));
        var missing = await Assert.ThrowsAsync<CosStorageException>(() => provider.ValidateConnectionAsync(Target(), CancellationToken.None));
        Assert.Equal("CredentialsMissing", missing.Code);
        var scoped = CreateProvider(new FakeCosClient());

        await Assert.ThrowsAsync<ArgumentException>(() => scoped.DeleteAsync(Target(), new ObjectKey("other/video.mp4"), CancellationToken.None));
    }

    private static TencentCosStorageProvider CreateProvider(FakeCosClient client)
    {
        var credentials = new MemoryCredentials();
        credentials.Write(TencentCosStorageProvider.SecretIdTarget, "id");
        credentials.Write(TencentCosStorageProvider.SecretKeyTarget, "secret");
        return new TencentCosStorageProvider(credentials, new FakeFactory(client));
    }

    private static UploadTarget Target() => new("examplebucket-1250000000", "ap-guangzhou", "vrc-video-workbench");

    private static string CreateTemporaryVideo()
    {
        var path = Path.Combine(Path.GetTempPath(), $"My video-{Guid.NewGuid():N}.mp4");
        File.WriteAllBytes(path, [1, 2, 3, 4]);
        return path;
    }

    private sealed class MemoryCredentials : ICredentialStore
    {
        private readonly Dictionary<string, string> _secrets = [];
        public void Write(string target, string secret) => _secrets[target] = secret;
        public string? Read(string target) => _secrets.GetValueOrDefault(target);
        public void Delete(string target) => _secrets.Remove(target);
    }

    private sealed class FakeFactory(ITencentCosClient client) : ITencentCosClientFactory
    {
        public string? LastSecretId { get; private set; }
        public string? LastSecretKey { get; private set; }
        public string? LastRegion { get; private set; }
        public ITencentCosClient Create(string secretId, string secretKey, string region)
        {
            LastSecretId = secretId;
            LastSecretKey = secretKey;
            LastRegion = region;
            return client;
        }
    }

    private sealed class FakeCosClient : ITencentCosClient
    {
        public bool Validated { get; private set; }
        public int ListLimit { get; private set; }
        public int UploadAttempts { get; private set; }
        public int TransientUploadFailures { get; set; }
        public CosStorageException? UploadException { get; set; }
        public ObjectKey? UploadedKey { get; private set; }
        public ObjectKey? DeletedKey { get; private set; }
        public TimeSpan LastSignedUrlLifetime { get; private set; }

        public Task ValidateConnectionAsync(UploadTarget target, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Validated = true;
            return Task.CompletedTask;
        }

        public Task UploadAsync(UploadTarget target, ObjectKey key, string path,
            IProgress<TransferProgress>? progress, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UploadAttempts++;
            if (UploadException is not null) return Task.FromException(UploadException);
            if (TransientUploadFailures-- > 0)
                return Task.FromException(new CosStorageException("CosTransient", "Retry", true));
            UploadedKey = key;
            progress?.Report(new TransferProgress(50, 100));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<StoredCosObject>> ListObjectsAsync(UploadTarget target, int maxItems, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ListLimit = maxItems;
            IReadOnlyList<StoredCosObject> result = [new StoredCosObject(new ObjectKey("vrc-video-workbench/2026/12/video.mp4"), 100, DateTimeOffset.UtcNow)];
            return Task.FromResult(result);
        }

        public Task<Uri> CreatePlaybackUrlAsync(UploadTarget target, ObjectKey key, TimeSpan lifetime, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastSignedUrlLifetime = lifetime;
            return Task.FromResult(new Uri("https://share.example/video"));
        }

        public Task DeleteAsync(UploadTarget target, ObjectKey key, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DeletedKey = key;
            return Task.CompletedTask;
        }
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
