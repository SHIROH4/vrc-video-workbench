using VrcWorkbench.Domain.Jobs;
using VrcWorkbench.Domain.Media;
using Microsoft.Data.Sqlite;
using Xunit;

namespace VrcWorkbench.Infrastructure.Tests;

public sealed class SqliteJobRepositoryTests
{
    [Fact]
    public async Task Persists_jobs_and_applies_schema_once()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vrc-{Guid.NewGuid():N}", "jobs.db");
        try
        {
            var repository = new SqliteJobRepository(path);
            await repository.InitializeAsync();
            await repository.InitializeAsync();
            var job = UploadJob.Create(MediaSource.FromHttpUrl("https://example.com/video"));
            await repository.AddAsync(job, default);
            job.TransitionTo(JobState.Resolving);
            await repository.SaveAsync(job, default);
            var restored = await repository.GetAsync(job.Id, default);
            Assert.Equal(JobState.Resolving, restored!.State);
            Assert.Equal(job.Source.Value, restored.Source.Value);
            Assert.Single(await repository.GetUnfinishedAsync(default));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }
}
