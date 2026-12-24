using System.Text.Json;
using Vellum.Cli;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;
using Vellum.Core.Retrieval;
using Vellum.Core.Serialization;

var tempDir = Path.Combine(Path.GetTempPath(), "vellum-aot-smoke", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);

try
{
    using var doctorStdout = new StringWriter();
    using var doctorStderr = new StringWriter();
    var doctorExit = await VellumCliApplication.RunAsync(
        ["doctor", "--json", "--data-dir", tempDir],
        new ConsoleStreams(doctorStdout, doctorStderr, true, true, true));

    if (doctorExit != CliExitCodes.Success)
    {
        Console.Error.WriteLine($"AOT smoke failed: doctor exited with {doctorExit}. stderr={doctorStderr}");
        return 1;
    }

    var report = JsonSerializer.Deserialize(doctorStdout.ToString(), VellumJsonContext.Default.DoctorReport);
    if (report is null || !report.Healthy || !report.Fts5Available)
    {
        Console.Error.WriteLine($"AOT smoke failed: unhealthy doctor report: {doctorStdout}");
        return 1;
    }

    foreach (var shell in new[] { "bash", "zsh", "pwsh", "fish" })
    {
        using var compStdout = new StringWriter();
        using var compStderr = new StringWriter();
        var compExit = await VellumCliApplication.RunAsync(
            ["completions", shell],
            new ConsoleStreams(compStdout, compStderr, true, true, true));

        if (compExit != CliExitCodes.Success || string.IsNullOrWhiteSpace(compStdout.ToString()))
        {
            Console.Error.WriteLine($"AOT smoke failed: completions {shell} exited with {compExit}. stderr={compStderr}");
            return 1;
        }
    }

    using var getStdout = new StringWriter();
    using var getStderr = new StringWriter();
    var getExit = await VellumCliApplication.RunAsync(
        ["get", "not-a-valid-doi", "--oa", "--json", "--data-dir", tempDir],
        new ConsoleStreams(getStdout, getStderr, true, true, true));

    if (getExit != CliExitCodes.UsageError || !string.IsNullOrEmpty(getStdout.ToString()))
    {
        Console.Error.WriteLine($"AOT smoke failed: get invalid DOI exited with {getExit}. stdout={getStdout} stderr={getStderr}");
        return 1;
    }

    var sampleResult = new RetrievalResult(
        Identifier: "10.1038/s41586-020-2649-2",
        Provider: OpenAlexRetrievalService.ProviderName,
        Title: "Smoke Test Work",
        ArtifactPath: Path.Combine(tempDir, "10.1038_s41586-020-2649-2.pdf"),
        FileName: "10.1038_s41586-020-2649-2.pdf",
        SizeBytes: 128,
        Sha256: "0000000000000000000000000000000000000000000000000000000000000000",
        OriginUrl: "https://example.org/paper.pdf",
        Verified: true);

    var roundTripped = JsonSerializer.Deserialize(
        JsonSerializer.Serialize(sampleResult, VellumJsonContext.Default.RetrievalResult),
        VellumJsonContext.Default.RetrievalResult);

    if (roundTripped?.Identifier != sampleResult.Identifier)
    {
        Console.Error.WriteLine("AOT smoke failed: RetrievalResult source-gen JSON round-trip mismatch.");
        return 1;
    }

    Console.WriteLine($"AOT smoke OK: SQLite {report.SqliteVersion} FTS5 verified + completions + get command verified.");
    return 0;
}
finally
{
    try
    {
        Directory.Delete(tempDir, recursive: true);
    }
    catch (IOException)
    {
    }
}
