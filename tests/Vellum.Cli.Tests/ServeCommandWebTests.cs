using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vellum.Cli.Commands.Serve;
using Vellum.Cli.Infrastructure;
using Vellum.Cli.Tests.TestSupport;
using Vellum.Core.Abstractions;
using Vellum.Core.Retrieval;
using Vellum.Core.Serialization;
using Vellum.P2pSpike;
using Vellum.TestSupport;

namespace Vellum.Cli.Tests;

public sealed class ServeCommandWebTests
{
    private static readonly byte[] s_validPdfBytes = Encoding.ASCII.GetBytes(
        "%PDF-1.7\n1 0 obj\n<< /Type /Catalog >>\nendobj\ntrailer\n<<>>\n%%EOF\n");

    [Theory]
    [InlineData("127.0.0.1:8743", 8743, true)]
    [InlineData("localhost:8743", 8743, true)]
    [InlineData("LOCALHOST:8743", 8743, true)]
    [InlineData("127.0.0.1", 80, true)]
    [InlineData("localhost", 80, true)]
    [InlineData("127.0.0.1:9999", 8743, false)]
    [InlineData("127.0.0.1", 8743, false)]
    [InlineData("evil.example:8743", 8743, false)]
    [InlineData("127.0.0.1.evil.example:8743", 8743, false)]
    [InlineData("localhost.evil.example:8743", 8743, false)]
    [InlineData("192.168.1.5:8743", 8743, false)]
    [InlineData("[::1]:8743", 8743, false)]
    [InlineData("", 8743, false)]
    public void LocalRequestSecurity_HostValidation_EnforcesStrictLoopbackBinding(
        string hostHeader,
        int boundPort,
        bool expected)
    {
        Assert.Equal(expected, LocalRequestSecurity.IsAllowedHostHeader(hostHeader, boundPort));
    }

    [Theory]
    [InlineData("http://127.0.0.1:8743", 8743, true)]
    [InlineData("http://localhost:8743", 8743, true)]
    [InlineData("https://127.0.0.1:8743", 8743, false)]
    [InlineData("http://127.0.0.1:9999", 8743, false)]
    [InlineData("http://evil.example:8743", 8743, false)]
    [InlineData("https://evil.example", 8743, false)]
    [InlineData("null", 8743, false)]
    [InlineData("", 8743, false)]
    public void LocalRequestSecurity_OriginValidation_EnforcesExactSameOrigin(
        string originHeader,
        int boundPort,
        bool expected)
    {
        Assert.Equal(expected, LocalRequestSecurity.IsAllowedSameOrigin(originHeader, boundPort));
    }

    [Fact]
    public async Task Serve_InvalidPort_ExitsUsage2WithCleanStdout()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var negResult = await harness.RunAsync(["serve", "--port", "-1"], ct);
        Assert.Equal(CliExitCodes.UsageError, negResult.ExitCode);
        Assert.Equal(string.Empty, negResult.Stdout);
        Assert.Contains("Port", negResult.Stderr, StringComparison.Ordinal);

