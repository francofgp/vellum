using System.Runtime.InteropServices;

namespace Vellum.Core.Abstractions;

public interface IEnvironmentProvider
{
    OSPlatform Platform { get; }
    string CurrentDirectory { get; }
    string UserProfileDirectory { get; }
    string? LocalApplicationDataDirectory { get; }
    string? GetEnvironmentVariable(string name);
}

public sealed class SystemEnvironmentProvider : IEnvironmentProvider
{
    public OSPlatform Platform =>
        OperatingSystem.IsWindows() ? OSPlatform.Windows :
        OperatingSystem.IsMacOS() ? OSPlatform.OSX :
        OSPlatform.Linux;

    public string CurrentDirectory => Directory.GetCurrentDirectory();

    public string UserProfileDirectory =>
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public string? LocalApplicationDataDirectory
    {
        get
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrWhiteSpace(localAppData) ? null : localAppData;
        }
    }

    public string? GetEnvironmentVariable(string name) => Environment.GetEnvironmentVariable(name);
}
