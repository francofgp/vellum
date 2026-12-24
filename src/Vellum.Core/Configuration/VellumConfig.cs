using System.Text.Json.Serialization;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Configuration;

public sealed record VellumConfig
{
    public const string DefaultOutputDirectory = "downloads";
    public const int DefaultSearchLimit = 20;
    public const int DefaultRetrievalTimeoutSeconds = 600;
    public const long DefaultMaxOpenAccessBytes = 64L * 1024 * 1024;
    public const int DefaultServePort = 8743;

    public required string LibraryDirectory { get; init; }
    public required string OutputDirectory { get; init; }
    public OutputFormat Format { get; init; } = OutputFormat.Table;
    public int SearchLimit { get; init; } = DefaultSearchLimit;
    public int RetrievalTimeoutSeconds { get; init; } = DefaultRetrievalTimeoutSeconds;
    public long MaxOpenAccessBytes { get; init; } = DefaultMaxOpenAccessBytes;
    public int ServePort { get; init; } = DefaultServePort;
    public bool NonInteractive { get; init; }
    public bool Verbose { get; init; }
    public bool NoColor { get; init; }

    public string CatalogsDirectory => Path.Combine(LibraryDirectory, "catalogs");
    public string ManifestsDirectory => Path.Combine(LibraryDirectory, "manifests");
    public string LocksDirectory => Path.Combine(LibraryDirectory, "locks");
    public string GlobalConfigPath => Path.Combine(LibraryDirectory, "config.json");
}

public sealed record VellumConfigOverrides
{
    public string? LibraryDirectory { get; init; }
    public string? OutputDirectory { get; init; }
    public OutputFormat? Format { get; init; }
    public int? SearchLimit { get; init; }
    public int? RetrievalTimeoutSeconds { get; init; }
    public long? MaxOpenAccessBytes { get; init; }
    public int? ServePort { get; init; }
    public bool? NonInteractive { get; init; }
    public bool? Verbose { get; init; }
    public bool? NoColor { get; init; }
}

public sealed class VellumConfigFile
{
    [JsonPropertyName("data_dir")]
    public string? DataDir { get; set; }

    [JsonPropertyName("output_dir")]
    public string? OutputDir { get; set; }

    [JsonPropertyName("format")]
    public string? Format { get; set; }

    [JsonPropertyName("search_limit")]
    public int? SearchLimit { get; set; }

    [JsonPropertyName("timeout_seconds")]
    public int? RetrievalTimeoutSeconds { get; set; }

    [JsonPropertyName("max_oa_bytes")]
    public long? MaxOpenAccessBytes { get; set; }

    [JsonPropertyName("serve_port")]
    public int? ServePort { get; set; }

    [JsonPropertyName("non_interactive")]
    public bool? NonInteractive { get; set; }

    [JsonPropertyName("verbose")]
    public bool? Verbose { get; set; }

    [JsonPropertyName("no_color")]
    public bool? NoColor { get; set; }
}
