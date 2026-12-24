using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Vellum.Core.Abstractions;
using Vellum.Core.Configuration;

namespace Vellum.Core.Retrieval;

public sealed class SafeHttpDownloader : IHttpDownloader, IDisposable
{
    public const int DefaultMaxRedirects = 5;
    public const string DefaultUserAgent = "vellum/0.1 (+https://github.com/francofgp/vellum)";

    private const int CopyBufferSize = 81_920;

    private readonly HttpSecurityOptions _securityOptions;
    private readonly TimeSpan _defaultTimeout;
    private readonly Func<string, long?> _availableDiskSpaceProvider;
    private readonly HttpClient _httpClient;

    public SafeHttpDownloader(
        HttpSecurityOptions? securityOptions = null,
        TimeSpan? defaultTimeout = null,
        Func<string, long?>? availableDiskSpaceProvider = null)
    {
        _securityOptions = securityOptions ?? new HttpSecurityOptions();
        _defaultTimeout = defaultTimeout ?? TimeSpan.FromSeconds(VellumConfig.DefaultRetrievalTimeoutSeconds);
        if (_defaultTimeout <= TimeSpan.Zero && _defaultTimeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(defaultTimeout), "Timeout must be positive.");
        }

        _availableDiskSpaceProvider = availableDiskSpaceProvider ?? QueryAvailableDiskSpaceBytes;

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseCookies = false,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            ConnectCallback = ConnectWithSsrfGuardAsync
        };

        _httpClient = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    internal SafeHttpDownloader(
        HttpMessageHandler innerHandler,
        HttpSecurityOptions? securityOptions = null,
        TimeSpan? defaultTimeout = null,
        Func<string, long?>? availableDiskSpaceProvider = null)
    {
        ArgumentNullException.ThrowIfNull(innerHandler);

        _securityOptions = securityOptions ?? new HttpSecurityOptions();
        _defaultTimeout = defaultTimeout ?? TimeSpan.FromSeconds(VellumConfig.DefaultRetrievalTimeoutSeconds);
        _availableDiskSpaceProvider = availableDiskSpaceProvider ?? QueryAvailableDiskSpaceBytes;
        _httpClient = new HttpClient(innerHandler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public async Task<string> GetStringAsync(
        Uri uri,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        using var timeoutCts = CreateTimeoutCts(cancellationToken);
        var effectiveCt = timeoutCts.Token;

        try
        {
            var (response, finalUri) = await SendWithRedirectsAsync(
                uri,
                acceptHeader: "application/json",
                effectiveCt);

            using (response)
            {
                ValidateContentLengthHeader(response, maxBytes);

                var expectedLength = GetExpectedUncompressedLength(response);
                var capacity = expectedLength.HasValue && expectedLength.Value <= int.MaxValue
                    ? (int)Math.Min(expectedLength.Value, Math.Min(maxBytes, 65_536))
                    : 4096;

                using var memoryStream = new MemoryStream(capacity);
                await using var contentStream = await response.Content.ReadAsStreamAsync(effectiveCt);

                var totalRead = await CopyBoundedAsync(contentStream, memoryStream, maxBytes, effectiveCt);
                ValidateExpectedLength(finalUri, expectedLength, totalRead);

                var encoding = ResolveEncoding(response.Content.Headers.ContentType?.CharSet);
                return encoding.GetString(memoryStream.GetBuffer(), 0, (int)memoryStream.Length);
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new VellumOperationalException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "HTTP request to '{0}' timed out after {1:0.#} seconds.",
                    uri,
                    _defaultTimeout.TotalSeconds),
                ex);
        }
        catch (HttpIOException ex) when (ex.HttpRequestError == HttpRequestError.ResponseEnded)
        {
            throw new VellumIntegrityException(
                $"HTTP transfer from '{uri}' ended prematurely: {ex.Message}",
                ex);
        }
        catch (HttpRequestException ex)
        {
            throw UnwrapOrWrapHttpException(uri, ex);
        }
        catch (IOException ex)
        {
            throw new VellumOperationalException($"I/O error while reading response from '{uri}': {ex.Message}", ex);
        }
    }

    public async Task<HttpTransferResult> DownloadToFileAsync(
        Uri uri,
        string destinationPath,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        var fullDestinationPath = Path.GetFullPath(destinationPath);
        EnsureNotSymlinkTarget(fullDestinationPath);

        using var timeoutCts = CreateTimeoutCts(cancellationToken);
        var effectiveCt = timeoutCts.Token;

        var wroteFile = false;
        try
        {
            var (response, finalUri) = await SendWithRedirectsAsync(
                uri,
                acceptHeader: "application/pdf, application/octet-stream;q=0.9, */*;q=0.1",
                effectiveCt);

            using (response)
            {
                ValidateContentLengthHeader(response, maxBytes);

                var expectedLength = GetExpectedUncompressedLength(response);
                var requiredBytes = expectedLength.HasValue && expectedLength.Value > 0
                    ? expectedLength.Value
                    : maxBytes;

                EnsureSufficientDiskSpace(fullDestinationPath, requiredBytes);

                var parentDir = Path.GetDirectoryName(fullDestinationPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                EnsureNotSymlinkTarget(fullDestinationPath);

                long totalRead;
                await using var contentStream = await response.Content.ReadAsStreamAsync(effectiveCt);
                await using (var fileStream = new FileStream(
                    fullDestinationPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    CopyBufferSize,
                    useAsync: true))
                {
                    wroteFile = true;
                    totalRead = await CopyBoundedAsync(contentStream, fileStream, maxBytes, effectiveCt);
                    await fileStream.FlushAsync(effectiveCt);
                }

                ValidateExpectedLength(finalUri, expectedLength, totalRead);
                return new HttpTransferResult(totalRead, finalUri);
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            TryDeletePartialFile(wroteFile, fullDestinationPath);
            throw new VellumOperationalException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "HTTP transfer from '{0}' timed out after {1:0.#} seconds.",
                    uri,
                    _defaultTimeout.TotalSeconds),
                ex);
        }
        catch (OperationCanceledException)
        {
            TryDeletePartialFile(wroteFile, fullDestinationPath);
            throw;
        }
        catch (VellumException)
        {
            TryDeletePartialFile(wroteFile, fullDestinationPath);
            throw;
        }
        catch (HttpIOException ex) when (ex.HttpRequestError == HttpRequestError.ResponseEnded)
        {
            TryDeletePartialFile(wroteFile, fullDestinationPath);
            throw new VellumIntegrityException(
                $"HTTP transfer from '{uri}' ended prematurely: {ex.Message}",
                ex);
        }
        catch (HttpRequestException ex)
        {
            TryDeletePartialFile(wroteFile, fullDestinationPath);
            throw UnwrapOrWrapHttpException(uri, ex);
        }
        catch (IOException ex)
        {
            TryDeletePartialFile(wroteFile, fullDestinationPath);
            throw new VellumOperationalException($"I/O error while saving Artifact from '{uri}': {ex.Message}", ex);
        }
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }

    private async Task<(HttpResponseMessage Response, Uri FinalUri)> SendWithRedirectsAsync(
        Uri initialUri,
        string acceptHeader,
        CancellationToken cancellationToken)
    {
        var currentUri = initialUri;
        var redirectCount = 0;

        while (true)
        {
            ValidateTargetUri(currentUri);

            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
            request.Headers.TryAddWithoutValidation("Accept", acceptHeader);

            var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            if (IsRedirectStatusCode(response.StatusCode))
            {
                var location = response.Headers.Location;
                var statusCode = (int)response.StatusCode;
                response.Dispose();

                if (redirectCount >= DefaultMaxRedirects)
                {
                    throw new VellumOperationalException(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Exceeded maximum redirect limit ({0}) while requesting '{1}'.",
                            DefaultMaxRedirects,
                            initialUri));
                }

                if (location is null)
                {
                    throw new VellumOperationalException(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Redirect response (HTTP {0}) from '{1}' is missing a Location header.",
                            statusCode,
                            currentUri));
                }

                currentUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                redirectCount++;
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                var reasonPhrase = response.ReasonPhrase ?? string.Empty;
                response.Dispose();

                throw new VellumOperationalException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "HTTP {0} ({1}) while requesting '{2}'.",
                        statusCode,
                        reasonPhrase,
                        currentUri));
            }

            return (response, currentUri);
        }
    }

    private void ValidateTargetUri(Uri uri)
    {
        IpAddressSafety.ValidateUriScheme(uri, _securityOptions);

        var host = uri.DnsSafeHost.Trim('[', ']');
        if (IPAddress.TryParse(host, out var literalAddress) &&
            !IpAddressSafety.TryValidate(literalAddress, _securityOptions, out var reason))
        {
            throw new VellumOperationalException(
                $"Blocked connection to '{host}' ({literalAddress}): {reason}");
        }
    }

    private async ValueTask<Stream> ConnectWithSsrfGuardAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;
        var cleanHost = host.Trim('[', ']');

        IPAddress[] addresses;
        if (IPAddress.TryParse(cleanHost, out var literalAddress))
        {
            addresses = [literalAddress];
        }
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(cleanHost, cancellationToken);
            }
            catch (SocketException ex)
            {
                throw new VellumOperationalException(
                    $"Failed to resolve host '{cleanHost}': {ex.Message}",
                    ex);
            }
        }

        if (addresses.Length == 0)
        {
            throw new VellumOperationalException($"DNS resolution returned no IP addresses for host '{cleanHost}'.");
        }

        foreach (var address in addresses)
        {
            if (!IpAddressSafety.TryValidate(address, _securityOptions, out var reason))
            {
                throw new VellumOperationalException(
                    $"Blocked connection to '{cleanHost}' ({address}): {reason}");
            }
        }

        Exception? lastFailure = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };

            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                socket.Dispose();
                lastFailure = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new VellumOperationalException(
            string.Format(
                CultureInfo.InvariantCulture,
                "Failed to connect to '{0}:{1}': {2}",
                cleanHost,
                port,
                lastFailure?.Message ?? "no address reachable"),
            lastFailure);
    }

    private CancellationTokenSource CreateTimeoutCts(CancellationToken cancellationToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_defaultTimeout != Timeout.InfiniteTimeSpan)
        {
            cts.CancelAfter(_defaultTimeout);
        }

        return cts;
    }

    private void EnsureSufficientDiskSpace(string destinationPath, long requiredBytes)
    {
        var availableBytes = _availableDiskSpaceProvider(destinationPath);
        if (availableBytes.HasValue && availableBytes.Value < requiredBytes)
        {
            throw new VellumOperationalException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Insufficient free disk space on destination volume for '{0}': requires at least {1} bytes, only {2} bytes available.",
                    destinationPath,
                    requiredBytes,
                    availableBytes.Value));
        }
    }

    private static void EnsureNotSymlinkTarget(string filePath)
    {
        var info = new FileInfo(filePath);
        if (info.LinkTarget is not null)
        {
            throw new VellumIntegrityException(
                $"Refusing to write to symbolic link '{filePath}'.");
        }
    }

    private static void ValidateContentLengthHeader(HttpResponseMessage response, long maxBytes)
    {
        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength.HasValue && contentLength.Value > maxBytes)
        {
            throw new VellumOperationalException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Remote response size ({0} bytes) exceeds the maximum allowed limit of {1} bytes.",
                    contentLength.Value,
                    maxBytes));
        }
    }

    private static long? GetExpectedUncompressedLength(HttpResponseMessage response)
    {
        if (response.Content.Headers.ContentEncoding.Count > 0)
        {
            return null;
        }

        return response.Content.Headers.ContentLength;
    }

    private static void ValidateExpectedLength(Uri uri, long? expectedLength, long actualBytes)
    {
        if (expectedLength.HasValue && actualBytes != expectedLength.Value)
        {
            throw new VellumIntegrityException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Truncated HTTP transfer from '{0}': expected {1} bytes, received {2} bytes.",
                    uri,
                    expectedLength.Value,
                    actualBytes));
        }
    }

    private static async Task<long> CopyBoundedAsync(
        Stream source,
        Stream destination,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            long totalRead = 0;
            while (true)
            {
                var bytesRead = await source.ReadAsync(buffer.AsMemory(0, CopyBufferSize), cancellationToken);
                if (bytesRead == 0)
                {
                    return totalRead;
                }

                totalRead += bytesRead;
                if (totalRead > maxBytes)
                {
                    throw new VellumOperationalException(
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Remote response exceeded the maximum allowed limit of {0} bytes.",
                            maxBytes));
                }

                await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool IsRedirectStatusCode(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static Encoding ResolveEncoding(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset))
        {
            return Encoding.UTF8;
        }

        try
        {
            return Encoding.GetEncoding(charset.Trim().Trim('"'));
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8;
        }
    }

    private static Exception UnwrapOrWrapHttpException(Uri uri, HttpRequestException ex)
    {
        var current = ex.InnerException;
        while (current is not null)
        {
            if (current is VellumException vellumEx)
            {
                return vellumEx;
            }

            current = current.InnerException;
        }

        return new VellumOperationalException($"HTTP request to '{uri}' failed: {ex.Message}", ex);
    }

    private static long? QueryAvailableDiskSpaceBytes(string filePath)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
            var anchor = FindNearestExistingAncestor(directory ?? filePath) ?? filePath;
            var root = Path.GetPathRoot(Path.GetFullPath(anchor));
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }

            var drive = new DriveInfo(root);
            return drive.AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string? FindNearestExistingAncestor(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current))
            {
                return current;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }

            current = parent;
        }

        return null;
    }

    private static void TryDeletePartialFile(bool wroteFile, string path)
    {
        if (!wroteFile)
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
