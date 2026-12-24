using System.Runtime.InteropServices;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Configuration;

public static class LibraryDirectoryResolver
{
    public const string EnvVarName = "VELLUM_DATA_DIR";

    public static string ResolveDefault(IEnvironmentProvider environment)
    {
        if (environment.Platform == OSPlatform.Windows)
        {
            var localAppData = environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                localAppData = environment.LocalApplicationDataDirectory;
            }

            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                return Path.Combine(localAppData, "vellum");
            }

            return Path.Combine(environment.UserProfileDirectory, "AppData", "Local", "vellum");
        }

        if (environment.Platform == OSPlatform.OSX)
        {
            return Path.Combine(environment.UserProfileDirectory, "Library", "Application Support", "vellum");
        }

        var xdgDataHome = environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (!string.IsNullOrWhiteSpace(xdgDataHome))
        {
            return Path.Combine(xdgDataHome, "vellum");
        }

        return Path.Combine(environment.UserProfileDirectory, ".local", "share", "vellum");
    }

    public static string Resolve(IEnvironmentProvider environment, string? cliOverride, string? configOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(cliOverride))
        {
            return Path.GetFullPath(cliOverride, environment.CurrentDirectory);
        }

        var envOverride = environment.GetEnvironmentVariable(EnvVarName);
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return Path.GetFullPath(envOverride, environment.CurrentDirectory);
        }

        if (!string.IsNullOrWhiteSpace(configOverride))
        {
            return Path.GetFullPath(configOverride, environment.CurrentDirectory);
        }

        return Path.GetFullPath(ResolveDefault(environment), environment.CurrentDirectory);
    }
}
