using System.Runtime.InteropServices;
using System.Text.Json;
using Vellum.Cli.Tests.TestSupport;
using Vellum.Core.Abstractions;
using Vellum.Core.Serialization;

namespace Vellum.Cli.Tests;

public sealed class DoctorAndCompletionsContractTests
{
    [Fact]
    public async Task Doctor_Json_EmitsValidJsonOnStdoutAndCleanStderr()
    {
        using var harness = new CliTestHarness();

        var result = await harness.RunAsync(["doctor", "--json"], TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);

        var report = JsonSerializer.Deserialize(result.Stdout, VellumJsonContext.Default.DoctorReport);
        Assert.NotNull(report);
        Assert.True(report.Healthy);
        Assert.True(report.Fts5Available);
        Assert.Equal(Path.GetFullPath(harness.LibraryDirectory), report.LibraryDirectory);
    }

    [Fact]
    public async Task Doctor_DataDirFlag_OverridesEnvironment()
    {
        using var harness = new CliTestHarness();
        var customDir = Path.Combine(harness.RootDirectory, "custom-lib");
        Directory.CreateDirectory(customDir);

        var result = await harness.RunAsync(["doctor", "--format", "json", "--data-dir", customDir], TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        var report = JsonSerializer.Deserialize(result.Stdout, VellumJsonContext.Default.DoctorReport);
        Assert.NotNull(report);
        Assert.Equal(Path.GetFullPath(customDir), report.LibraryDirectory);
    }

    [Fact]
    public async Task Doctor_TableMode_RendersChecksToStdout()
    {
        using var harness = new CliTestHarness();

        var result = await harness.RunAsync(["doctor", "--no-color"], TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Contains("sqlite_fts5", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("library_directory", result.Stdout, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("bash", "complete -F")]
    [InlineData("zsh", "#compdef")]
    [InlineData("pwsh", "Register-ArgumentCompleter")]
    [InlineData("fish", "complete")]
    public async Task Completions_EmitsNativeScriptToStdout(string shell, string expectedToken)
    {
        using var harness = new CliTestHarness();

        var result = await harness.RunAsync(["completions", shell], TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Equal(string.Empty, result.Stderr);
        Assert.Contains(expectedToken, result.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Completions_AutoDetectsShellFromEnvironment()
    {
        using var harness = new CliTestHarness
        {
            Platform = OSPlatform.Linux
        }.WithEnv("SHELL", "/bin/zsh");

        var result = await harness.RunAsync(["completions"], TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.Success, result.ExitCode);
        Assert.Contains("#compdef", result.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Completions_UnsupportedShell_ReturnsUsageErrorOnStderr()
    {
        using var harness = new CliTestHarness();

        var result = await harness.RunAsync(["completions", "cmdexe"], TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.UsageError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("Unsupported shell", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownOption_ReturnsUsageExitCode2WithEmptyStdout()
    {
        using var harness = new CliTestHarness();

        var result = await harness.RunAsync(["doctor", "--not-a-real-option"], TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.UsageError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("error:", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConflictingJsonAndTableFormat_ReturnsUsageExitCode2()
    {
        using var harness = new CliTestHarness();

        var result = await harness.RunAsync(["doctor", "--json", "--format", "table"], TestContext.Current.CancellationToken);

        Assert.Equal(CliExitCodes.UsageError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("Cannot combine", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancelledToken_ReturnsExitCode130()
    {
        using var harness = new CliTestHarness();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await harness.RunAsync(["doctor", "--json"], cts.Token);

        Assert.Equal(CliExitCodes.Cancelled, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("cancelled", result.Stderr, StringComparison.OrdinalIgnoreCase);
    }
}
