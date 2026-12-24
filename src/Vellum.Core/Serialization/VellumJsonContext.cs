using System.Text.Json.Serialization;
using Vellum.Core.Configuration;
using Vellum.Core.Diagnostics;

namespace Vellum.Core.Serialization;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(VellumConfigFile))]
[JsonSerializable(typeof(DoctorReport))]
[JsonSerializable(typeof(DoctorCheck))]
public sealed partial class VellumJsonContext : JsonSerializerContext
{
}
