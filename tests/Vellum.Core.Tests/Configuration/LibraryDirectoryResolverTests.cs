using System.Runtime.InteropServices;
using Vellum.Core.Configuration;
using Vellum.Core.Tests.TestSupport;

namespace Vellum.Core.Tests.Configuration;

public sealed class LibraryDirectoryResolverTests
{
    [Fact]
    public void ResolveDefault_UsesLocalAppDataOnWindows()
    {
        var env = new FakeEnvironmentProvider
        {
            Platform = OSPlatform.Windows,
            UserProfileDirectory = Path.Combine("C:", "Users", "alice")
        }.WithEnv("LOCALAPPDATA", Path.Combine("C:", "Users", "alice", "AppData", "Local"));

        var resolved = LibraryDirectoryResolver.ResolveDefault(env);

        Assert.Equal(Path.Combine("C:", "Users", "alice", "AppData", "Local", "vellum"), resolved);
    }

    [Fact]
    public void ResolveDefault_UsesApplicationSupportOnMacOs()
    {
        var env = new FakeEnvironmentProvider
        {
            Platform = OSPlatform.OSX,
            UserProfileDirectory = "/Users/alice"
        };

        var resolved = LibraryDirectoryResolver.ResolveDefault(env);

        Assert.Equal(Path.Combine("/Users/alice", "Library", "Application Support", "vellum"), resolved);
    }

    [Fact]
    public void ResolveDefault_UsesXdgDataHomeOnLinuxWhenSet()
    {
        var env = new FakeEnvironmentProvider
        {
            Platform = OSPlatform.Linux,
            UserProfileDirectory = "/home/alice"
        }.WithEnv("XDG_DATA_HOME", "/mnt/data/xdg");

        var resolved = LibraryDirectoryResolver.ResolveDefault(env);

        Assert.Equal(Path.Combine("/mnt/data/xdg", "vellum"), resolved);
    }

    [Fact]
    public void ResolveDefault_FallsBackToLocalShareOnLinux()
    {
        var env = new FakeEnvironmentProvider
        {
            Platform = OSPlatform.Linux,
            UserProfileDirectory = "/home/alice"
        };

        var resolved = LibraryDirectoryResolver.ResolveDefault(env);

        Assert.Equal(Path.Combine("/home/alice", ".local", "share", "vellum"), resolved);
    }

    [Fact]
    public void Resolve_PrefersCliOverEnvAndConfig()
    {
        using var temp = new TempDirectory();
        var cliPath = temp.SubPath("cli-dir");
        var envPath = temp.SubPath("env-dir");
        var cfgPath = temp.SubPath("cfg-dir");

        var env = new FakeEnvironmentProvider
        {
            CurrentDirectory = temp.Path
        }.WithEnv(LibraryDirectoryResolver.EnvVarName, envPath);

        Assert.Equal(Path.GetFullPath(cliPath), LibraryDirectoryResolver.Resolve(env, cliPath, cfgPath));
        Assert.Equal(Path.GetFullPath(envPath), LibraryDirectoryResolver.Resolve(env, null, cfgPath));
    }
}
