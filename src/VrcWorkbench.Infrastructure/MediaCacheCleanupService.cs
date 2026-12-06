namespace VrcWorkbench.Infrastructure;

public sealed record CacheCleanupResult(int FilesDeleted, long BytesReclaimed);

public sealed class MediaCacheCleanupService(params string[] roots)
{
    private static readonly HashSet<string> TemporaryExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".part", ".tmp", ".partial" };
    private readonly string[] _roots = roots.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public Task<CacheCleanupResult> CleanTemporaryFilesAsync(IReadOnlySet<string> filesInUse,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => CleanTemporaryFiles(filesInUse, cancellationToken), cancellationToken);

    private CacheCleanupResult CleanTemporaryFiles(IReadOnlySet<string> filesInUse, CancellationToken cancellationToken)
    {
        var protectedPaths = filesInUse.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var deleted = 0;
        long bytes = 0;
        foreach (var root in _roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(root)) continue;
            try
            {
                if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) continue;
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var path in EnumerateFilesWithoutFollowingLinks(root, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TemporaryExtensions.Contains(Path.GetExtension(path)) || protectedPaths.Contains(path)) continue;
                try
                {
                    var info = new FileInfo(path);
                    var length = info.Length;
                    info.Delete();
                    deleted++;
                    bytes += length;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        return new CacheCleanupResult(deleted, bytes);
    }

    private static IEnumerable<string> EnumerateFilesWithoutFollowingLinks(string root, CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            IEnumerable<string> files;
            IEnumerable<string> subdirectories;
            try
            {
                files = Directory.EnumerateFiles(directory).ToArray();
                subdirectories = Directory.EnumerateDirectories(directory).ToArray();
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var file in files) yield return file;
            foreach (var child in subdirectories)
            {
                try
                {
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) pending.Push(child);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
