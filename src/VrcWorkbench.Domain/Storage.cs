namespace VrcWorkbench.Domain.Storage;

public sealed record UploadTarget(string Bucket, string Region, string KeyPrefix)
{
    private static readonly System.Text.RegularExpressions.Regex BucketPattern = new("^[a-z0-9][a-z0-9-]{1,54}-[0-9]{6,14}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex RegionPattern = new("^[a-z0-9-]{3,32}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

    public void EnsureValid()
    {
        if (string.IsNullOrWhiteSpace(Bucket) || !BucketPattern.IsMatch(Bucket))
            throw new ArgumentException("Bucket must use COS bucketname-APPID format.", nameof(Bucket));
        if (string.IsNullOrWhiteSpace(Region) || !RegionPattern.IsMatch(Region))
            throw new ArgumentException("Region must be a valid COS region code.", nameof(Region));
        var prefix = KeyPrefix ?? string.Empty;
        if (System.Text.Encoding.UTF8.GetByteCount(prefix) > 512 || prefix.StartsWith('/') || prefix.Contains('\\') || prefix.Contains('\0') ||
            prefix.Split('/').Any(segment => segment is "." or ".."))
            throw new ArgumentException("Key prefix must be a relative path without traversal segments.", nameof(KeyPrefix));
    }
}

public sealed record ObjectKey(string Value)
{
    public void EnsureValid()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Value);
        if (System.Text.Encoding.UTF8.GetByteCount(Value) > 850 || Value.StartsWith('/') || Value.Contains('\\') || Value.Contains('\0') ||
            Value.Split('/').Any(segment => segment is "." or ".."))
            throw new ArgumentException("Object key must be relative and cannot traverse directories.", nameof(Value));
    }
}
