using Avalonia;
using System.Reflection;
using System.Runtime.InteropServices;

namespace VrcWorkbench.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--package-smoke-test")
        {
            Environment.ExitCode = RunPackageSmokeTest();
            return;
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .LogToTrace();

    private static int RunPackageSmokeTest()
    {
        var requiredFiles = new[]
        {
            "VrcWorkbench.App.dll",
            "VrcWorkbench.Application.dll",
            "VrcWorkbench.Infrastructure.dll",
            "Microsoft.Data.Sqlite.dll",
            "e_sqlite3.dll"
        };

        var missingFiles = requiredFiles
            .Where(file => !File.Exists(Path.Combine(AppContext.BaseDirectory, file)))
            .ToArray();

        if (missingFiles.Length > 0)
        {
            Console.Error.WriteLine($"Package is missing required files: {string.Join(", ", missingFiles)}");
            return 1;
        }

        foreach (var assemblyName in new[] { "Avalonia.Base", "Microsoft.Data.Sqlite", "VrcWorkbench.App" })
        {
            try
            {
                Assembly.Load(assemblyName);
            }
            catch (Exception exception) when (exception is FileNotFoundException or FileLoadException or BadImageFormatException)
            {
                Console.Error.WriteLine($"Unable to load {assemblyName}: {exception.Message}");
                return 1;
            }
        }

        if (!NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, "e_sqlite3.dll"), out var sqliteHandle))
        {
            Console.Error.WriteLine("Unable to load the packaged SQLite native library.");
            return 1;
        }

        NativeLibrary.Free(sqliteHandle);
        Console.WriteLine("Package smoke test passed.");
        return 0;
    }
}
