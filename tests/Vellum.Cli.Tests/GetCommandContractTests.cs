using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Vellum.Cli.Tests.TestSupport;
using Vellum.Core.Abstractions;
using Vellum.Core.Retrieval;
using Vellum.Core.Serialization;
using Vellum.TestSupport;

namespace Vellum.Cli.Tests;

public sealed class GetCommandContractTests
{
    private static readonly byte[] s_validPdfBytes = Encoding.ASCII.GetBytes(
        "%PDF-1.7\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<<>>\n%%EOF\n");

    [Fact]
    public async Task Get_OaJson_PublishesVerifiedArtifactAndSeparatesStdoutAndStderr()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();
        var outDir = Path.Combine(harness.RootDirectory, "artifacts");
        const string doi = "10.1038/s41586-020-2649-2";

        LoopbackHttpServer? server = null;
        server = new LoopbackHttpServer(req =>
        {
            if (req.Target == $"/works/https://doi.org/{doi}")
            {
                return LoopbackHttpServer.OkJson($$"""
                {
                  "doi": "https://doi.org/{{doi}}",
                  "title": "Array programming with NumPy",
                  "best_oa_location": {
                    "is_oa": true,
                    "pdf_url": "{{server!.Url("/numpy.pdf").AbsoluteUri}}"
                  }
                }
                """);
            }

            if (req.Target == "/numpy.pdf")
            {
                return LoopbackHttpServer.OkPdf(s_validPdfBytes);
            }

            return LoopbackHttpServer.NotFound();
        });

