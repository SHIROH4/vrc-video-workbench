using System.Text.Json;
using VrcWorkbench.Application;

namespace VrcWorkbench.Infrastructure;

public sealed class UserPreferencesStore(string filePath) : IUserPreferencesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public UserPreferences Load()
    {
        try
        {
            if (!File.Exists(filePath)) return new UserPreferences();
            var preferences = JsonSerializer.Deserialize<UserPreferences>(File.ReadAllText(filePath));
            return (preferences ?? new UserPreferences()).EnsureValid();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new UserPreferences();
        }
    }

    public void Save(UserPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var normalized = preferences.EnsureValid();
        var fullPath = Path.GetFullPath(filePath);
        var directory = Path.GetDirectoryName(fullPath) ?? throw new InvalidOperationException("Preferences path must have a parent directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = fullPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(normalized, JsonOptions));
            File.Move(temporaryPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }
}
