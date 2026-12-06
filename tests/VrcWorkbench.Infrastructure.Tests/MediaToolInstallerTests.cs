using System.IO.Compression;
using System.Security.Cryptography;
using VrcWorkbench.Infrastructure.MediaTools;
using Xunit;

namespace VrcWorkbench.Infrastructure.Tests;

public sealed class MediaToolInstallerTests
{
    [Fact]
    public async Task InstallAsync_VerifiesArchiveAndPublishesInstalledTool()
    {
        var bytes = CreateZip(("ffmpeg-N-test-win64-gpl/bin/ffmpeg.exe", "known executable bytes"));
        var root = CreateTempDirectory();
        try
        {
            using var http = CreateHttpClient(bytes);
            var installer = new MediaToolInstaller(http, Path.Combine(root, "tools"));
            var manifest = Manifest(bytes, "bin/ffmpeg.exe");

            var installed = await installer.InstallAsync(manifest, licenseAccepted: true);
            var current = await installer.GetInstalledAsync(manifest.Id);

            Assert.Equal("9.1.0", installed.Version);
            Assert.Equal(installed, current);
            Assert.Equal("known executable bytes", await File.ReadAllTextAsync(installed.ExecutablePath));
            Assert.True(File.Exists(Path.Combine(root, "tools", manifest.Id, "current.json")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task InstallAsync_RejectsPackageWhenLicenseWasNotAccepted()
    {
        var root = CreateTempDirectory();
        try
        {
            using var http = CreateHttpClient([]);
            var installer = new MediaToolInstaller(http, Path.Combine(root, "tools"));
            var manifest = Manifest([], "ffmpeg.exe");

            await Assert.ThrowsAsync<InvalidOperationException>(() => installer.InstallAsync(manifest, licenseAccepted: false));
            Assert.False(Directory.Exists(Path.Combine(root, "tools")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task InstallAsync_RejectsZipSlipAndKeepsCurrentPointerUnchanged()
    {
        var bytes = CreateZip(("../escape.exe", "outside"));
        var root = CreateTempDirectory();
        try
        {
            using var http = CreateHttpClient(bytes);
            var installer = new MediaToolInstaller(http, Path.Combine(root, "tools"));
            var manifest = Manifest(bytes, "ffmpeg.exe");

            await Assert.ThrowsAsync<InvalidDataException>(() => installer.InstallAsync(manifest, licenseAccepted: true));

            Assert.Null(await installer.GetInstalledAsync(manifest.Id));
            Assert.False(File.Exists(Path.Combine(root, "tools", "ffmpeg", "escape.exe")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task InstallAsync_RejectsHashMismatchBeforePublishing()
    {
        var bytes = CreateZip(("ffmpeg.exe", "tampered"));
        var root = CreateTempDirectory();
        try
        {
            using var http = CreateHttpClient(bytes);
            var installer = new MediaToolInstaller(http, Path.Combine(root, "tools"));
            var manifest = Manifest(bytes, "ffmpeg.exe") with { Sha256 = new string('0', 64) };

            await Assert.ThrowsAsync<InvalidDataException>(() => installer.InstallAsync(manifest, licenseAccepted: true));

            Assert.Null(await installer.GetInstalledAsync(manifest.Id));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task InstallAsync_KeepsPreviousVersionWhenUpdateFailsVerification()
    {
        var firstPackage = CreateZip(("bin/ffmpeg.exe", "working version"));
        var secondPackage = CreateZip(("bin/ffmpeg.exe", "tampered version"));
        var root = CreateTempDirectory();
        try
        {
            var handler = new MutableResponseHandler(firstPackage);
            using var http = new HttpClient(handler);
            var installer = new MediaToolInstaller(http, Path.Combine(root, "tools"));
            var firstManifest = Manifest(firstPackage, "bin/ffmpeg.exe");
            var firstInstall = await installer.InstallAsync(firstManifest, licenseAccepted: true);

            handler.Bytes = secondPackage;
            var badUpdate = Manifest(secondPackage, "bin/ffmpeg.exe") with { Version = "9.2.0", Sha256 = new string('0', 64) };
            await Assert.ThrowsAsync<InvalidDataException>(() => installer.InstallAsync(badUpdate, licenseAccepted: true));

            var current = await installer.GetInstalledAsync("ffmpeg");
            Assert.Equal(firstInstall, current);
            Assert.Equal("working version", await File.ReadAllTextAsync(firstInstall.ExecutablePath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static MediaToolManifest Manifest(byte[] package, string executablePath) => new(
        "ffmpeg", "9.1.0", new Uri("https://tools.example.test/ffmpeg.zip"), Convert.ToHexString(SHA256.HashData(package)),
        "GNU LGPL v2.1+", new Uri("https://ffmpeg.org/legal.html"), "win-x64", MediaToolArchiveKind.Zip, executablePath);

    private static byte[] CreateZip(params (string Path, string Contents)[] files)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, contents) in files)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(contents);
            }
        }
        return buffer.ToArray();
    }

    private static HttpClient CreateHttpClient(byte[] bytes) => new(new MutableResponseHandler(bytes));

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vrc-workbench-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class MutableResponseHandler(byte[] bytes) : HttpMessageHandler
    {
        public byte[] Bytes { get; set; } = bytes;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Bytes),
                RequestMessage = request
            };
            return Task.FromResult(response);
        }
    }
}