        await using (server)
        {
            var result = await harness.RunAsync(
                ["get", doi, "--oa", "--out", outDir, "--json"],
                ConfigureLoopback(server.BaseUri),
                ct);

            Assert.Equal(CliExitCodes.Success, result.ExitCode);
            Assert.NotEmpty(result.Stderr);

            var retrieval = JsonSerializer.Deserialize(result.Stdout, VellumJsonContext.Default.RetrievalResult);
            Assert.NotNull(retrieval);
            Assert.Equal(doi, retrieval.Identifier);
            Assert.Equal(OpenAlexRetrievalService.ProviderName, retrieval.Provider);
            Assert.Equal("Array programming with NumPy", retrieval.Title);
            Assert.Equal(Path.Combine(outDir, "10.1038_s41586-020-2649-2.pdf"), retrieval.ArtifactPath);
            Assert.Equal(s_validPdfBytes.Length, retrieval.SizeBytes);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(s_validPdfBytes)), retrieval.Sha256);
            Assert.True(retrieval.Verified);

            Assert.True(File.Exists(retrieval.ArtifactPath));
            Assert.Empty(Directory.GetFiles(outDir, $"{ArtifactPublisher.StagingFilePrefix}*"));
        }
    }

    [Fact]
    public async Task Get_OaTableMode_UsesDefaultDownloadsDirectoryAndRendersTable()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();
        const string doi = "10.1000/table-output";

        LoopbackHttpServer? server = null;
        server = new LoopbackHttpServer(req =>
        {
            if (req.Target == $"/works/https://doi.org/{doi}")
            {
                return LoopbackHttpServer.OkJson($$"""
                {
                  "doi": "https://doi.org/{{doi}}",
                  "title": "Table Output Work",
                  "best_oa_location": {
                    "is_oa": true,
                    "pdf_url": "{{server!.Url("/paper.pdf").AbsoluteUri}}"
                  }
                }
                """);
            }

            return LoopbackHttpServer.OkPdf(s_validPdfBytes);
        });

        await using (server)
        {
            var result = await harness.RunAsync(
                ["get", doi, "--oa", "--no-color"],
                ConfigureLoopback(server.BaseUri),
                ct);

            Assert.Equal(CliExitCodes.Success, result.ExitCode);
            Assert.Contains(doi, result.Stdout, StringComparison.Ordinal);
            Assert.Contains("SHA-256", result.Stdout, StringComparison.Ordinal);
            Assert.NotEmpty(result.Stderr);

            var expectedPath = Path.Combine(harness.WorkingDirectory, "downloads", "10.1000_table-output.pdf");
            Assert.True(File.Exists(expectedPath));
        }
    }

    [Fact]
    public async Task Get_WithoutOaFlag_ReturnsUsageExitCode2AndEmptyStdout()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var result = await harness.RunAsync(["get", "10.1038/s41586-020-2649-2"], ct);

        Assert.Equal(CliExitCodes.UsageError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("--oa", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_InvalidDoi_ReturnsUsageExitCode2AndEmptyStdout()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var result = await harness.RunAsync(["get", "not-a-doi", "--oa", "--json"], ct);

        Assert.Equal(CliExitCodes.UsageError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("Invalid DOI", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_NonPositiveTimeout_ReturnsUsageExitCode2()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var result = await harness.RunAsync(["get", "10.1038/s41586-020-2649-2", "--oa", "--timeout", "0"], ct);

        Assert.Equal(CliExitCodes.UsageError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("Timeout", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_DoiMismatch_ReturnsIntegrityExitCode3WithCleanStdout()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();
        var outDir = Path.Combine(harness.RootDirectory, "mismatch-out");

        LoopbackHttpServer? server = null;
        server = new LoopbackHttpServer(_ => LoopbackHttpServer.OkJson($$"""
        {
          "doi": "https://doi.org/10.9999/wrong-doi",
          "title": "Wrong Work",
          "best_oa_location": {
            "is_oa": true,
            "pdf_url": "{{server!.Url("/paper.pdf").AbsoluteUri}}"
          }
        }
        """));

        await using (server)
        {
            var result = await harness.RunAsync(
                ["get", "10.1038/s41586-020-2649-2", "--oa", "--out", outDir, "--json"],
                ConfigureLoopback(server.BaseUri),
                ct);

            Assert.Equal(CliExitCodes.IntegrityError, result.ExitCode);
            Assert.Equal(string.Empty, result.Stdout);
            Assert.Contains("mismatch", result.Stderr, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(outDir));
        }
    }

    [Fact]
    public async Task Get_HtmlInsteadOfPdf_ReturnsIntegrityExitCode3WithZeroStagedFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();
        var outDir = Path.Combine(harness.RootDirectory, "html-out");
        const string doi = "10.1000/html-page";

        LoopbackHttpServer? server = null;
        server = new LoopbackHttpServer(req =>
        {
            if (req.Target == $"/works/https://doi.org/{doi}")
            {
                return LoopbackHttpServer.OkJson($$"""
                {
                  "doi": "https://doi.org/{{doi}}",
                  "title": "HTML Page",
                  "best_oa_location": {
                    "is_oa": true,
                    "pdf_url": "{{server!.Url("/page.html").AbsoluteUri}}"
                  }
                }
                """);
            }

            return LoopbackHttpServer.OkHtml("<html><body>Access Denied</body></html>");
        });

        await using (server)
        {
            var result = await harness.RunAsync(
                ["get", doi, "--oa", "--out", outDir, "--json"],
                ConfigureLoopback(server.BaseUri),
                ct);

            Assert.Equal(CliExitCodes.IntegrityError, result.ExitCode);
            Assert.Equal(string.Empty, result.Stdout);
            Assert.Contains("%PDF-", result.Stderr, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(outDir));
        }
    }

    [Fact]
    public async Task Get_NoClobberDefaultAndForceOverwrite_RespectsExitCodes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();
        var outDir = Path.Combine(harness.RootDirectory, "clobber-out");
        const string doi = "10.1000/clobber-test";
        var currentPdf = s_validPdfBytes;

        LoopbackHttpServer? server = null;
        server = new LoopbackHttpServer(req =>
        {
            if (req.Target == $"/works/https://doi.org/{doi}")
            {
                return LoopbackHttpServer.OkJson($$"""
                {
                  "doi": "https://doi.org/{{doi}}",
                  "title": "Clobber Test",
                  "best_oa_location": {
                    "is_oa": true,
                    "pdf_url": "{{server!.Url("/paper.pdf").AbsoluteUri}}"
                  }
                }
                """);
            }

            return LoopbackHttpServer.OkPdf(currentPdf);
        });

        await using (server)
        {
            var first = await harness.RunAsync(
                ["get", doi, "--oa", "--out", outDir, "--json"],
                ConfigureLoopback(server.BaseUri),
                ct);

            Assert.Equal(CliExitCodes.Success, first.ExitCode);

            var revisedPdf = Encoding.ASCII.GetBytes("%PDF-1.7\n% revised\n%%EOF\n");
            currentPdf = revisedPdf;

            var second = await harness.RunAsync(
                ["get", doi, "--oa", "--out", outDir, "--json"],
                ConfigureLoopback(server.BaseUri),
                ct);

            Assert.Equal(CliExitCodes.OperationalError, second.ExitCode);
            Assert.Equal(string.Empty, second.Stdout);
            Assert.Contains("--force", second.Stderr, StringComparison.Ordinal);

            var third = await harness.RunAsync(
                ["get", doi, "--oa", "--out", outDir, "--force", "--json"],
                ConfigureLoopback(server.BaseUri),
                ct);

            Assert.Equal(CliExitCodes.Success, third.ExitCode);
            var artifact = JsonSerializer.Deserialize(third.Stdout, VellumJsonContext.Default.RetrievalResult);
            Assert.NotNull(artifact);
            Assert.Equal(revisedPdf, await File.ReadAllBytesAsync(artifact.ArtifactPath, ct));
        }
    }

    [Fact]
    public async Task Get_DefaultProductionSecurityOptions_BlockLoopbackHttpOpenAlexUri()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();
        await using var server = new LoopbackHttpServer(_ => LoopbackHttpServer.OkJson("{}"));

        var result = await harness.RunAsync(
            ["get", "10.1038/s41586-020-2649-2", "--oa", "--json"],
            services => services.AddSingleton(new OpenAlexOptions { BaseUri = server.BaseUri }),
            ct);

        Assert.Equal(CliExitCodes.OperationalError, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("HTTPS", result.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(server.Requests);
    }

    private static Action<IServiceCollection> ConfigureLoopback(Uri baseUri) =>
        services =>
        {
            services.AddSingleton(new HttpSecurityOptions(AllowLoopbackForTesting: true, AllowHttpForTesting: true));
            services.AddSingleton(new OpenAlexOptions { BaseUri = baseUri });
        };
}
