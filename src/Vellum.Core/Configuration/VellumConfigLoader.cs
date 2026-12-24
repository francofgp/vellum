using System.Globalization;
using System.Text.Json;
using Vellum.Core.Abstractions;
using Vellum.Core.Serialization;

namespace Vellum.Core.Configuration;

public sealed class VellumConfigLoader
{
    public const string LocalConfigFileName = ".vellum.json";
    public const string GlobalConfigFileName = "config.json";

    private readonly IEnvironmentProvider _environment;

    public VellumConfigLoader(IEnvironmentProvider environment)
    {
        _environment = environment;
    }

    public VellumConfig Load(VellumConfigOverrides? cliOverrides = null)
    {
        var cli = cliOverrides ?? new VellumConfigOverrides();
        var localConfigPath = Path.Combine(_environment.CurrentDirectory, LocalConfigFileName);
        var localFile = ReadConfigFile(localConfigPath);

        var initialLibraryDir = LibraryDirectoryResolver.Resolve(_environment, cli.LibraryDirectory, localFile?.DataDir);
        var globalConfigPath = Path.Combine(initialLibraryDir, GlobalConfigFileName);
        var globalFile = ReadConfigFile(globalConfigPath);

        var libraryDir = LibraryDirectoryResolver.Resolve(
            _environment,
            cli.LibraryDirectory,
            localFile?.DataDir ?? globalFile?.DataDir);

        var outputDirRaw = FirstNonWhiteSpace(
            cli.OutputDirectory,
            _environment.GetEnvironmentVariable("VELLUM_OUTPUT_DIR"),
            localFile?.OutputDir,
            globalFile?.OutputDir,
            VellumConfig.DefaultOutputDirectory);

        var outputDir = Path.GetFullPath(outputDirRaw, _environment.CurrentDirectory);

        var format = ResolveFormat(
            cli.Format,
            _environment.GetEnvironmentVariable("VELLUM_FORMAT"),
            localFile?.Format,
            globalFile?.Format);

        var searchLimit = ResolvePositiveInt(
            "search_limit",
            cli.SearchLimit,
            _environment.GetEnvironmentVariable("VELLUM_SEARCH_LIMIT"),
            localFile?.SearchLimit,
            globalFile?.SearchLimit,
            VellumConfig.DefaultSearchLimit);

        var timeoutSeconds = ResolvePositiveInt(
            "timeout_seconds",
            cli.RetrievalTimeoutSeconds,
            _environment.GetEnvironmentVariable("VELLUM_TIMEOUT_SECONDS"),
            localFile?.RetrievalTimeoutSeconds,
            globalFile?.RetrievalTimeoutSeconds,
            VellumConfig.DefaultRetrievalTimeoutSeconds);

        var maxOaBytes = ResolvePositiveLong(
            "max_oa_bytes",
            cli.MaxOpenAccessBytes,
            _environment.GetEnvironmentVariable("VELLUM_MAX_OA_BYTES"),
            localFile?.MaxOpenAccessBytes,
            globalFile?.MaxOpenAccessBytes,
            VellumConfig.DefaultMaxOpenAccessBytes);

        var servePort = ResolvePort(
            cli.ServePort,
            _environment.GetEnvironmentVariable("VELLUM_SERVE_PORT"),
            localFile?.ServePort,
            globalFile?.ServePort,
            VellumConfig.DefaultServePort);

        var nonInteractive = ResolveBool(
            cli.NonInteractive,
            _environment.GetEnvironmentVariable("VELLUM_NON_INTERACTIVE"),
            localFile?.NonInteractive,
            globalFile?.NonInteractive,
            false);

        var verbose = ResolveBool(
            cli.Verbose,
            _environment.GetEnvironmentVariable("VELLUM_VERBOSE"),
            localFile?.Verbose,
            globalFile?.Verbose,
            false);

        var noColor = ResolveBool(
            cli.NoColor,
            _environment.GetEnvironmentVariable("VELLUM_NO_COLOR") ?? _environment.GetEnvironmentVariable("NO_COLOR"),
            localFile?.NoColor,
            globalFile?.NoColor,
            false);

        return new VellumConfig
        {
            LibraryDirectory = libraryDir,
            OutputDirectory = outputDir,
            Format = format,
            SearchLimit = searchLimit,
            RetrievalTimeoutSeconds = timeoutSeconds,
            MaxOpenAccessBytes = maxOaBytes,
            ServePort = servePort,
            NonInteractive = nonInteractive,
            Verbose = verbose,
            NoColor = noColor
        };
    }