        var highResult = await harness.RunAsync(["serve", "--port", "70000"], ct);
        Assert.Equal(CliExitCodes.UsageError, highResult.ExitCode);
        Assert.Equal(string.Empty, highResult.Stdout);
        Assert.Contains("Port", highResult.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Serve_EndToEnd_AssetsStatusCatalogsSearchAndSecurityGuards()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();

        var jsonlPath = Path.Combine(harness.RootDirectory, "works.jsonl");
        const string payload =
            "{\"id\":\"w-1\",\"title\":\"A Mathematical Theory of Communication\",\"authors\":\"Claude E. Shannon\",\"year\":1948,\"doi\":\"10.1002/j.1538-7305.1948.tb01338.x\",\"language\":\"en\",\"format\":\"pdf\"}\n" +
            "{\"id\":\"w-2\",\"title\":\"Computing Machinery and Intelligence\",\"authors\":\"Alan M. Turing\",\"year\":1950,\"doi\":\"10.1093/mind/LIX.236.433\",\"language\":\"en\",\"format\":\"pdf\"}\n";
        await File.WriteAllTextAsync(jsonlPath, payload, Encoding.UTF8, ct);

        var importRes = await harness.RunAsync(
            ["catalog", "import", jsonlPath, "--name", "classics", "--json"],
            ct);
        Assert.Equal(CliExitCodes.Success, importRes.ExitCode);

        var browserSpy = new SignalBrowserLauncher();
        using var serverCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var serveTask = harness.RunAsync(
            ["serve", "--port", "0", "--open"],
            services => services.Replace(ServiceDescriptor.Singleton<IBrowserLauncher>(browserSpy)),
            serverCts.Token);

        var boundUri = await browserSpy.WaitForUrlAsync(TimeSpan.FromSeconds(15), ct);
        Assert.Equal("127.0.0.1", boundUri.Host);
        Assert.True(boundUri.Port > 0);

        using var http = new HttpClient { BaseAddress = boundUri };

        try
        {
            // 1. Embedded offline HTML/CSS/JS/License assets — zero external CDN links, strict CSP.
            using (var indexResp = await http.GetAsync("/", ct))
            {
                Assert.Equal(HttpStatusCode.OK, indexResp.StatusCode);
                Assert.Equal("text/html", indexResp.Content.Headers.ContentType?.MediaType);
                Assert.True(indexResp.Headers.TryGetValues("Content-Security-Policy", out var cspValues));
                Assert.Contains("default-src 'self'", string.Join(" ", cspValues), StringComparison.Ordinal);
                Assert.Equal("DENY", string.Join("", indexResp.Headers.GetValues("X-Frame-Options")));
                Assert.Equal("nosniff", string.Join("", indexResp.Headers.GetValues("X-Content-Type-Options")));

                var html = await indexResp.Content.ReadAsStringAsync(ct);
                Assert.Contains("/assets/simple.min.css", html, StringComparison.Ordinal);
                Assert.Contains("/assets/vellum.css", html, StringComparison.Ordinal);
                Assert.Contains("/assets/app.js", html, StringComparison.Ordinal);
                Assert.DoesNotContain("https://", html, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
            }

            using (var simpleCssResp = await http.GetAsync("/assets/simple.min.css", ct))
            {
                Assert.Equal(HttpStatusCode.OK, simpleCssResp.StatusCode);
                Assert.Equal("text/css", simpleCssResp.Content.Headers.ContentType?.MediaType);
                var css = await simpleCssResp.Content.ReadAsStringAsync(ct);
                Assert.True(css.Length > 2000);
            }

            using (var vellumCssResp = await http.GetAsync("/assets/vellum.css", ct))
            {
                Assert.Equal(HttpStatusCode.OK, vellumCssResp.StatusCode);
                var css = await vellumCssResp.Content.ReadAsStringAsync(ct);
                Assert.Contains("72rem", css, StringComparison.Ordinal);
            }

            using (var appJsResp = await http.GetAsync("/assets/app.js", ct))
            {
                Assert.Equal(HttpStatusCode.OK, appJsResp.StatusCode);
                var js = await appJsResp.Content.ReadAsStringAsync(ct);
                Assert.Contains("/api/search", js, StringComparison.Ordinal);
                Assert.Contains("/api/retrieve", js, StringComparison.Ordinal);
                Assert.DoesNotContain("innerHTML", js, StringComparison.Ordinal);
            }

            using (var licenseResp = await http.GetAsync("/licenses/simple-css", ct))
            {
                Assert.Equal(HttpStatusCode.OK, licenseResp.StatusCode);
                var license = await licenseResp.Content.ReadAsStringAsync(ct);
                Assert.Contains("MIT License", license, StringComparison.Ordinal);
            }

            // 2. GET /api/status
            using (var statusResp = await http.GetAsync("/api/status", ct))
            {
                Assert.Equal(HttpStatusCode.OK, statusResp.StatusCode);
                var json = await statusResp.Content.ReadAsStringAsync(ct);
                var status = JsonSerializer.Deserialize(json, VellumJsonContext.Default.WebStatusResponse);
                Assert.NotNull(status);
                Assert.True(status.Healthy);
                Assert.True(status.Fts5Available);
                Assert.Equal(1, status.CatalogCount);
                Assert.Equal(2, status.TotalWorks);
                Assert.Equal(boundUri.AbsoluteUri.TrimEnd('/'), status.BoundUrl);
            }

            // 3. GET /api/catalogs
            using (var catalogsResp = await http.GetAsync("/api/catalogs", ct))
            {
                Assert.Equal(HttpStatusCode.OK, catalogsResp.StatusCode);
                var json = await catalogsResp.Content.ReadAsStringAsync(ct);
                var list = JsonSerializer.Deserialize(json, VellumJsonContext.Default.CatalogListResult);
                Assert.NotNull(list);
                Assert.Equal(1, list.CatalogCount);
                Assert.Equal("classics", list.Catalogs[0].Name);
            }

            // 4. GET /api/search (FTS5, filters, Identifier, pagination, and bad params -> 400)
            using (var searchResp = await http.GetAsync("/api/search?q=communication&author=shannon&catalog=classics&limit=10&offset=0", ct))
            {
                Assert.Equal(HttpStatusCode.OK, searchResp.StatusCode);
                var json = await searchResp.Content.ReadAsStringAsync(ct);
                var search = JsonSerializer.Deserialize(json, VellumJsonContext.Default.SearchResult);
                Assert.NotNull(search);
                Assert.Equal(1, search.TotalReturned);
                Assert.Equal("A Mathematical Theory of Communication", search.Hits[0].Title);
            }

            using (var badSearchResp = await http.GetAsync("/api/search?limit=0", ct))
            {
                Assert.Equal(HttpStatusCode.BadRequest, badSearchResp.StatusCode);
                var err = JsonSerializer.Deserialize(
                    await badSearchResp.Content.ReadAsStringAsync(ct),
                    VellumJsonContext.Default.WebErrorResponse);
                Assert.NotNull(err);
                Assert.Equal(CliExitCodes.UsageError, err.ExitCode);
            }

            // 5. Anti-DNS-rebinding: foreign Host header rejected with 403 Forbidden.
            using (var foreignHostReq = new HttpRequestMessage(HttpMethod.Get, "/api/status"))
            {
                foreignHostReq.Headers.Host = $"evil.example:{boundUri.Port}";
                using var foreignHostResp = await http.SendAsync(foreignHostReq, ct);
                Assert.Equal(HttpStatusCode.Forbidden, foreignHostResp.StatusCode);
            }

            // 6. Anti-CSRF: missing Origin, null Origin, cross-origin Origin, and cross-site Sec-Fetch-Site rejected with 403.
            foreach (var badOrigin in new string?[] { null, "null", "https://evil.example", $"http://127.0.0.1:{boundUri.Port + 1}" })
            {
                using var csrfReq = new HttpRequestMessage(HttpMethod.Post, "/api/retrieve")
                {
                    Content = new StringContent("{\"mode\":\"oa\",\"identifier\":\"10.1000/test\"}", Encoding.UTF8, "application/json")
                };
                if (badOrigin is not null)
                {
                    csrfReq.Headers.TryAddWithoutValidation("Origin", badOrigin);
                }

                using var csrfResp = await http.SendAsync(csrfReq, ct);
                Assert.Equal(HttpStatusCode.Forbidden, csrfResp.StatusCode);
            }

            using (var crossSiteReq = new HttpRequestMessage(HttpMethod.Post, "/api/retrieve")
            {
                Content = new StringContent("{\"mode\":\"oa\",\"identifier\":\"10.1000/test\"}", Encoding.UTF8, "application/json")
            })
            {
                crossSiteReq.Headers.TryAddWithoutValidation("Origin", boundUri.AbsoluteUri.TrimEnd('/'));
                crossSiteReq.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
                using var crossSiteResp = await http.SendAsync(crossSiteReq, ct);
                Assert.Equal(HttpStatusCode.Forbidden, crossSiteResp.StatusCode);
            }

            // 7. Bounded POST request body: > 64 KiB rejected with 413 Payload Too Large.
            using (var hugeReq = new HttpRequestMessage(HttpMethod.Post, "/api/retrieve")
            {
                Content = new StringContent(new string('a', 70 * 1024), Encoding.UTF8, "application/json")
            })
            {
                hugeReq.Headers.TryAddWithoutValidation("Origin", boundUri.AbsoluteUri.TrimEnd('/'));
                using var hugeResp = await http.SendAsync(hugeReq, ct);
                Assert.Equal(HttpStatusCode.RequestEntityTooLarge, hugeResp.StatusCode);
            }
        }
        finally
        {
            await serverCts.CancelAsync();
        }

        var serveResult = await serveTask;
        Assert.Equal(CliExitCodes.Success, serveResult.ExitCode);
        Assert.Equal(string.Empty, serveResult.Stdout);
        Assert.Contains(boundUri.AbsoluteUri.TrimEnd('/'), serveResult.Stderr, StringComparison.Ordinal);
        Assert.Contains("stopped", serveResult.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Serve_ExplicitPostRetrieve_OpenAccessAndSelectiveBitTorrentLoopback()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new CliTestHarness();
        await using var swarm = await LoopbackSwarmHarness.StartAsync(ct);

        const string doi = "10.1000/web-oa-paper";
        LoopbackHttpServer? oaServer = null;
        oaServer = new LoopbackHttpServer(req =>
        {
            if (req.Target == $"/works/https://doi.org/{doi}")
            {
                return LoopbackHttpServer.OkJson($$"""
                {
                  "doi": "https://doi.org/{{doi}}",
                  "title": "Web UI Retrieved OA Paper",
                  "best_oa_location": {
                    "is_oa": true,
                    "pdf_url": "{{oaServer!.Url("/web-paper.pdf").AbsoluteUri}}"
                  }
                }
                """);
            }

            if (req.Target == "/web-paper.pdf")
            {
                return LoopbackHttpServer.OkPdf(s_validPdfBytes);
            }

            return LoopbackHttpServer.NotFound();
        });

        await using (oaServer)
        {
            var browserSpy = new SignalBrowserLauncher();
            using var serverCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var serveTask = harness.RunAsync(
                ["serve", "--port", "0", "--open"],
                services =>
                {
                    services.Replace(ServiceDescriptor.Singleton<IBrowserLauncher>(browserSpy));
                    services.AddSingleton(new HttpSecurityOptions(AllowLoopbackForTesting: true, AllowHttpForTesting: true));
                    services.AddSingleton(new OpenAlexOptions { BaseUri = oaServer.BaseUri });
                    services.Replace(ServiceDescriptor.Singleton(new TorrentEngineOptions
                    {
                        LoopbackOnly = true,
                        EnableDht = false,
                        ListenPort = 0
                    }));
                    services.Replace(ServiceDescriptor.Singleton<ITorrentEngine>(sp =>
                        new MonoTorrentEngine(sp.GetRequiredService<TorrentEngineOptions>())));
                },
                serverCts.Token);

            var boundUri = await browserSpy.WaitForUrlAsync(TimeSpan.FromSeconds(15), ct);
            var origin = boundUri.AbsoluteUri.TrimEnd('/');
            using var http = new HttpClient { BaseAddress = boundUri };

            try
            {
                // 1. Explicit OA Retrieval via POST /api/retrieve with same-origin Origin header.
                using (var oaReq = new HttpRequestMessage(HttpMethod.Post, "/api/retrieve")
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(
                            new Vellum.Core.Web.WebRetrieveRequest { Mode = "oa", Identifier = doi },
                            VellumJsonContext.Default.WebRetrieveRequest),
                        Encoding.UTF8,
                        "application/json")
                })
                {
                    oaReq.Headers.TryAddWithoutValidation("Origin", origin);
                    using var oaResp = await http.SendAsync(oaReq, ct);
                    Assert.Equal(HttpStatusCode.OK, oaResp.StatusCode);

                    var retrieved = JsonSerializer.Deserialize(
                        await oaResp.Content.ReadAsStringAsync(ct),
                        VellumJsonContext.Default.RetrievalResult);
                    Assert.NotNull(retrieved);
                    Assert.Equal(OpenAlexRetrievalService.ProviderName, retrieved.Provider);
                    Assert.Equal(doi, retrieved.Identifier);
                    Assert.True(File.Exists(retrieved.ArtifactPath));
                    Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(s_validPdfBytes)), retrieved.Sha256);
                }

                // 2. Explicit selective BitTorrent Retrieval via POST /api/retrieve against 127.0.0.1 swarm.
                var expectedBtSha256 = ComputeExpectedDeterministicSha256(
                    LoopbackSwarmHarness.File2LengthBytes,
                    seed: 202);

                using (var btReq = new HttpRequestMessage(HttpMethod.Post, "/api/retrieve")
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(
                            new Vellum.Core.Web.WebRetrieveRequest
                            {
                                Mode = "bittorrent",
                                Manifest = swarm.TorrentPath,
                                File = "1",
                                Peers = true,
                                TimeoutSeconds = 30
                            },
                            VellumJsonContext.Default.WebRetrieveRequest),
                        Encoding.UTF8,
                        "application/json")
                })
                {
                    btReq.Headers.TryAddWithoutValidation("Origin", origin);
                    using var btResp = await http.SendAsync(btReq, ct);
                    Assert.Equal(HttpStatusCode.OK, btResp.StatusCode);

                    var retrieved = JsonSerializer.Deserialize(
                        await btResp.Content.ReadAsStringAsync(ct),
                        VellumJsonContext.Default.RetrievalResult);
                    Assert.NotNull(retrieved);
                    Assert.Equal(TorrentRetrievalService.ProviderName, retrieved.Provider);
                    Assert.Equal("file2.bin", retrieved.FileName);
                    Assert.Equal(expectedBtSha256, retrieved.Sha256);
                    Assert.True(File.Exists(retrieved.ArtifactPath));

                    var downloadsDir = Path.Combine(harness.WorkingDirectory, "downloads");
                    var files = Directory.GetFiles(downloadsDir, "*", SearchOption.AllDirectories)
                        .Select(Path.GetFileName)
                        .OrderBy(static n => n, StringComparer.Ordinal)
                        .ToArray();
                    // Only the OA PDF and the single selected file2.bin — ZERO neighbor files (file1.bin/file3.bin).
                    Assert.Equal(["10.1000_web-oa-paper.pdf", "file2.bin"], files);
                }
            }
            finally
            {
                await serverCts.CancelAsync();
            }

            var serveResult = await serveTask;
            Assert.Equal(CliExitCodes.Success, serveResult.ExitCode);
            Assert.Contains("public IP", serveResult.Stderr, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string ComputeExpectedDeterministicSha256(int lengthBytes, int seed)
    {
        var data = new byte[lengthBytes];
        var rng = new Random(seed);
        rng.NextBytes(data);
        return Convert.ToHexStringLower(SHA256.HashData(data));
    }

    private sealed class SignalBrowserLauncher : IBrowserLauncher
    {
        private readonly TaskCompletionSource<Uri> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool TryOpen(Uri url, out string? errorMessage)
        {
            _tcs.TrySetResult(url);
            errorMessage = null;
            return true;
        }

        public async Task<Uri> WaitForUrlAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            return await _tcs.Task.WaitAsync(timeoutCts.Token);
        }
    }
}
