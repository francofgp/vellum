using System.Runtime.InteropServices;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Tests.TestSupport;

public sealed class FakeEnvironmentProvider : IEnvironmentProvider
{
    private readonly Dictionary<string, string?> _env = new(StringComparer.OrdinalIgnoreCase);

    public OSPlatform Platform { get; set; } = OSPlatform.Linux;
    public string CurrentDirectory { get; set; } = Path.GetTempPath();
    public string UserProfileDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "fake-home");
    public string? LocalApplicationDataDirectory { get; set; }

    public FakeEnvironmentProvider WithEnv(string key, string? value)
    {
        _env[key] = value;
        return this;
    }

    public string? GetEnvironmentVariable(string name) =>
        _env.TryGetValue(name, out var value) ? value : null;
}
