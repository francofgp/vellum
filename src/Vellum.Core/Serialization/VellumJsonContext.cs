using System.Text.Json.Serialization;
using Vellum.Core.Configuration;
using Vellum.Core.Diagnostics;
using Vellum.Core.Retrieval;

namespace Vellum.Core.Serialization;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(VellumConfigFile))]
[JsonSerializable(typeof(DoctorReport))]
[JsonSerializable(typeof(DoctorCheck))]
[JsonSerializable(typeof(OpenAlexWorkResponse))]
[JsonSerializable(typeof(OpenAlexOpenAccessInfo))]
[JsonSerializable(typeof(OpenAlexLocation))]
[JsonSerializable(typeof(RetrievalResult))]
public sealed partial class VellumJsonContext : JsonSerializerContext
{
}
