using System.Text.Json.Serialization;
using Vellum.Core.Configuration;
using Vellum.Core.Diagnostics;
using Vellum.Core.Manifests;

namespace Vellum.Core.Serialization;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(VellumConfigFile))]
[JsonSerializable(typeof(DoctorReport))]
[JsonSerializable(typeof(DoctorCheck))]
[JsonSerializable(typeof(ManifestFileEntry))]
[JsonSerializable(typeof(TorrentManifest))]
[JsonSerializable(typeof(ManifestVerificationResult))]
public sealed partial class VellumJsonContext : JsonSerializerContext
{
}
