using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Vellum.TestSupport;

namespace Vellum.Cli.Tests;

public sealed class ReleasePipelineTests
{
    private static readonly string[] AllSixRids =
    [
        "win-x64",
        "win-arm64",
        "osx-arm64",
        "osx-x64",
        "linux-x64",
        "linux-arm64"
    ];

    [Fact]
    public void CliProject_DeclaresAllSixRidSpecificToolPackageIdentifiers()
    {
        var repoRoot = FindRepoRoot();
        var csprojPath = Path.Combine(repoRoot, "src", "Vellum.Cli", "Vellum.Cli.csproj");
        var doc = XDocument.Load(csprojPath);

        Assert.Equal("true", doc.Descendants("PackAsTool").FirstOrDefault()?.Value);
        Assert.Equal("vellum", doc.Descendants("ToolCommandName").FirstOrDefault()?.Value);
        Assert.Equal("Vellum", doc.Descendants("PackageId").FirstOrDefault()?.Value);

        var ridsValue = doc.Descendants("ToolPackageRuntimeIdentifiers").FirstOrDefault()?.Value;
        Assert.False(string.IsNullOrWhiteSpace(ridsValue));

        var declaredRids = ridsValue.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var rid in AllSixRids)
        {
            Assert.Contains(rid, declaredRids);
        }
    }

    [Fact]
    public async Task GenerateChecksums_ProducesDeterministicSortedFile_AndRejectsTampering()
    {
        var repoRoot = FindRepoRoot();
        var bash = FindBashExecutable();
        var scriptPath = Path.Combine(repoRoot, "scripts", "generate-checksums.sh");

        var tempDir = CreateTempDir();
        try
        {
            CreateSyntheticReleaseArchives(tempDir, "1.2.3");
            var checksums1 = Path.Combine(tempDir, "SHA256SUMS.1");
            var checksums2 = Path.Combine(tempDir, "SHA256SUMS.2");

            var run1 = await RunProcessAsync(bash, [scriptPath, "--dir", tempDir, "--output", checksums1], repoRoot, TestContext.Current.CancellationToken);
            Assert.Equal(0, run1.ExitCode);

            var run2 = await RunProcessAsync(bash, [scriptPath, "--dir", tempDir, "--output", checksums2], repoRoot, TestContext.Current.CancellationToken);
            Assert.Equal(0, run2.ExitCode);

            var content1 = await File.ReadAllTextAsync(checksums1, TestContext.Current.CancellationToken);
            var content2 = await File.ReadAllTextAsync(checksums2, TestContext.Current.CancellationToken);
            Assert.Equal(content1, content2);

            var lines = content1.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(AllSixRids.Length, lines.Length);

            var filenames = lines.Select(static l => l.Split("  ", 2, StringSplitOptions.None)[1]).ToArray();
            var sorted = filenames.OrderBy(static n => n, StringComparer.Ordinal).ToArray();
            Assert.Equal(sorted, filenames);

            var verifyOk = await RunProcessAsync(bash, [scriptPath, "--dir", tempDir, "--output", checksums1, "--verify"], repoRoot, TestContext.Current.CancellationToken);
            Assert.Equal(0, verifyOk.ExitCode);

            // Tamper with one archive and confirm verification fails closed.
            var tamperedPath = Path.Combine(tempDir, "vellum-1.2.3-linux-x64.tar.gz");
            await File.AppendAllBytesAsync(tamperedPath, [0x42], TestContext.Current.CancellationToken);

            var verifyBad = await RunProcessAsync(bash, [scriptPath, "--dir", tempDir, "--output", checksums1, "--verify"], repoRoot, TestContext.Current.CancellationToken);
            Assert.NotEqual(0, verifyBad.ExitCode);
            Assert.Contains("Checksum mismatch", verifyBad.Stderr, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task GenerateReleaseManifests_PopulatesScoopHomebrewAndWingetWithVerifiedHashes()
    {
        var repoRoot = FindRepoRoot();
        var bash = FindBashExecutable();
        var checksumScript = Path.Combine(repoRoot, "scripts", "generate-checksums.sh");
        var manifestScript = Path.Combine(repoRoot, "scripts", "generate-release-manifests.sh");

        var tempDir = CreateTempDir();
        try
        {
            var archivesDir = Path.Combine(tempDir, "archives");
            var outDir = Path.Combine(tempDir, "manifests");
            Directory.CreateDirectory(archivesDir);

            var hashes = CreateSyntheticReleaseArchives(archivesDir, "1.2.3");
            var checksumsPath = Path.Combine(archivesDir, "SHA256SUMS");

            var sumResult = await RunProcessAsync(bash, [checksumScript, "--dir", archivesDir, "--output", checksumsPath], repoRoot, TestContext.Current.CancellationToken);
            Assert.Equal(0, sumResult.ExitCode);

            var genResult = await RunProcessAsync(
                bash,
                [manifestScript, "--version", "v1.2.3", "--checksums", checksumsPath, "--out-dir", outDir],
                repoRoot,
                TestContext.Current.CancellationToken);
            Assert.Equal(0, genResult.ExitCode);

            // 1. Validate Scoop JSON manifest
            var scoopPath = Path.Combine(outDir, "scoop", "vellum.json");
            Assert.True(File.Exists(scoopPath));
            using (var scoopDoc = JsonDocument.Parse(await File.ReadAllTextAsync(scoopPath, TestContext.Current.CancellationToken)))
            {
                var root = scoopDoc.RootElement;
                Assert.Equal("1.2.3", root.GetProperty("version").GetString());
                Assert.Equal("MIT", root.GetProperty("license").GetString());
                Assert.Equal("vellum.exe", root.GetProperty("bin").GetString());

                var arch = root.GetProperty("architecture");
                Assert.Equal(
                    "https://github.com/francofgp/vellum/releases/download/v1.2.3/vellum-1.2.3-win-x64.zip",
                    arch.GetProperty("64bit").GetProperty("url").GetString());
                Assert.Equal(hashes["vellum-1.2.3-win-x64.zip"], arch.GetProperty("64bit").GetProperty("hash").GetString());

                Assert.Equal(
                    "https://github.com/francofgp/vellum/releases/download/v1.2.3/vellum-1.2.3-win-arm64.zip",
                    arch.GetProperty("arm64").GetProperty("url").GetString());
                Assert.Equal(hashes["vellum-1.2.3-win-arm64.zip"], arch.GetProperty("arm64").GetProperty("hash").GetString());

                Assert.Equal("$baseurl/SHA256SUMS", root.GetProperty("autoupdate").GetProperty("hash").GetProperty("url").GetString());
            }

            // 2. Validate Homebrew Tap formula (francofgp/homebrew-tap)
            var brewPath = Path.Combine(outDir, "homebrew", "Formula", "vellum.rb");
            Assert.True(File.Exists(brewPath));
            var brewText = await File.ReadAllTextAsync(brewPath, TestContext.Current.CancellationToken);
            Assert.Contains("class Vellum < Formula", brewText, StringComparison.Ordinal);
            Assert.Contains("version \"1.2.3\"", brewText, StringComparison.Ordinal);
            Assert.Contains("license \"MIT\"", brewText, StringComparison.Ordinal);
            Assert.Contains("on_macos do", brewText, StringComparison.Ordinal);
            Assert.Contains("on_linux do", brewText, StringComparison.Ordinal);
            Assert.Contains(hashes["vellum-1.2.3-osx-arm64.tar.gz"], brewText, StringComparison.Ordinal);
            Assert.Contains(hashes["vellum-1.2.3-osx-x64.tar.gz"], brewText, StringComparison.Ordinal);
            Assert.Contains(hashes["vellum-1.2.3-linux-x64.tar.gz"], brewText, StringComparison.Ordinal);
            Assert.Contains(hashes["vellum-1.2.3-linux-arm64.tar.gz"], brewText, StringComparison.Ordinal);
            Assert.Contains("bin.install \"vellum\"", brewText, StringComparison.Ordinal);
            Assert.Contains("vellum --version", brewText, StringComparison.Ordinal);

            // 3. Validate WinGet 1.6.0 multi-file manifests
            var wingetDir = Path.Combine(outDir, "winget", "manifests", "f", "Francofgp", "Vellum", "1.2.3");
            var versionYaml = await File.ReadAllTextAsync(Path.Combine(wingetDir, "Francofgp.Vellum.yaml"), TestContext.Current.CancellationToken);
            var installerYaml = await File.ReadAllTextAsync(Path.Combine(wingetDir, "Francofgp.Vellum.installer.yaml"), TestContext.Current.CancellationToken);
            var localeYaml = await File.ReadAllTextAsync(Path.Combine(wingetDir, "Francofgp.Vellum.locale.en-US.yaml"), TestContext.Current.CancellationToken);

            Assert.Contains("PackageIdentifier: Francofgp.Vellum", versionYaml, StringComparison.Ordinal);
            Assert.Contains("PackageVersion: 1.2.3", versionYaml, StringComparison.Ordinal);
            Assert.Contains("ManifestVersion: 1.6.0", versionYaml, StringComparison.Ordinal);

            Assert.Contains("InstallerType: zip", installerYaml, StringComparison.Ordinal);
            Assert.Contains("NestedInstallerType: portable", installerYaml, StringComparison.Ordinal);
            Assert.Contains("PortableCommandAlias: vellum", installerYaml, StringComparison.Ordinal);
            Assert.Contains(hashes["vellum-1.2.3-win-x64.zip"].ToUpperInvariant(), installerYaml, StringComparison.Ordinal);
            Assert.Contains(hashes["vellum-1.2.3-win-arm64.zip"].ToUpperInvariant(), installerYaml, StringComparison.Ordinal);

            Assert.Contains("PackageName: Vellum", localeYaml, StringComparison.Ordinal);
            Assert.Contains("License: MIT", localeYaml, StringComparison.Ordinal);
            Assert.Contains("Moniker: vellum", localeYaml, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task GenerateReleaseManifests_FailsClosedWhenChecksumEntryIsMissing()
    {
        var repoRoot = FindRepoRoot();
        var bash = FindBashExecutable();
        var manifestScript = Path.Combine(repoRoot, "scripts", "generate-release-manifests.sh");

        var tempDir = CreateTempDir();
        try
        {
            var incompleteChecksums = Path.Combine(tempDir, "SHA256SUMS");
            await File.WriteAllTextAsync(
                incompleteChecksums,
                $"{new string('a', 64)}  vellum-1.2.3-win-x64.zip\n",
                TestContext.Current.CancellationToken);

            var result = await RunProcessAsync(
                bash,
                [manifestScript, "--version", "1.2.3", "--checksums", incompleteChecksums, "--out-dir", Path.Combine(tempDir, "out")],
                repoRoot,
                TestContext.Current.CancellationToken);

            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("Missing or invalid SHA-256 hash", result.Stderr, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task InstallScript_LoopbackEndToEnd_VerifiesChecksumInstallsAndRejectsTampering()
    {
        if (OperatingSystem.IsWindows())
        {
            await VerifyWindowsInstallerLoopbackAsync(TestContext.Current.CancellationToken);
        }
        else
        {
            await VerifyUnixInstallerLoopbackAsync(TestContext.Current.CancellationToken);
        }
    }

    private static async Task VerifyWindowsInstallerLoopbackAsync(CancellationToken cancellationToken)
    {
        var repoRoot = FindRepoRoot();
        var installerPath = Path.Combine(repoRoot, "install", "install.ps1");
        var pwsh = FindPowerShellExecutable();

        var rid = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
        var archiveName = $"vellum-1.2.3-{rid}.zip";

        var tempDir = CreateTempDir();
        try
        {
            var sampleExePath = Path.Combine(Environment.SystemDirectory, "tar.exe");
            Assert.True(File.Exists(sampleExePath), $"Expected standalone Windows test binary at '{sampleExePath}'.");

            var validZipBytes = CreateZipArchive([("vellum.exe", await File.ReadAllBytesAsync(sampleExePath, cancellationToken))]);
            var validHash = ComputeSha256Hex(validZipBytes);

            var multiFileZipBytes = CreateZipArchive(
            [
                ("vellum.exe", await File.ReadAllBytesAsync(sampleExePath, cancellationToken)),
                ("e_sqlite3.dll", Encoding.UTF8.GetBytes("unexpected-sidecar"))
            ]);
            var multiFileHash = ComputeSha256Hex(multiFileZipBytes);

            // Prepend a temp directory with an extensionless 'Write-Host' file to PATH to guard
            // against Windows PowerShell 5.1 resolving unloaded built-in cmdlets to PATH entries.
            var shadowBinDir = Path.Combine(tempDir, "shadow-bin");
            Directory.CreateDirectory(shadowBinDir);
            await File.WriteAllBytesAsync(Path.Combine(shadowBinDir, "Write-Host"), [], cancellationToken);
            var shadowedEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PATH"] = $"{shadowBinDir}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH") ?? string.Empty}"
            };

            // 1. Happy path: valid archive + matching SHA256SUMS
            var installDirOk = Path.Combine(tempDir, "install-ok");
            await using (var server = CreateReleaseServer(archiveName, validZipBytes, $"{validHash}  {archiveName}\n"))
            {
                var runOk = await RunProcessAsync(
                    pwsh,
                    [
                        "-NoProfile",
                        "-NonInteractive",
                        "-InputFormat", "None",
                        "-ExecutionPolicy", "Bypass",
                        "-File", installerPath,
                        "-Version", "v1.2.3",
                        "-BaseUrl", server.BaseUri.AbsoluteUri.TrimEnd('/'),
                        "-InstallDir", installDirOk,
                        "-NoPathUpdate"
                    ],
                    repoRoot,
                    cancellationToken,
                    shadowedEnv);

                Assert.True(runOk.ExitCode == 0, $"install.ps1 failed (exit={runOk.ExitCode}):\nSTDOUT:\n{runOk.Stdout}\nSTDERR:\n{runOk.Stderr}");
                Assert.Contains("Verified SHA-256:", runOk.Stdout, StringComparison.Ordinal);
                Assert.Contains("Installed Vellum", runOk.Stdout, StringComparison.Ordinal);
                Assert.True(File.Exists(Path.Combine(installDirOk, "vellum.exe")));
            }

            // 2. Tampered checksum path: must fail closed and leave install dir empty
            var installDirTampered = Path.Combine(tempDir, "install-tampered");
            var wrongHash = (validHash[0] == 'a' ? 'b' : 'a') + validHash[1..];
            await using (var server = CreateReleaseServer(archiveName, validZipBytes, $"{wrongHash}  {archiveName}\n"))
            {
                var runBad = await RunProcessAsync(
                    pwsh,
                    [
                        "-NoProfile",
                        "-NonInteractive",
                        "-InputFormat", "None",
                        "-ExecutionPolicy", "Bypass",
                        "-File", installerPath,
                        "-Version", "v1.2.3",
                        "-BaseUrl", server.BaseUri.AbsoluteUri.TrimEnd('/'),
                        "-InstallDir", installDirTampered,
                        "-NoPathUpdate"
                    ],
                    repoRoot,
                    cancellationToken,
                    shadowedEnv);

                Assert.NotEqual(0, runBad.ExitCode);
                Assert.False(File.Exists(Path.Combine(installDirTampered, "vellum.exe")));
            }

            // 3. Multi-entry archive (loose sidecar DLL): must reject even with matching checksum
            var installDirSidecar = Path.Combine(tempDir, "install-sidecar");
            await using (var server = CreateReleaseServer(archiveName, multiFileZipBytes, $"{multiFileHash}  {archiveName}\n"))
            {
                var runSidecar = await RunProcessAsync(
                    pwsh,
                    [
                        "-NoProfile",
                        "-NonInteractive",
                        "-InputFormat", "None",
                        "-ExecutionPolicy", "Bypass",
                        "-File", installerPath,
                        "-Version", "v1.2.3",
                        "-BaseUrl", server.BaseUri.AbsoluteUri.TrimEnd('/'),
                        "-InstallDir", installDirSidecar,
                        "-NoPathUpdate"
                    ],
                    repoRoot,
                    cancellationToken,
                    shadowedEnv);

                Assert.NotEqual(0, runSidecar.ExitCode);
                Assert.False(File.Exists(Path.Combine(installDirSidecar, "vellum.exe")));
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static async Task VerifyUnixInstallerLoopbackAsync(CancellationToken cancellationToken)
    {
        var repoRoot = FindRepoRoot();
        var installerPath = Path.Combine(repoRoot, "install", "install.sh");

        var osPart = OperatingSystem.IsMacOS() ? "osx" : "linux";
        var archPart = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        var archiveName = $"vellum-1.2.3-{osPart}-{archPart}.tar.gz";

        var tempDir = CreateTempDir();
        try
        {
            var stubBinary = Encoding.UTF8.GetBytes("#!/bin/sh\necho \"1.2.3\"\n");
            var validTarGz = CreateTarGzArchive([("vellum", stubBinary)]);
            var validHash = ComputeSha256Hex(validTarGz);

            var multiFileTarGz = CreateTarGzArchive(
            [
                ("vellum", stubBinary),
                ("libe_sqlite3.so", Encoding.UTF8.GetBytes("unexpected-sidecar"))
            ]);
            var multiFileHash = ComputeSha256Hex(multiFileTarGz);

            // 1. Happy path
            var installDirOk = Path.Combine(tempDir, "install-ok");
            await using (var server = CreateReleaseServer(archiveName, validTarGz, $"{validHash}  {archiveName}\n"))
            {
                var runOk = await RunProcessAsync(
                    "/bin/sh",
                    [
                        installerPath,
                        "--version", "v1.2.3",
                        "--base-url", server.BaseUri.AbsoluteUri.TrimEnd('/'),
                        "--install-dir", installDirOk,
                        "--no-path-update"
                    ],
                    repoRoot,
                    cancellationToken);

                Assert.True(runOk.ExitCode == 0, $"install.sh failed (exit={runOk.ExitCode}):\nSTDOUT:\n{runOk.Stdout}\nSTDERR:\n{runOk.Stderr}");
                var installedPath = Path.Combine(installDirOk, "vellum");
                Assert.True(File.Exists(installedPath));

                var verCheck = await RunProcessAsync(installedPath, ["--version"], tempDir, cancellationToken);
                Assert.Equal(0, verCheck.ExitCode);
                Assert.Equal("1.2.3", verCheck.Stdout.Trim());
            }

            // 2. Tampered checksum
            var installDirTampered = Path.Combine(tempDir, "install-tampered");
            var wrongHash = (validHash[0] == 'a' ? 'b' : 'a') + validHash[1..];
            await using (var server = CreateReleaseServer(archiveName, validTarGz, $"{wrongHash}  {archiveName}\n"))
            {
                var runBad = await RunProcessAsync(
                    "/bin/sh",
                    [
                        installerPath,
                        "--version", "v1.2.3",
                        "--base-url", server.BaseUri.AbsoluteUri.TrimEnd('/'),
                        "--install-dir", installDirTampered,
                        "--no-path-update"
                    ],
                    repoRoot,
                    cancellationToken);

                Assert.NotEqual(0, runBad.ExitCode);
                Assert.False(File.Exists(Path.Combine(installDirTampered, "vellum")));
            }

            // 3. Multi-entry archive (loose sidecar)
            var installDirSidecar = Path.Combine(tempDir, "install-sidecar");
            await using (var server = CreateReleaseServer(archiveName, multiFileTarGz, $"{multiFileHash}  {archiveName}\n"))
            {
                var runSidecar = await RunProcessAsync(
                    "/bin/sh",
                    [
                        installerPath,
                        "--version", "v1.2.3",
                        "--base-url", server.BaseUri.AbsoluteUri.TrimEnd('/'),
                        "--install-dir", installDirSidecar,
                        "--no-path-update"
                    ],
                    repoRoot,
                    cancellationToken);

                Assert.NotEqual(0, runSidecar.ExitCode);
                Assert.False(File.Exists(Path.Combine(installDirSidecar, "vellum")));
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static LoopbackHttpServer CreateReleaseServer(string archiveName, byte[] archiveBytes, string checksumsBody) =>
        new(request =>
        {
            if (string.Equals(request.Target, $"/{archiveName}", StringComparison.Ordinal))
            {
                return new LoopbackResponse(200, "OK", archiveBytes);
            }

            if (string.Equals(request.Target, "/SHA256SUMS", StringComparison.Ordinal))
            {
                return new LoopbackResponse(200, "OK", Encoding.UTF8.GetBytes(checksumsBody));
            }

            return LoopbackHttpServer.NotFound();
        });

    private static Dictionary<string, string> CreateSyntheticReleaseArchives(string directory, string version)
    {
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rid in AllSixRids)
        {
            var ext = rid.StartsWith("win-", StringComparison.Ordinal) ? ".zip" : ".tar.gz";
            var fileName = $"vellum-{version}-{rid}{ext}";
            var payload = Encoding.UTF8.GetBytes($"synthetic-vellum-archive-{version}-{rid}");
            File.WriteAllBytes(Path.Combine(directory, fileName), payload);
            hashes[fileName] = ComputeSha256Hex(payload);
        }

        return hashes;
    }

    private static byte[] CreateZipArchive(IReadOnlyList<(string Name, byte[] Content)> entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
                using var stream = entry.Open();
                stream.Write(content);
            }
        }

        return ms.ToArray();
    }

    private static byte[] CreateTarGzArchive(IReadOnlyList<(string Name, byte[] Content)> entries)
    {
        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Ustar, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = new UstarTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(content),
                    Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                           UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                           UnixFileMode.OtherRead | UnixFileMode.OtherExecute
                };
                tar.WriteEntry(entry);
            }
        }

        return ms.ToArray();
    }

    private static string ComputeSha256Hex(byte[] data) =>
        Convert.ToHexStringLower(SHA256.HashData(data));

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Vellum.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Unable to locate repository root containing Vellum.slnx.");
    }

    private static string FindBashExecutable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return "/bin/bash";
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] knownGitBashPaths =
        [
            Path.Combine(localAppData, "Programs", "Git", "bin", "bash.exe"),
            Path.Combine(localAppData, "Programs", "Git", "usr", "bin", "bash.exe"),
            @"C:\Program Files\Git\bin\bash.exe",
            @"C:\Program Files\Git\usr\bin\bash.exe",
            @"C:\Program Files (x86)\Git\bin\bash.exe"
        ];

        foreach (var candidate in knownGitBashPaths)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(segment, "bash.exe");
            if (!File.Exists(candidate))
            {
                continue;
            }

            if (candidate.Contains("System32", StringComparison.OrdinalIgnoreCase)
                || candidate.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return candidate;
        }

        throw new InvalidOperationException("Git Bash (bash.exe) was not found on Windows.");
    }

    private static string FindPowerShellExecutable()
    {
        var systemPs = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        return File.Exists(systemPs) ? systemPs : "pwsh";
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vellum-release-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environmentOverrides = null)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        if (environmentOverrides is not null)
        {
            foreach (var (key, value) in environmentOverrides)
            {
                startInfo.Environment[key] = value;
            }
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start process '{fileName}'.");
        process.StandardInput.Close();

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        await process.WaitForExitAsync(cancellationToken);
        return (process.ExitCode, await stdoutTask, await stderrTask);
    }
}