    private static VellumConfigFile? ReadConfigFile(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize(stream, VellumJsonContext.Default.VellumConfigFile);
        }
        catch (JsonException ex)
        {
            throw new VellumUsageException($"Invalid JSON in configuration file '{path}': {ex.Message}", ex);
        }
        catch (IOException ex)
        {
            throw new VellumOperationalException($"Failed to read configuration file '{path}': {ex.Message}", ex);
        }
    }

    private static OutputFormat ResolveFormat(
        OutputFormat? cli,
        string? env,
        string? local,
        string? global)
    {
        if (cli.HasValue)
        {
            return cli.Value;
        }

        var raw = FirstNonWhiteSpace(env, local, global, "table");
        return ParseFormat(raw);
    }

    public static OutputFormat ParseFormat(string raw)
    {
        return raw.Trim().ToLowerInvariant() switch
        {
            "table" => OutputFormat.Table,
            "json" => OutputFormat.Json,
            _ => throw new VellumUsageException($"Unsupported output format '{raw}'. Expected 'table' or 'json'.")
        };
    }

    private static int ResolvePositiveInt(
        string name,
        int? cli,
        string? env,
        int? local,
        int? global,
        int fallback)
    {
        if (cli.HasValue)
        {
            return ValidatePositiveInt(name, cli.Value);
        }

        if (!string.IsNullOrWhiteSpace(env))
        {
            if (!int.TryParse(env, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                throw new VellumUsageException($"Invalid integer for {name}: '{env}'.");
            }

            return ValidatePositiveInt(name, parsed);
        }

        if (local.HasValue)
        {
            return ValidatePositiveInt(name, local.Value);
        }

        if (global.HasValue)
        {
            return ValidatePositiveInt(name, global.Value);
        }

        return fallback;
    }

    private static int ValidatePositiveInt(string name, int value)
    {
        if (value <= 0)
        {
            throw new VellumUsageException($"Configuration value '{name}' must be positive (got {value}).");
        }

        return value;
    }

    private static long ResolvePositiveLong(
        string name,
        long? cli,
        string? env,
        long? local,
        long? global,
        long fallback)
    {
        if (cli.HasValue)
        {
            return ValidatePositiveLong(name, cli.Value);
        }

        if (!string.IsNullOrWhiteSpace(env))
        {
            if (!long.TryParse(env, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                throw new VellumUsageException($"Invalid integer for {name}: '{env}'.");
            }

            return ValidatePositiveLong(name, parsed);
        }

        if (local.HasValue)
        {
            return ValidatePositiveLong(name, local.Value);
        }

        if (global.HasValue)
        {
            return ValidatePositiveLong(name, global.Value);
        }

        return fallback;
    }

    private static long ValidatePositiveLong(string name, long value)
    {
        if (value <= 0)
        {
            throw new VellumUsageException($"Configuration value '{name}' must be positive (got {value}).");
        }

        return value;
    }

    private static int ResolvePort(int? cli, string? env, int? local, int? global, int fallback)
    {
        int value;
        if (cli.HasValue)
        {
            value = cli.Value;
        }
        else if (!string.IsNullOrWhiteSpace(env))
        {
            if (!int.TryParse(env, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
            {
                throw new VellumUsageException($"Invalid port number in VELLUM_SERVE_PORT: '{env}'.");
            }
        }
        else if (local.HasValue)
        {
            value = local.Value;
        }
        else if (global.HasValue)
        {
            value = global.Value;
        }
        else
        {
            value = fallback;
        }

        if (value is < 0 or > 65535)
        {
            throw new VellumUsageException($"Port number must be between 0 and 65535 (got {value}).");
        }

        return value;
    }

    private static bool ResolveBool(bool? cli, string? env, bool? local, bool? global, bool fallback)
    {
        if (cli.HasValue)
        {
            return cli.Value;
        }

        if (!string.IsNullOrWhiteSpace(env))
        {
            return env.Trim().ToLowerInvariant() switch
            {
                "1" or "true" or "yes" or "on" => true,
                "0" or "false" or "no" or "off" => false,
                _ => !string.IsNullOrEmpty(env)
            };
        }

        return local ?? global ?? fallback;
    }

    private static string FirstNonWhiteSpace(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate;
            }
        }

        return string.Empty;
    }
}
