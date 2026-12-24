using Vellum.Core.Abstractions;
using Vellum.Core.Configuration;
using Vellum.Core.Tests.TestSupport;

namespace Vellum.Core.Tests.Configuration;

public sealed class VellumConfigLoaderTests
{
    [Fact]
    public void Load_AppliesFiveLevelPrecedence()
    {
        using var temp = new TempDirectory();
        var workDir = temp.SubPath("work");
        var libDir = temp.SubPath("library");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(libDir);

        File.WriteAllText(
            Path.Combine(libDir, VellumConfigLoader.GlobalConfigFileName),
            """
            {
              "output_dir": "from-global",
              "search_limit": 50,
              "timeout_seconds": 300,
              "serve_port": 9001,
              "verbose": true
            }
            """);

        File.WriteAllText(
            Path.Combine(workDir, VellumConfigLoader.LocalConfigFileName),
            """
            {
              "output_dir": "from-local",
              "search_limit": 40,
              "timeout_seconds": 200
            }
            """);

        var env = new FakeEnvironmentProvider
        {
            CurrentDirectory = workDir
        }
        .WithEnv(LibraryDirectoryResolver.EnvVarName, libDir)
        .WithEnv("VELLUM_SEARCH_LIMIT", "30")
        .WithEnv("VELLUM_FORMAT", "json");

        var loader = new VellumConfigLoader(env);
        var config = loader.Load(new VellumConfigOverrides
        {
            SearchLimit = 10,
            Verbose = false
        });

        Assert.Equal(Path.GetFullPath(libDir), config.LibraryDirectory);
        Assert.Equal(Path.GetFullPath(Path.Combine(workDir, "from-local")), config.OutputDirectory);
        Assert.Equal(10, config.SearchLimit);
        Assert.Equal(200, config.RetrievalTimeoutSeconds);
        Assert.Equal(9001, config.ServePort);
        Assert.Equal(OutputFormat.Json, config.Format);
        Assert.False(config.Verbose);
    }

    [Fact]
    public void Load_RejectsInvalidJsonConfigWithUsageException()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(Path.Combine(temp.Path, VellumConfigLoader.LocalConfigFileName), "{ bad json");

        var env = new FakeEnvironmentProvider { CurrentDirectory = temp.Path };
        var loader = new VellumConfigLoader(env);

        Assert.Throws<VellumUsageException>(() => loader.Load());
    }

    [Fact]
    public void Load_RejectsUnsupportedFormatWithUsageException()
    {
        using var temp = new TempDirectory();
        var env = new FakeEnvironmentProvider { CurrentDirectory = temp.Path }
            .WithEnv("VELLUM_FORMAT", "xml");

        var loader = new VellumConfigLoader(env);

        Assert.Throws<VellumUsageException>(() => loader.Load());
    }
}
