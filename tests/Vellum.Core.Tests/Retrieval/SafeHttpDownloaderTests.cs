using System.Net;
using System.Text;
using Vellum.Core.Abstractions;
using Vellum.Core.Retrieval;
using Vellum.Core.Tests.TestSupport;
using Vellum.TestSupport;

namespace Vellum.Core.Tests.Retrieval;

public sealed class SafeHttpDownloaderTests
{
    private static readonly HttpSecurityOptions s_loopbackTestOptions =
        new(AllowLoopbackForTesting: true, AllowHttpForTesting: true);

    [Fact]
    public async Task GetStringAsync_SendsCleanUserAgentAndFollowsValidRedirects()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var server = new LoopbackHttpServer(req => req.Target switch
        {
            "/start" => LoopbackHttpServer.Redirect("/hop-2"),
            "/hop-2" => LoopbackHttpServer.OkJson("{\"ok\":true}"),
            _ => LoopbackHttpServer.NotFound()
        });

        using var downloader = new SafeHttpDownloader(s_loopbackTestOptions);
        var body = await downloader.GetStringAsync(server.Url("/start"), maxBytes: 4096, cancellationToken: ct);

        Assert.Equal("{\"ok\":true}", body);
        Assert.Equal(2, server.Requests.Count);
        Assert.All(server.Requests, req =>
        {
            Assert.True(req.Headers.TryGetValue("User-Agent", out var ua));
            Assert.Equal(SafeHttpDownloader.DefaultUserAgent, ua);
        });
    }

    [Fact]
    public async Task ProductionOptions_BlockHttpSchemeBeforeConnecting()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var server = new LoopbackHttpServer(_ => LoopbackHttpServer.OkJson("{}"));
        using var downloader = new SafeHttpDownloader(new HttpSecurityOptions(
            AllowLoopbackForTesting: true,
            AllowHttpForTesting: false));

        var ex = await Assert.ThrowsAsync<VellumOperationalException>(
            () => downloader.GetStringAsync(server.Url("/test"), maxBytes: 1024, cancellationToken: ct));

        Assert.Contains("HTTPS", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task ProductionOptions_BlockDirectLoopbackIp()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var server = new LoopbackHttpServer(_ => LoopbackHttpServer.OkJson("{}"));
        using var downloader = new SafeHttpDownloader(new HttpSecurityOptions(
            AllowLoopbackForTesting: false,
            AllowHttpForTesting: true));

        var ex = await Assert.ThrowsAsync<VellumOperationalException>(
            () => downloader.GetStringAsync(server.Url("/secret"), maxBytes: 1024, cancellationToken: ct));

        Assert.Contains("loopback", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task ProductionOptions_BlockLocalhostHostnameInsideConnectCallback()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var server = new LoopbackHttpServer(_ => LoopbackHttpServer.OkJson("{}"));
        using var downloader = new SafeHttpDownloader(new HttpSecurityOptions(
            AllowLoopbackForTesting: false,
            AllowHttpForTesting: true));

        var localhostUri = new Uri($"http://localhost:{server.BaseUri.Port}/secret");
        var ex = await Assert.ThrowsAsync<VellumOperationalException>(
            () => downloader.GetStringAsync(localhostUri, maxBytes: 1024, cancellationToken: ct));

        Assert.Contains("loopback", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(server.Requests);
    }

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://10.0.0.1/internal")]
    [InlineData("http://192.168.1.1/router")]
    [InlineData("http://[::ffff:10.0.0.1]/mapped-private")]
    [InlineData("file:///etc/passwd")]
    public async Task Redirect_ToBlockedPrivateOrUnsafeLocation_IsRejected(string redirectLocation)
    {
        var ct = TestContext.Current.CancellationToken;

        await using var server = new LoopbackHttpServer(_ => LoopbackHttpServer.Redirect(redirectLocation));
        using var downloader = new SafeHttpDownloader(s_loopbackTestOptions);

        var ex = await Assert.ThrowsAsync<VellumOperationalException>(
            () => downloader.GetStringAsync(server.Url("/entry"), maxBytes: 1024, cancellationToken: ct));

        Assert.Contains("Blocked", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Redirect_ToLoopbackWhenAllowLoopbackDisabled_IsRejected()
    {
        var ct = TestContext.Current.CancellationToken;

        using var stubHandler = new StubRedirectHandler(new Uri("https://127.0.0.1:8443/internal"));
        using var downloader = new SafeHttpDownloader(
            stubHandler,
            new HttpSecurityOptions(AllowLoopbackForTesting: false, AllowHttpForTesting: false));

        var ex = await Assert.ThrowsAsync<VellumOperationalException>(
            () => downloader.GetStringAsync(new Uri("https://api.openalex.org/works/test"), maxBytes: 1024, cancellationToken: ct));

        Assert.Contains("loopback", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, stubHandler.RequestCount);
    }

    [Fact]
    public async Task Redirect_HttpsDowngradeToHttp_IsRejectedWhenHttpDisabled()
    {
        var ct = TestContext.Current.CancellationToken;

        using var stubHandler = new StubRedirectHandler(new Uri("http://example.org/paper.pdf"));
        using var downloader = new SafeHttpDownloader(
            stubHandler,
            new HttpSecurityOptions(AllowLoopbackForTesting: false, AllowHttpForTesting: false));

        var ex = await Assert.ThrowsAsync<VellumOperationalException>(
            () => downloader.GetStringAsync(new Uri("https://api.openalex.org/works/test"), maxBytes: 1024, cancellationToken: ct));

        Assert.Contains("HTTPS", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, stubHandler.RequestCount);
    }

    [Fact]
    public async Task Redirect_ExceedingMaxRedirectCount_FailsCleanly()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var server = new LoopbackHttpServer(req =>
        {
            var step = int.Parse(req.Target.TrimStart('/'), System.Globalization.CultureInfo.InvariantCulture);
            return LoopbackHttpServer.Redirect($"/{step + 1}");
        });

        using var downloader = new SafeHttpDownloader(s_loopbackTestOptions);
        var ex = await Assert.ThrowsAsync<VellumOperationalException>(
            () => downloader.GetStringAsync(server.Url("/0"), maxBytes: 1024, cancellationToken: ct));

        Assert.Contains("redirect", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DownloadToFileAsync_RejectsContentLengthOverMaxBytes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var destPath = temp.SubPath("oversized.pdf");

        var body = new byte[2048];
        await using var server = new LoopbackHttpServer(_ => LoopbackHttpServer.OkPdf(body));
        using var downloader = new SafeHttpDownloader(s_loopbackTestOptions);

        var ex = await Assert.ThrowsAsync<VellumOperationalException>(
            () => downloader.DownloadToFileAsync(server.Url("/big.pdf"), destPath, maxBytes: 512, cancellationToken: ct));

        Assert.Contains("exceeds", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(destPath));
    }

    [Fact]
    public async Task DownloadToFileAsync_RejectsStreamingOverflowWithoutContentLength()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var destPath = temp.SubPath("stream-overflow.pdf");

        var body = new byte[4096];
        await using var server = new LoopbackHttpServer(_ =>
            new LoopbackResponse(200, "OK", body, OmitContentLength: true));

        using var downloader = new SafeHttpDownloader(s_loopbackTestOptions);

        var ex = await Assert.ThrowsAsync<VellumOperationalException>(
            () => downloader.DownloadToFileAsync(server.Url("/stream.pdf"), destPath, maxBytes: 1024, cancellationToken: ct));

        Assert.Contains("exceeded", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(destPath));
    }

    [Fact]
    public async Task DownloadToFileAsync_FailsWhenDiskSpaceInsufficient()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var destPath = temp.SubPath("no-space.pdf");

        var body = new byte[2048];
        await using var server = new LoopbackHttpServer(_ => LoopbackHttpServer.OkPdf(body));
        using var downloader = new SafeHttpDownloader(
            s_loopbackTestOptions,
            availableDiskSpaceProvider: _ => 512);

        var ex = await Assert.ThrowsAsync<VellumOperationalException>(
            () => downloader.DownloadToFileAsync(server.Url("/paper.pdf"), destPath, maxBytes: 4096, cancellationToken: ct));

        Assert.Contains("disk space", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(destPath));
    }

    [Fact]
    public async Task DownloadToFileAsync_DetectsTruncatedTransferAsIntegrityError()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var destPath = temp.SubPath("truncated.pdf");

        var partialBody = Encoding.ASCII.GetBytes("%PDF-1.7\nshort");
        await using var server = new LoopbackHttpServer(_ =>
            new LoopbackResponse(
                200,
                "OK",
                partialBody,
                DeclaredContentLengthOverride: 2048));

        using var downloader = new SafeHttpDownloader(s_loopbackTestOptions);

        var ex = await Assert.ThrowsAsync<VellumIntegrityException>(
            () => downloader.DownloadToFileAsync(server.Url("/truncated.pdf"), destPath, maxBytes: 4096, cancellationToken: ct));

        Assert.Equal(CliExitCodes.IntegrityError, ex.ExitCode);
        Assert.False(File.Exists(destPath));
    }

    [Fact]
    public async Task GetStringAsync_TimeoutThrowsOperationalException()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var server = new LoopbackHttpServer(_ =>
            new LoopbackResponse(
                200,
                "OK",
                Encoding.UTF8.GetBytes("{}"),
                Delay: TimeSpan.FromSeconds(5)));

        using var downloader = new SafeHttpDownloader(
            s_loopbackTestOptions,
            defaultTimeout: TimeSpan.FromMilliseconds(150));

        var ex = await Assert.ThrowsAsync<VellumOperationalException>(
            () => downloader.GetStringAsync(server.Url("/slow"), maxBytes: 1024, cancellationToken: ct));

        Assert.Equal(CliExitCodes.OperationalError, ex.ExitCode);
        Assert.Contains("timed out", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class StubRedirectHandler : HttpMessageHandler
    {
        private readonly Uri _redirectLocation;

        public StubRedirectHandler(Uri redirectLocation)
        {
            _redirectLocation = redirectLocation;
        }

        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = _redirectLocation;
            return Task.FromResult(response);
        }
    }
}
