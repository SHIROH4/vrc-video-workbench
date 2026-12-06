using VrcWorkbench.Infrastructure.MediaTools;
using VrcWorkbench.Application;
using Xunit;

namespace VrcWorkbench.Infrastructure.Tests;

public sealed class ExternalProcessRunnerTests
{
    [Fact]
    public async Task RunAsync_UsesProcessArgumentsAndRedactsUrlQuery()
    {
        var result = await CreateRunner().RunAsync(new(
            GetCommandProcessor(),
            ["/c", "echo https://example.test/watch?token=private"],
            TimeSpan.FromSeconds(10)));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("https://example.test/watch?[redacted]", result.StandardOutput, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private", result.StandardOutput, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunAsync_KillsProcessWhenTimeoutExpires()
    {
        var exception = await Assert.ThrowsAsync<TimeoutException>(() => CreateRunner().RunAsync(new(
            GetCommandProcessor(),
            ["/c", "ping -n 15 127.0.0.1 > nul"],
            TimeSpan.FromMilliseconds(100))));

        Assert.Contains("exceeded its timeout", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunAsync_ReportsStandardOutputLinesWhileProcessRuns()
    {
        var lines = new List<string>();
        var result = await CreateRunner().RunAsync(new(
            GetCommandProcessor(),
            ["/c", "echo progress=continue"],
            TimeSpan.FromSeconds(10),
            StandardOutputProgress: new InlineProgress<string>(lines.Add)));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("progress=continue", lines);
    }

    [Fact]
    public async Task RunAsync_KillsProcessWhenCancellationIsRequested()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateRunner().RunAsync(new(
            GetCommandProcessor(),
            ["/c", "ping -n 15 127.0.0.1 > nul"],
            TimeSpan.FromSeconds(30)), cancellation.Token));
    }

    private static IExternalProcessRunner CreateRunner() => new ExternalProcessRunner();

    private static string GetCommandProcessor() => Path.GetFullPath(
        Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe");

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
