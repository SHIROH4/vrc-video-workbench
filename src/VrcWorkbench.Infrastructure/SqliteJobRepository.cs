using Microsoft.Data.Sqlite;
using VrcWorkbench.Application;
using VrcWorkbench.Domain.Jobs;
using VrcWorkbench.Domain.Media;

namespace VrcWorkbench.Infrastructure;

public sealed class SqliteJobRepository(string databasePath) : IJobRepository
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.GetFullPath(databasePath),
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Shared
    }.ToString();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(new SqliteConnectionStringBuilder(_connectionString).DataSource);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        var currentVersion = (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
        if (currentVersion > 1) throw new InvalidOperationException($"Database version {currentVersion} is newer than this application supports.");
        if (currentVersion == 0)
        {
            command.CommandText = """
            PRAGMA journal_mode = WAL;
            BEGIN IMMEDIATE;
            CREATE TABLE IF NOT EXISTS Jobs (
                Id TEXT NOT NULL PRIMARY KEY,
                SourceKind INTEGER NOT NULL,
                SourceValue TEXT NOT NULL,
                State INTEGER NOT NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                ErrorCode TEXT NULL
            );
            PRAGMA user_version = 1;
            COMMIT;
            """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task AddAsync(UploadJob job, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Jobs (Id, SourceKind, SourceValue, State, CreatedAt, UpdatedAt, ErrorCode)
            VALUES ($id, $kind, $source, $state, $created, $updated, $error);
            """;
        Bind(command, job);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveAsync(UploadJob job, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Jobs SET SourceKind=$kind, SourceValue=$source, State=$state,
                UpdatedAt=$updated, ErrorCode=$error WHERE Id=$id;
            """;
        Bind(command, job);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            throw new KeyNotFoundException($"Job {job.Id} does not exist.");
    }

    public async Task<UploadJob?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, SourceKind, SourceValue, State, CreatedAt, UpdatedAt, ErrorCode FROM Jobs WHERE Id=$id;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadJob(reader) : null;
    }

    public async Task<IReadOnlyList<UploadJob>> GetUnfinishedAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, SourceKind, SourceValue, State, CreatedAt, UpdatedAt, ErrorCode FROM Jobs WHERE State NOT IN ($completed, $failed, $canceled) ORDER BY CreatedAt;";
        command.Parameters.AddWithValue("$completed", (int)JobState.Completed);
        command.Parameters.AddWithValue("$failed", (int)JobState.Failed);
        command.Parameters.AddWithValue("$canceled", (int)JobState.Canceled);
        var jobs = new List<UploadJob>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) jobs.Add(ReadJob(reader));
        return jobs;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static void Bind(SqliteCommand command, UploadJob job)
    {
        command.Parameters.AddWithValue("$id", job.Id.ToString("D"));
        command.Parameters.AddWithValue("$kind", (int)job.Source.Kind);
        command.Parameters.AddWithValue("$source", job.Source.Value);
        command.Parameters.AddWithValue("$state", (int)job.State);
        command.Parameters.AddWithValue("$created", job.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$updated", job.UpdatedAt.ToString("O"));
        command.Parameters.AddWithValue("$error", (object?)job.ErrorCode ?? DBNull.Value);
    }

    private static UploadJob ReadJob(SqliteDataReader reader)
    {
        var kind = (MediaSourceKind)reader.GetInt32(1);
        var source = kind == MediaSourceKind.LocalFile
            ? MediaSource.FromLocalFile(reader.GetString(2))
            : MediaSource.FromHttpUrl(reader.GetString(2));
        return UploadJob.Restore(Guid.Parse(reader.GetString(0)), source, (JobState)reader.GetInt32(3),
            DateTimeOffset.Parse(reader.GetString(4)), DateTimeOffset.Parse(reader.GetString(5)),
            reader.IsDBNull(6) ? null : reader.GetString(6));
    }
}
