using VrcWorkbench.Domain.Jobs;
using VrcWorkbench.Domain.Media;
using VrcWorkbench.Domain.Storage;
using Xunit;

namespace VrcWorkbench.Domain.Tests;

public sealed class UploadJobTests
{
    [Fact]
    public void Create_starts_queued_and_preserves_source()
    {
        var source = MediaSource.FromHttpUrl("https://www.bilibili.com/video/BV1234567890");
        var job = UploadJob.Create(source);
        Assert.Equal(JobState.Queued, job.State);
        Assert.Same(source, job.Source);
    }

    [Fact]
    public void Valid_flow_can_skip_transcoding()
    {
        var job = UploadJob.Create(MediaSource.FromLocalFile("sample.mp4"));
        job.TransitionTo(JobState.Probing);
        job.TransitionTo(JobState.Uploading);
        job.TransitionTo(JobState.Completed);
        Assert.Equal(JobState.Completed, job.State);
    }

    [Fact]
    public void Invalid_transition_is_rejected()
    {
        var job = UploadJob.Create(MediaSource.FromLocalFile("sample.mp4"));
        Assert.Throws<InvalidJobTransitionException>(() => job.TransitionTo(JobState.Completed));
    }

    [Fact]
    public void Failure_requires_error_code()
    {
        var job = UploadJob.Create(MediaSource.FromLocalFile("sample.mp4"));
        job.TransitionTo(JobState.Probing);
        Assert.Throws<ArgumentException>(() => job.TransitionTo(JobState.Failed));
        job.TransitionTo(JobState.Failed, errorCode: "media.probe.failed");
        Assert.Equal("media.probe.failed", job.ErrorCode);
    }
}

public sealed class MediaSourceTests
{
    [Theory]
    [InlineData("file:///C:/private.txt")]
    [InlineData("ftp://example.com/video")]
    [InlineData("https://user:pass@example.com/video")]
    public void Rejects_invalid_urls(string value) =>
        Assert.Throws<ArgumentException>(() => MediaSource.FromHttpUrl(value));
}

public sealed class UploadTargetTests
{
    [Fact]
    public void EnsureValid_acceptsCosBucketAndRegion()
    {
        var target = new UploadTarget("examplebucket-1250000000", "ap-guangzhou", "media/videos");
        target.EnsureValid();
    }

    [Theory]
    [InlineData("../bucket-1250000000", "ap-guangzhou", "media")]
    [InlineData("examplebucket-1250000000", "invalid region", "media")]
    [InlineData("examplebucket-1250000000", "ap-guangzhou", "media/../private")]
    [InlineData("examplebucket-1250000000", "ap-guangzhou", "media\\private")]
    public void EnsureValid_rejects_invalidBucketRegionAndKeyPrefix(string bucket, string region, string prefix) =>
        Assert.Throws<ArgumentException>(() => new UploadTarget(bucket, region, prefix).EnsureValid());
}
