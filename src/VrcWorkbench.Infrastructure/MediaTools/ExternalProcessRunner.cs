using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace VrcWorkbench.Infrastructure.MediaTools;

public sealed record ExternalProcessRequest(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    TimeSpan Timeout,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string?>? EnvironmentVariables = null);

public sealed record ExternalProcessResult(int ExitCode, string StandardOutput, string StandardError, TimeSpan Duration);

public interface IExternalProcessRunner
{
    Task<ExternalProcessResult> RunAsync(ExternalProcessRequest request, CancellationToken cancellationToken = default);
}

public sealed partial class ExternalProcessRunner : IExternalProcessRunner
{
    private const int MaxCapturedCharacters = 2_000_000;

    public async Task<ExternalProcessResult> RunAsync(ExternalProcessRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Path.IsPathFullyQualified(request.ExecutablePath))
            throw new ArgumentException("An absolute executable path is required.", nameof(request));
        if (request.Timeout <= TimeSpan.Zero || request.Timeout > TimeSpan.FromHours(24))
            throw new ArgumentOutOfRangeException(nameof(request), "Timeout must be greater than zero and no more than 24 hours.");

        var startInfo = new ProcessStartInfo
        {
            FileName = request.ExecutablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = request.WorkingDirectory ?? Path.GetDirectoryName(request.ExecutablePath) ?? Environment.CurrentDirectory
        };
        var inheritedEnvironment = new[]
        {
            "PATH", "SYSTEMROOT", "WINDIR", "SYSTEMDRIVE", "TEMP", "TMP",
            "USERPROFILE", "APPDATA", "LOCALAPPDATA", "PROGRAMDATA"
        };
        var safeEnvironment = inheritedEnvironment
            .Select(name => (Name: name, Value: Environment.GetEnvironmentVariable(name)))
            .Where(item => item.Value is not null)
            .ToArray();
        startInfo.Environment.Clear();
        foreach (var (name, value) in safeEnvironment) startInfo.Environment[name] = value;
        foreach (var argument in request.Arguments) startInfo.ArgumentList.Add(argument);
        if (request.EnvironmentVariables is not null)
        {
            foreach (var (key, value) in request.EnvironmentVariables)
            {
                if (string.IsNullOrWhiteSpace(key) || key.Contains('=') || key.Contains('\0'))
                    throw new ArgumentException("Environment variable names must be valid process environment keys.", nameof(request));
                startInfo.Environment[key] = value;
            }
        }

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var stopwatch = Stopwatch.StartNew();
        if (!process.Start()) throw new InvalidOperationException("The external process could not be started.");

        var stdoutTask = ReadBoundedAsync(process.StandardOutput);
        var stderrTask = ReadBoundedAsync(process.StandardError);
        using var timeoutSource = new CancellationTokenSource(request.Timeout);
        using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        try
        {
            await process.WaitForExitAsync(linkedSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            if (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                throw new TimeoutException($"Process '{Path.GetFileName(request.ExecutablePath)}' exceeded its timeout of {request.Timeout}.");
            throw;
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        stopwatch.Stop();
        return new(process.ExitCode, RedactUrls(stdout), RedactUrls(stderr), stopwatch.Elapsed);
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader)
    {
        var output = new StringBuilder(Math.Min(4096, MaxCapturedCharacters));
        var buffer = new char[4096];
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
            if (count == 0) break;
            var remaining = MaxCapturedCharacters - output.Length;
            if (remaining > 0) output.Append(buffer, 0, Math.Min(remaining, count));
        }
        if (output.Length == MaxCapturedCharacters) output.AppendLine().Append("[output truncated]");
        return output.ToString();
    }

    private static string RedactUrls(string output) => UrlWithQueryRegex().Replace(output, "$1?[redacted]");

    [GeneratedRegex(@"(https?://[^\s?]+)\?[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlWithQueryRegex();
}
