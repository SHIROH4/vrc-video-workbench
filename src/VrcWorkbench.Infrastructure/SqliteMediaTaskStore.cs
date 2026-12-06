using Microsoft.Data.Sqlite;
using VrcWorkbench.Application;
using VrcWorkbench.Domain.Media;

namespace VrcWorkbench.Infrastructure;

public sealed class SqliteMediaTaskStore(string databasePath) : IMediaTaskStore
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.GetFullPath(databasePath),
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Shared
    }.ToString();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var dataSource = new SqliteConnectionStringBuilder(_connectionString).DataSource;
        var directory = Path.GetDirectoryName(dataSource);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS MediaTasks (
                Id TEXT NOT NULL PRIMARY KEY,
                CreatedAt TEXT NOT NULL,
                Name TEXT NOT NULL,
                Source TEXT NOT NULL,
                SourceType TEXT NOT NULL,
                State TEXT NOT NULL,
                Detail TEXT NOT NULL,
                MediaSummary TEXT NULL,
                OutputFilePath TEXT NULL,
                ProgressPercent INTEGER NOT NULL,
                Quality INTEGER NOT NULL,
                RemoteObjectKey TEXT NULL,
                ShareUrl TEXT NULL,
                ShareUrlExpiresAt TEXT NULL
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveAsync(MediaTaskSnapshot task, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO MediaTasks (Id, CreatedAt, Name, Source, SourceType, State, Detail, MediaSummary,
                OutputFilePath, ProgressPercent, Quality, RemoteObjectKey, ShareUrl, ShareUrlExpiresAt)
            VALUES ($id, $created, $name, $source, $sourceType, $state, $detail, $mediaSummary,
                $outputPath, $progress, $quality, $objectKey, $shareUrl, $expiresAt)
            ON CONFLICT(Id) DO UPDATE SET
                Name=excluded.Name, Source=excluded.Source, SourceType=excluded.SourceType,
                State=excluded.State, Detail=excluded.Detail, MediaSummary=excluded.MediaSummary,
                OutputFilePath=excluded.OutputFilePath, ProgressPercent=excluded.ProgressPercent,
                Quality=excluded.Quality, RemoteObjectKey=excluded.RemoteObjectKey,
                ShareUrl=excluded.ShareUrl, ShareUrlExpiresAt=excluded.ShareUrlExpiresAt;
            """;
        command.Parameters.AddWithValue("$id", task.Id.ToString("D"));
        command.Parameters.AddWithValue("$created", task.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$name", task.Name);
        command.Parameters.AddWithValue("$source", CurrentUserDataProtection.Protect(task.Source));
        command.Parameters.AddWithValue("$sourceType", task.SourceType);
        command.Parameters.AddWithValue("$state", task.State);
        command.Parameters.AddWithValue("$detail", task.Detail);
        command.Parameters.AddWithValue("$mediaSummary", (object?)task.MediaSummary ?? DBNull.Value);
        command.Parameters.AddWithValue("$outputPath", (object?)task.OutputFilePath ?? DBNull.Value);
        command.Parameters.AddWithValue("$progress", Math.Clamp(task.ProgressPercent, 0, 100));
        command.Parameters.AddWithValue("$quality", (int)task.Quality);
        command.Parameters.AddWithValue("$objectKey", (object?)task.RemoteObjectKey ?? DBNull.Value);
        command.Parameters.AddWithValue("$shareUrl", task.ShareUrl is null ? DBNull.Value : CurrentUserDataProtection.Protect(task.ShareUrl));
        command.Parameters.AddWithValue("$expiresAt", (object?)task.ShareUrlExpiresAt ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MediaTaskSnapshot>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, CreatedAt, Name, Source, SourceType, State, Detail, MediaSummary, OutputFilePath,
                ProgressPercent, Quality, RemoteObjectKey, ShareUrl, ShareUrlExpiresAt
            FROM MediaTasks ORDER BY CreatedAt DESC LIMIT 200;
            """;
        var result = new List<MediaTaskSnapshot>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var quality = (VideoQuality)reader.GetInt32(10);
            result.Add(new MediaTaskSnapshot(
                Guid.Parse(reader.GetString(0)), DateTimeOffset.Parse(reader.GetString(1)), reader.GetString(2),
                CurrentUserDataProtection.Unprotect(reader.GetString(3)), reader.GetString(4), reader.GetString(5), reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetInt32(9), Enum.IsDefined(quality) ? quality : VideoQuality.P1080,
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.IsDBNull(12) ? null : CurrentUserDataProtection.Unprotect(reader.GetString(12)),
                reader.IsDBNull(13) ? null : reader.GetString(13)));
        }
        return result;
    }

    public async Task DeleteAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM MediaTasks WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", taskId.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }
}
