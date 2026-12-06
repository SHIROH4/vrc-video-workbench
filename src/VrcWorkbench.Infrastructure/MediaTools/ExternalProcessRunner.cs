using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using VrcWorkbench.Application;

namespace VrcWorkbench.Infrastructure.MediaTools;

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

        var stdoutTask = ReadBoundedAsync(process.StandardOutput, request.StandardOutputProgress);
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

    private static async Task<string> ReadBoundedAsync(StreamReader reader, IProgress<string>? lineProgress = null)
    {
        var output = new StringBuilder(Math.Min(4096, MaxCapturedCharacters));
        var line = new StringBuilder();
        var buffer = new char[4096];
        var previousWasCarriageReturn = false;
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
            if (count == 0) break;
            for (var index = 0; index < count; index++)
            {
                var character = buffer[index];
                var remaining = MaxCapturedCharacters - output.Length;
                if (remaining > 0) output.Append(character);
                if (character is '\r' or '\n')
                {
                    if (character == '\n' && previousWasCarriageReturn)
                    {
                        previousWasCarriageReturn = false;
                        continue;
                    }
                    if (line.Length > 0) lineProgress?.Report(RedactUrls(line.ToString()));
                    line.Clear();
                    previousWasCarriageReturn = character == '\r';
                    continue;
                }

                previousWasCarriageReturn = false;
                if (line.Length < 64 * 1024) line.Append(character);
            }
        }
        if (line.Length > 0) lineProgress?.Report(RedactUrls(line.ToString()));
        if (output.Length == MaxCapturedCharacters) output.AppendLine().Append("[output truncated]");
        return output.ToString();
    }

    private static string RedactUrls(string output) => UrlWithQueryRegex().Replace(output, "$1?[redacted]");

    [GeneratedRegex(@"(https?://[^\s?]+)\?[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlWithQueryRegex();
}
