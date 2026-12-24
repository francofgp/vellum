using System.Security.Cryptography;
using System.Text;
using Vellum.Core.Abstractions;
using Vellum.Core.Retrieval;
using Vellum.Core.Tests.TestSupport;
using Vellum.TestSupport;

namespace Vellum.Core.Tests.Retrieval;

public sealed class OpenAlexRetrievalTests
{
    private static readonly HttpSecurityOptions s_loopbackTestOptions =
        new(AllowLoopbackForTesting: true, AllowHttpForTesting: true);

    private static readonly byte[] s_validPdfBytes = Encoding.ASCII.GetBytes(
        "%PDF-1.7\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<<>>\n%%EOF\n");

    [Theory]
    [InlineData("10.1038/s41586-020-2649-2", "10.1038/s41586-020-2649-2")]
    [InlineData("https://doi.org/10.1038/S41586-020-2649-2", "10.1038/s41586-020-2649-2")]
    [InlineData("http://dx.doi.org/10.1038/s41586-020-2649-2", "10.1038/s41586-020-2649-2")]
    [InlineData("  doi: 10.48550/arXiv.1706.03762  ", "10.48550/arxiv.1706.03762")]
    public void NormalizeDoi_AcceptsCanonicalAndPrefixedForms(string raw, string expected)
    {
        Assert.Equal(expected, OpenAlexClient.NormalizeDoi(raw));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-doi")]
    [InlineData("10.123/too-short-registrant")]
    [InlineData("10.1234567890/too-long-registrant")]
    [InlineData("10.1038/")]
    [InlineData("10.1038/has spaces")]
    public void NormalizeDoi_InvalidFormat_ThrowsUsageException(string raw)
    {
        var ex = Assert.Throws<VellumUsageException>(() => OpenAlexClient.NormalizeDoi(raw));
        Assert.Equal(CliExitCodes.UsageError, ex.ExitCode);
    }

    [Fact]
    public async Task RetrieveAsync_HappyPath_ResolvesOpenAlexDownloadsPdfVerifiesSha256AndPublishesAtomically()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var outputDir = temp.SubPath("downloads");
        const string doi = "10.1038/s41586-020-2649-2";

        LoopbackHttpServer? server = null;
        server = new LoopbackHttpServer(req =>
        {
            if (req.Target == $"/works/https://doi.org/{doi}")
            {
                var pdfUrl = server!.Url("/redirect-to-pdf").AbsoluteUri;
                var json = $$"""
                {
                  "id": "https://openalex.org/W12345",
                  "doi": "https://doi.org/{{doi}}",
                  "title": "Array programming with NumPy",
                  "open_access": {
                    "is_oa": true,
                    "oa_status": "gold",
                    "oa_url": "{{pdfUrl}}"
                  },
                  "best_oa_location": {
                    "is_oa": true,
                    "pdf_url": "{{pdfUrl}}"
                  }
                }
                """;
                return LoopbackHttpServer.OkJson(json);
            }

            if (req.Target == "/redirect-to-pdf")
            {
                return LoopbackHttpServer.Redirect("/files/numpy.pdf");
            }

            if (req.Target == "/files/numpy.pdf")
            {
                return LoopbackHttpServer.OkPdf(s_validPdfBytes);
            }

            return LoopbackHttpServer.NotFound();
        });

        await using (server)
        {
            using var downloader = new SafeHttpDownloader(s_loopbackTestOptions);
            var client = new OpenAlexClient(downloader, new OpenAlexOptions { BaseUri = server.BaseUri });
            var publisher = new ArtifactPublisher();
            var service = new OpenAlexRetrievalService(client, downloader, publisher);

            var progressMessages = new List<string>();
            var result = await service.RetrieveAsync(
                new OpenAlexRetrievalRequest(
                    Identifier: $"https://doi.org/{doi.ToUpperInvariant()}",
                    OutputDirectory: outputDir,
                    MaxBytes: 1024 * 1024,
                    Force: false,
                    Timeout: TimeSpan.FromSeconds(15)),
                reportProgress: progressMessages.Add,
                cancellationToken: ct);

            var expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(s_validPdfBytes));

            Assert.Equal(doi, result.Identifier);
            Assert.Equal(OpenAlexRetrievalService.ProviderName, result.Provider);
            Assert.Equal("Array programming with NumPy", result.Title);
            Assert.Equal("10.1038_s41586-020-2649-2.pdf", result.FileName);
            Assert.Equal(Path.Combine(outputDir, "10.1038_s41586-020-2649-2.pdf"), result.ArtifactPath);
            Assert.Equal(s_validPdfBytes.Length, result.SizeBytes);
            Assert.Equal(expectedSha256, result.Sha256);
            Assert.Equal(server.Url("/files/numpy.pdf").AbsoluteUri, result.OriginUrl);
            Assert.True(result.Verified);

            Assert.True(File.Exists(result.ArtifactPath));
            Assert.Equal(s_validPdfBytes, await File.ReadAllBytesAsync(result.ArtifactPath, ct));
            Assert.Empty(Directory.GetFiles(outputDir, $"{ArtifactPublisher.StagingFilePrefix}*"));
            Assert.NotEmpty(progressMessages);
        }
    }

    [Fact]
    public async Task GetWorkByDoiAsync_FallsBackFromBestOaLocationToLocationsThenOpenAccessOaUrl()
    {
        var ct = TestContext.Current.CancellationToken;
        const string doiFromLocations = "10.1000/loc-fallback";
        const string doiFromOaUrl = "10.1000/oa-fallback";

        LoopbackHttpServer? server = null;
        server = new LoopbackHttpServer(req =>
        {
            if (req.Target == $"/works/https://doi.org/{doiFromLocations}")
            {
                var locPdf = server!.Url("/from-locations.pdf").AbsoluteUri;
                var oaUrl = server.Url("/from-oa-url.pdf").AbsoluteUri;
                return LoopbackHttpServer.OkJson($$"""
                {
                  "doi": "https://doi.org/{{doiFromLocations}}",
                  "title": "Location Fallback",
                  "best_oa_location": { "is_oa": true, "pdf_url": null },
                  "locations": [
                    { "is_oa": false, "pdf_url": "https://closed.example/no.pdf" },
                    { "is_oa": true, "pdf_url": "{{locPdf}}" }
                  ],
                  "open_access": { "is_oa": true, "oa_url": "{{oaUrl}}" }
                }
                """);
            }

            if (req.Target == $"/works/https://doi.org/{doiFromOaUrl}")
            {
                var oaUrl = server!.Url("/from-oa-url.pdf").AbsoluteUri;
                return LoopbackHttpServer.OkJson($$"""
                {
                  "doi": "https://doi.org/{{doiFromOaUrl}}",
                  "title": "OA URL Fallback",
                  "open_access": { "is_oa": true, "oa_url": "{{oaUrl}}" }
                }
                """);
            }

            return LoopbackHttpServer.NotFound();
        });

        await using (server)
        {
            using var downloader = new SafeHttpDownloader(s_loopbackTestOptions);
            var client = new OpenAlexClient(downloader, new OpenAlexOptions { BaseUri = server.BaseUri });

            var work1 = await client.GetWorkByDoiAsync(doiFromLocations, ct);
            Assert.Equal(server.Url("/from-locations.pdf"), work1.BestPdfUri);

            var work2 = await client.GetWorkByDoiAsync(doiFromOaUrl, ct);
            Assert.Equal(server.Url("/from-oa-url.pdf"), work2.BestPdfUri);
        }
    }

    [Fact]
    public async Task RetrieveAsync_ReturnedDoiMismatch_ThrowsIntegrityExceptionWithZeroStagedLeftovers()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var outputDir = temp.SubPath("downloads");
        const string requestedDoi = "10.1038/s41586-020-2649-2";

        LoopbackHttpServer? server = null;
        server = new LoopbackHttpServer(_ => LoopbackHttpServer.OkJson($$"""
        {
          "doi": "https://doi.org/10.9999/completely-different-work",
          "title": "Wrong Work",
          "best_oa_location": {
            "is_oa": true,
            "pdf_url": "{{server!.Url("/paper.pdf").AbsoluteUri}}"
          }
        }
        """));

        await using (server)
        {
            using var downloader = new SafeHttpDownloader(s_loopbackTestOptions);
            var client = new OpenAlexClient(downloader, new OpenAlexOptions { BaseUri = server.BaseUri });
            var service = new OpenAlexRetrievalService(client, downloader, new ArtifactPublisher());

            var ex = await Assert.ThrowsAsync<VellumIntegrityException>(() =>
                service.RetrieveAsync(
                    new OpenAlexRetrievalRequest(requestedDoi, outputDir, 1024 * 1024, false, TimeSpan.FromSeconds(15)),
                    cancellationToken: ct));

            Assert.Equal(CliExitCodes.IntegrityError, ex.ExitCode);
            Assert.Contains("mismatch", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(outputDir));
        }
    }

    [Fact]
    public async Task RetrieveAsync_HtmlReturnedInsteadOfPdf_ThrowsIntegrityExceptionAndDeletesStagedFile()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var outputDir = temp.SubPath("downloads");
        const string doi = "10.1000/html-paywall";

        LoopbackHttpServer? server = null;
        server = new LoopbackHttpServer(req =>
        {
            if (req.Target == $"/works/https://doi.org/{doi}")
            {
                return LoopbackHttpServer.OkJson($$"""
                {
                  "doi": "https://doi.org/{{doi}}",
                  "title": "Paywall Masquerade",
                  "best_oa_location": {
                    "is_oa": true,
                    "pdf_url": "{{server!.Url("/not-a-pdf").AbsoluteUri}}"
                  }
                }
                """);
            }

            return LoopbackHttpServer.OkHtml("<!DOCTYPE html><html><body>Please subscribe</body></html>");
        });

        await using (server)
        {
            using var downloader = new SafeHttpDownloader(s_loopbackTestOptions);
            var client = new OpenAlexClient(downloader, new OpenAlexOptions { BaseUri = server.BaseUri });
            var service = new OpenAlexRetrievalService(client, downloader, new ArtifactPublisher());

            var ex = await Assert.ThrowsAsync<VellumIntegrityException>(() =>
                service.RetrieveAsync(
                    new OpenAlexRetrievalRequest(doi, outputDir, 1024 * 1024, false, TimeSpan.FromSeconds(15)),
                    cancellationToken: ct));

            Assert.Equal(CliExitCodes.IntegrityError, ex.ExitCode);
            Assert.Empty(Directory.GetFiles(outputDir));
        }
    }

    [Fact]
    public async Task RetrieveAsync_NoClobberDefaultAndForceOverwrite()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var outputDir = temp.SubPath("downloads");
        const string doi = "10.1000/no-clobber";
        var currentPdf = s_validPdfBytes;

        LoopbackHttpServer? server = null;
        server = new LoopbackHttpServer(req =>
        {
            if (req.Target == $"/works/https://doi.org/{doi}")
            {
                return LoopbackHttpServer.OkJson($$"""
                {
                  "doi": "https://doi.org/{{doi}}",
                  "title": "No Clobber Paper",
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
            using var downloader = new SafeHttpDownloader(s_loopbackTestOptions);
            var client = new OpenAlexClient(downloader, new OpenAlexOptions { BaseUri = server.BaseUri });
            var service = new OpenAlexRetrievalService(client, downloader, new ArtifactPublisher());

            var first = await service.RetrieveAsync(
                new OpenAlexRetrievalRequest(doi, outputDir, 1024 * 1024, Force: false, TimeSpan.FromSeconds(15)),
                cancellationToken: ct);

            var secondPdf = Encoding.ASCII.GetBytes("%PDF-1.7\n% revised content\n%%EOF\n");
            currentPdf = secondPdf;

            // Without Force -> operational error advising --force, original untouched
            var opEx = await Assert.ThrowsAsync<VellumOperationalException>(() =>
                service.RetrieveAsync(
                    new OpenAlexRetrievalRequest(doi, outputDir, 1024 * 1024, Force: false, TimeSpan.FromSeconds(15)),
                    cancellationToken: ct));

            Assert.Equal(CliExitCodes.OperationalError, opEx.ExitCode);
            Assert.Contains("--force", opEx.Message, StringComparison.Ordinal);
            Assert.Equal(s_validPdfBytes, await File.ReadAllBytesAsync(first.ArtifactPath, ct));
            Assert.Empty(Directory.GetFiles(outputDir, $"{ArtifactPublisher.StagingFilePrefix}*"));

            // With Force -> overwrites cleanly
            var second = await service.RetrieveAsync(
                new OpenAlexRetrievalRequest(doi, outputDir, 1024 * 1024, Force: true, TimeSpan.FromSeconds(15)),
                cancellationToken: ct);

            Assert.Equal(first.ArtifactPath, second.ArtifactPath);
            Assert.Equal(secondPdf, await File.ReadAllBytesAsync(second.ArtifactPath, ct));
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(secondPdf)), second.Sha256);
        }
    }

    [Fact]
    public async Task RetrieveAsync_NoOpenAccessPdfUrl_ThrowsOperationalException()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var outputDir = temp.SubPath("downloads");
        const string doi = "10.1000/closed-work";

        await using var server = new LoopbackHttpServer(_ => LoopbackHttpServer.OkJson($$"""
        {
          "doi": "https://doi.org/{{doi}}",
          "title": "Closed Access Work",
          "open_access": { "is_oa": false, "oa_url": null },
          "best_oa_location": null,
          "locations": []
        }
        """));

        using var downloader = new SafeHttpDownloader(s_loopbackTestOptions);
        var client = new OpenAlexClient(downloader, new OpenAlexOptions { BaseUri = server.BaseUri });
        var service = new OpenAlexRetrievalService(client, downloader, new ArtifactPublisher());

        var ex = await Assert.ThrowsAsync<VellumOperationalException>(() =>
            service.RetrieveAsync(
                new OpenAlexRetrievalRequest(doi, outputDir, 1024 * 1024, false, TimeSpan.FromSeconds(15)),
                cancellationToken: ct));

        Assert.Equal(CliExitCodes.OperationalError, ex.ExitCode);
        Assert.False(Directory.Exists(outputDir));
    }

    [Fact]
    public async Task RetrieveAsync_MalformedJsonFromOpenAlex_ThrowsIntegrityException()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var outputDir = temp.SubPath("downloads");
        const string doi = "10.1000/malformed-json";

        await using var server = new LoopbackHttpServer(_ => LoopbackHttpServer.OkHtml("<html>not json</html>"));

        using var downloader = new SafeHttpDownloader(s_loopbackTestOptions);
        var client = new OpenAlexClient(downloader, new OpenAlexOptions { BaseUri = server.BaseUri });
        var service = new OpenAlexRetrievalService(client, downloader, new ArtifactPublisher());

        var ex = await Assert.ThrowsAsync<VellumIntegrityException>(() =>
            service.RetrieveAsync(
                new OpenAlexRetrievalRequest(doi, outputDir, 1024 * 1024, false, TimeSpan.FromSeconds(15)),
                cancellationToken: ct));

        Assert.Equal(CliExitCodes.IntegrityError, ex.ExitCode);
    }

    [Fact]
    public async Task RetrieveAsync_TimeoutExceeded_ThrowsOperationalExceptionAndCleansStagedFile()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var outputDir = temp.SubPath("downloads");
        const string doi = "10.1000/slow-pdf";

        LoopbackHttpServer? server = null;
        server = new LoopbackHttpServer(req =>
        {
            if (req.Target == $"/works/https://doi.org/{doi}")
            {
                return LoopbackHttpServer.OkJson($$"""
                {
                  "doi": "https://doi.org/{{doi}}",
                  "title": "Slow PDF",
                  "best_oa_location": {
                    "is_oa": true,
                    "pdf_url": "{{server!.Url("/slow.pdf").AbsoluteUri}}"
                  }
                }
                """);
            }

            return new LoopbackResponse(200, "OK", s_validPdfBytes, Delay: TimeSpan.FromSeconds(5));
        });

        await using (server)
        {
            using var downloader = new SafeHttpDownloader(s_loopbackTestOptions);
            var client = new OpenAlexClient(downloader, new OpenAlexOptions { BaseUri = server.BaseUri });
            var service = new OpenAlexRetrievalService(client, downloader, new ArtifactPublisher());

            var ex = await Assert.ThrowsAsync<VellumOperationalException>(() =>
                service.RetrieveAsync(
                    new OpenAlexRetrievalRequest(doi, outputDir, 1024 * 1024, false, TimeSpan.FromMilliseconds(200)),
                    cancellationToken: ct));

            Assert.Equal(CliExitCodes.OperationalError, ex.ExitCode);
            Assert.Contains("timed out", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Directory.GetFiles(outputDir));
        }
    }
}
