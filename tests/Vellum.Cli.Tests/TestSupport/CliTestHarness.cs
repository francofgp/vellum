using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;

namespace Vellum.Cli.Tests.TestSupport;

public sealed record CliInvocationResult(int ExitCode, string Stdout, string Stderr);

public sealed class CliTestHarness : IDisposable
{
    private readonly Dictionary<string, string?> _env = new(StringComparer.OrdinalIgnoreCase);

    public CliTestHarness()
    {
        RootDirectory = Path.Combine(Path.GetTempPath(), "vellum-cli-tests", Guid.NewGuid().ToString("N"));
        WorkingDirectory = Path.Combine(RootDirectory, "work");
        LibraryDirectory = Path.Combine(RootDirectory, "library");
        Directory.CreateDirectory(WorkingDirectory);
        Directory.CreateDirectory(LibraryDirectory);

        _env["VELLUM_DATA_DIR"] = LibraryDirectory;
    }

    public string RootDirectory { get; }
    public string WorkingDirectory { get; }
    public string LibraryDirectory { get; }

    public OSPlatform Platform { get; set; } =
        OperatingSystem.IsWindows() ? OSPlatform.Windows :
        OperatingSystem.IsMacOS() ? OSPlatform.OSX :
        OSPlatform.Linux;

    public CliTestHarness WithEnv(string key, string? value)
    {
        _env[key] = value;
        return this;
    }

    public Task<CliInvocationResult> RunAsync(
        string[] args,
        CancellationToken cancellationToken = default) =>
        RunAsync(args, configureServices: null, cancellationToken);

    public async Task<CliInvocationResult> RunAsync(
        string[] args,
        Action<IServiceCollection>? configureServices,
        CancellationToken cancellationToken = default)
    {
        using var stdoutWriter = new StringWriter();
        using var stderrWriter = new StringWriter();

        var streams = new ConsoleStreams(
            stdoutWriter,
            stderrWriter,
            isStdoutRedirected: true,
            isStderrRedirected: true,
            isStdinRedirected: true);

        var env = new TestEnvironmentProvider(Platform, WorkingDirectory, RootDirectory, _env);
        var exitCode = await VellumCliApplication.RunAsync(
            args,
            streams: streams,
            environment: env,
            configureServices: configureServices,
            cancellationToken: cancellationToken);

        return new CliInvocationResult(exitCode, stdoutWriter.ToString(), stderrWriter.ToString());
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(RootDirectory))
            {
                Directory.Delete(RootDirectory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private sealed class TestEnvironmentProvider : IEnvironmentProvider
    {
        private readonly Dictionary<string, string?> _env;

        public TestEnvironmentProvider(
            OSPlatform platform,
            string currentDirectory,
            string userProfile,
            Dictionary<string, string?> env)
        {
            Platform = platform;
            CurrentDirectory = currentDirectory;
            UserProfileDirectory = userProfile;
            _env = env;
        }

        public OSPlatform Platform { get; }
        public string CurrentDirectory { get; }
        public string UserProfileDirectory { get; }
        public string? LocalApplicationDataDirectory => Path.Combine(UserProfileDirectory, "AppData", "Local");

        public string? GetEnvironmentVariable(string name) =>
            _env.TryGetValue(name, out var value) ? value : null;
    }
}
