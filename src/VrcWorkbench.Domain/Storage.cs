namespace VrcWorkbench.Domain.Storage;

public sealed record UploadTarget(string Bucket, string Region, string KeyPrefix)
{
    public void EnsureValid()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Bucket);
        ArgumentException.ThrowIfNullOrWhiteSpace(Region);
        if (KeyPrefix.StartsWith('/') || KeyPrefix.Split('/').Any(segment => segment == ".."))
            throw new ArgumentException("Key prefix must be a relative path without traversal segments.", nameof(KeyPrefix));
    }
}

public sealed record ObjectKey(string Value)
{
    public void EnsureValid()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Value);
        if (Value.StartsWith('/') || Value.Split('/').Any(segment => segment == ".."))
            throw new ArgumentException("Object key must be relative and cannot traverse directories.", nameof(Value));
    }
}
