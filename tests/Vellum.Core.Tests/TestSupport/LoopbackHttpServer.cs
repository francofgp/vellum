using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Vellum.TestSupport;

public sealed record LoopbackRequest(
    string Method,
    string Target,
    IReadOnlyDictionary<string, string> Headers);

public sealed record LoopbackResponse(
    int StatusCode,
    string ReasonPhrase,
    byte[] Body,
    IReadOnlyDictionary<string, string>? Headers = null,
    bool OmitContentLength = false,
    long? DeclaredContentLengthOverride = null,
    TimeSpan Delay = default);

public sealed class LoopbackHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly Func<LoopbackRequest, LoopbackResponse> _handler;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentQueue<LoopbackRequest> _requests = new();

    public LoopbackHttpServer(Func<LoopbackRequest, LoopbackResponse> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _handler = handler;

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();

        var endpoint = (IPEndPoint)_listener.LocalEndpoint;
        BaseUri = new Uri($"http://127.0.0.1:{endpoint.Port}", UriKind.Absolute);
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public Uri BaseUri { get; }

    public IReadOnlyCollection<LoopbackRequest> Requests => _requests.ToArray();

    public Uri Url(string relativePath)
    {
        var normalized = relativePath.StartsWith('/') ? relativePath : "/" + relativePath;
        return new Uri($"{BaseUri.AbsoluteUri.TrimEnd('/')}{normalized}", UriKind.Absolute);
    }

    public static LoopbackResponse OkJson(string json) =>
        new(
            200,
            "OK",
            Encoding.UTF8.GetBytes(json),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Content-Type"] = "application/json; charset=utf-8"
            });

    public static LoopbackResponse OkPdf(byte[] pdfBytes) =>
        new(
            200,
            "OK",
            pdfBytes,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Content-Type"] = "application/pdf"
            });

    public static LoopbackResponse OkHtml(string html) =>
        new(
            200,
            "OK",
            Encoding.UTF8.GetBytes(html),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Content-Type"] = "text/html; charset=utf-8"
            });

    public static LoopbackResponse Redirect(string location, int statusCode = 302) =>
        new(
            statusCode,
            statusCode == 301 ? "Moved Permanently" : "Found",
            [],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Location"] = location
            });

    public static LoopbackResponse NotFound(string body = "Not Found") =>
        new(404, "Not Found", Encoding.UTF8.GetBytes(body));

    public async ValueTask DisposeAsync()
    {
        await _shutdownCts.CancelAsync();
        _listener.Stop();

        try
        {
            await _acceptLoop;
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _shutdownCts.Dispose();
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_shutdownCts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_shutdownCts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (InvalidOperationException) when (_shutdownCts.IsCancellationRequested)
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

                var requestLine = await reader.ReadLineAsync(_shutdownCts.Token);
                if (string.IsNullOrWhiteSpace(requestLine))
                {
                    return;
                }

                var parts = requestLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2)
                {
                    return;
                }

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (true)
                {
                    var line = await reader.ReadLineAsync(_shutdownCts.Token);
                    if (string.IsNullOrEmpty(line))
                    {
                        break;
                    }

                    var colonIndex = line.IndexOf(':');
                    if (colonIndex > 0)
                    {
                        var key = line[..colonIndex].Trim();
                        var value = line[(colonIndex + 1)..].Trim();
                        headers[key] = value;
                    }
                }

                var request = new LoopbackRequest(parts[0], parts[1], headers);
                _requests.Enqueue(request);

                var response = _handler(request);
                if (response.Delay > TimeSpan.Zero)
                {
                    await Task.Delay(response.Delay, _shutdownCts.Token);
                }

                var headerBuilder = new StringBuilder();
                headerBuilder.Append(
                    CultureInfo.InvariantCulture,
                    $"HTTP/1.1 {response.StatusCode} {response.ReasonPhrase}\r\n");
                headerBuilder.Append("Connection: close\r\n");

                if (!response.OmitContentLength)
                {
                    var declaredLength = response.DeclaredContentLengthOverride ?? response.Body.LongLength;
                    headerBuilder.Append(
                        CultureInfo.InvariantCulture,
                        $"Content-Length: {declaredLength}\r\n");
                }

                if (response.Headers is not null)
                {
                    foreach (var kvp in response.Headers)
                    {
                        headerBuilder.Append(CultureInfo.InvariantCulture, $"{kvp.Key}: {kvp.Value}\r\n");
                    }
                }

                headerBuilder.Append("\r\n");

                var headerBytes = Encoding.ASCII.GetBytes(headerBuilder.ToString());
                await stream.WriteAsync(headerBytes, _shutdownCts.Token);

                if (response.Body.Length > 0)
                {
                    await stream.WriteAsync(response.Body, _shutdownCts.Token);
                }

                await stream.FlushAsync(_shutdownCts.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
            catch (SocketException)
            {
            }
        }
    }
}
