using System.Text.Json;
using Vellum.Cli;
using Vellum.Cli.Infrastructure;
using Vellum.Core.Abstractions;
using Vellum.Core.Bencode;
using Vellum.Core.Manifests;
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

    var manifestPath = Path.Combine(tempDir, "smoke.torrent");
    var smokeInfo = BencodeDictionary.FromUtf8Keys(
        ("length", new BencodeInteger(512)),
        ("name", BencodeBytes.FromUtf8("smoke.pdf")),
        ("piece length", new BencodeInteger(16384)),
        ("pieces", new BencodeBytes(new byte[20])));
    var smokeBytes = BencodeEncoder.Encode(BencodeDictionary.FromUtf8Keys(("info", smokeInfo)));
    await File.WriteAllBytesAsync(manifestPath, smokeBytes);
    var expectedManifest = ManifestParser.Parse(smokeBytes);

    using var inspectStdout = new StringWriter();
    using var inspectStderr = new StringWriter();
    var inspectExit = await VellumCliApplication.RunAsync(
        ["manifest", "inspect", manifestPath, "--json", "--data-dir", tempDir],
        new ConsoleStreams(inspectStdout, inspectStderr, true, true, true));

    if (inspectExit != CliExitCodes.Success || inspectStderr.ToString().Length > 0)
    {
        Console.Error.WriteLine($"AOT smoke failed: manifest inspect exited with {inspectExit}. stderr={inspectStderr}");
        return 1;
    }

    var inspected = JsonSerializer.Deserialize(inspectStdout.ToString(), VellumJsonContext.Default.TorrentManifest);
    if (inspected is null || !string.Equals(inspected.InfoHashHex, expectedManifest.InfoHashHex, StringComparison.Ordinal))
    {
        Console.Error.WriteLine($"AOT smoke failed: manifest inspect JSON mismatch: {inspectStdout}");
        return 1;
    }

    using var verifyStdout = new StringWriter();
    using var verifyStderr = new StringWriter();
    var verifyExit = await VellumCliApplication.RunAsync(
        ["manifest", "verify", manifestPath, "--infohash", expectedManifest.InfoHashHex, "--json", "--data-dir", tempDir],
        new ConsoleStreams(verifyStdout, verifyStderr, true, true, true));

    if (verifyExit != CliExitCodes.Success || verifyStderr.ToString().Length > 0)
    {
        Console.Error.WriteLine($"AOT smoke failed: manifest verify exited with {verifyExit}. stderr={verifyStderr}");
        return 1;
    }

    var verified = JsonSerializer.Deserialize(verifyStdout.ToString(), VellumJsonContext.Default.ManifestVerificationResult);
    if (verified is null || !verified.Verified)
    {
        Console.Error.WriteLine($"AOT smoke failed: manifest verify JSON invalid: {verifyStdout}");
        return 1;
    }

    Console.WriteLine($"AOT smoke OK: SQLite {report.SqliteVersion} FTS5 verified + completions + manifest inspect/verify.");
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
