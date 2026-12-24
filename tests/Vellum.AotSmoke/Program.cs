using System.Text.Json;
using Vellum.Cli;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;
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

    Console.WriteLine($"AOT smoke OK: SQLite {report.SqliteVersion} FTS5 verified + completions generated.");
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
