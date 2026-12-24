using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Vellum.P2pSpike;

/// <summary>
/// Minimal, strictly loopback (127.0.0.1) HTTP BitTorrent tracker supporting compact peer responses.
/// Uses raw TcpListener + raw percent-decoding to avoid UTF-8 corruption of 20-byte binary info_hash parameters
/// and to work identically across Windows, macOS, and Linux under Native AOT.
/// </summary>
public sealed class LoopbackTracker : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<ushort, PeerEntry>> _swarms =
        new(StringComparer.OrdinalIgnoreCase);

    private int _announceCount;

    private LoopbackTracker(TcpListener listener, int port)
    {
        _listener = listener;
        Port = port;
        AnnounceUrl = $"http://127.0.0.1:{port}/announce";
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public int Port { get; }

    public string AnnounceUrl { get; }

    public int AnnounceCount => Volatile.Read(ref _announceCount);

    public static LoopbackTracker Start()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return new LoopbackTracker(listener, port);
    }

    public async Task WaitForPeerCountAsync(string infoHashHex, int expectedPeers, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (_swarms.TryGetValue(infoHashHex, out var peers) && peers.Count >= expectedPeers)
            {
                return;
            }

            await Task.Delay(25, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    public IReadOnlyCollection<ushort> GetPeerPorts(string infoHashHex)
    {
        if (_swarms.TryGetValue(infoHashHex, out var peers))
        {
            return [.. peers.Keys];
        }

        return [];
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await _listener.AcceptTcpClientAsync(cancellationToken);
                _ = Task.Run(() => HandleClientAsync(client, cancellationToken), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                client?.Dispose();
                break;
            }
            catch (ObjectDisposedException)
            {
                client?.Dispose();
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                client?.Dispose();
                break;
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                if (client.Client.RemoteEndPoint is not IPEndPoint remote || !IPAddress.IsLoopback(remote.Address))
                {
                    return;
                }

                using var stream = client.GetStream();
                var requestLine = await ReadRequestLineAsync(stream, cancellationToken);
                if (string.IsNullOrEmpty(requestLine))
                {
                    return;
                }

                var parts = requestLine.Split(' ');
                if (parts.Length < 2)
                {
                    await WriteResponseAsync(stream, "400 Bad Request", [], cancellationToken);
                    return;
                }

                var target = parts[1];
                if (!target.StartsWith("/announce", StringComparison.Ordinal))
                {
                    await WriteResponseAsync(stream, "404 Not Found", [], cancellationToken);
                    return;
                }

                var queryIndex = target.IndexOf('?', StringComparison.Ordinal);
                var query = queryIndex >= 0 ? target[(queryIndex + 1)..] : string.Empty;
                var parameters = ParseQueryParameters(query);

                if (!parameters.TryGetValue("info_hash", out var infoHashBytes) || infoHashBytes.Length != 20)
                {
                    var err = BuildFailureResponse("Missing or invalid 20-byte info_hash");
                    await WriteResponseAsync(stream, "200 OK", err, cancellationToken);
                    return;
                }

                var infoHashHex = Convert.ToHexString(infoHashBytes);
                var port = TryParseUShort(parameters, "port", out var parsedPort) ? parsedPort : (ushort)0;
                var left = TryParseLong(parameters, "left", out var parsedLeft) ? parsedLeft : 1L;
                var eventName = parameters.TryGetValue("event", out var eventBytes)
                    ? Encoding.ASCII.GetString(eventBytes)
                    : string.Empty;

                var swarm = _swarms.GetOrAdd(infoHashHex, static _ => new ConcurrentDictionary<ushort, PeerEntry>());

                if (string.Equals(eventName, "stopped", StringComparison.OrdinalIgnoreCase))
                {
                    if (port > 0)
                    {
                        swarm.TryRemove(port, out _);
                    }
                }
                else if (port > 0)
                {
                    var isSeeder = left == 0 || string.Equals(eventName, "completed", StringComparison.OrdinalIgnoreCase);
                    swarm[port] = new PeerEntry(port, isSeeder);
                }

                Interlocked.Increment(ref _announceCount);

                var peersSnapshot = swarm.Values.ToArray();
                var complete = peersSnapshot.Count(static p => p.IsSeeder);
                var incomplete = peersSnapshot.Length - complete;

                var peersToReturn = peersSnapshot
                    .Where(p => p.Port != port)
                    .Select(static p => p.Port)
                    .ToArray();

                var body = BuildAnnounceResponse(complete, incomplete, peersToReturn);
                await WriteResponseAsync(stream, "200 OK", body, cancellationToken);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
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

    private static async Task<string?> ReadRequestLineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        var total = 0;

        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (ContainsHeaderTerminator(buffer.AsSpan(0, total)))
            {
                break;
            }
        }

        if (total == 0)
        {
            return null;
        }

        var lineEnd = buffer.AsSpan(0, total).IndexOf("\r\n"u8);
        if (lineEnd <= 0)
        {
            return null;
        }

        return Encoding.ASCII.GetString(buffer, 0, lineEnd);
    }

    private static bool ContainsHeaderTerminator(ReadOnlySpan<byte> data)
    {
        return data.IndexOf("\r\n\r\n"u8) >= 0;
    }

    private static Dictionary<string, byte[]> ParseQueryParameters(string query)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query))
        {
            return result;
        }

        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eqIndex = pair.IndexOf('=', StringComparison.Ordinal);
            if (eqIndex <= 0)
            {
                continue;
            }

            var key = pair[..eqIndex];
            var rawValue = pair[(eqIndex + 1)..];
            result[key] = PercentDecodeRawBytes(rawValue);
        }

        return result;
    }

    private static byte[] PercentDecodeRawBytes(string value)
    {
        var output = new List<byte>(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '%' && i + 2 < value.Length
                && TryHexNibble(value[i + 1], out var hi)
                && TryHexNibble(value[i + 2], out var lo))
            {
                output.Add((byte)((hi << 4) | lo));
                i += 2;
            }
            else if (c == '+')
            {
                output.Add((byte)' ');
            }
            else
            {
                output.Add((byte)c);
            }
        }

        return [.. output];
    }

    private static bool TryHexNibble(char c, out int nibble)
    {
        if (c is >= '0' and <= '9')
        {
            nibble = c - '0';
            return true;
        }

        if (c is >= 'a' and <= 'f')
        {
            nibble = c - 'a' + 10;
            return true;
        }

        if (c is >= 'A' and <= 'F')
        {
            nibble = c - 'A' + 10;
            return true;
        }

        nibble = 0;
        return false;
    }

    private static bool TryParseUShort(Dictionary<string, byte[]> parameters, string key, out ushort value)
    {
        if (parameters.TryGetValue(key, out var bytes))
        {
            var text = Encoding.ASCII.GetString(bytes);
            return ushort.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        value = 0;
        return false;
    }

    private static bool TryParseLong(Dictionary<string, byte[]> parameters, string key, out long value)
    {
        if (parameters.TryGetValue(key, out var bytes))
        {
            var text = Encoding.ASCII.GetString(bytes);
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        value = 0;
        return false;
    }

    private static byte[] BuildAnnounceResponse(int complete, int incomplete, ushort[] peerPorts)
    {
        var compactPeers = new byte[peerPorts.Length * 6];
        for (var i = 0; i < peerPorts.Length; i++)
        {
            var offset = i * 6;
            compactPeers[offset] = 127;
            compactPeers[offset + 1] = 0;
            compactPeers[offset + 2] = 0;
            compactPeers[offset + 3] = 1;
            compactPeers[offset + 4] = (byte)(peerPorts[i] >> 8);
            compactPeers[offset + 5] = (byte)(peerPorts[i] & 0xFF);
        }

        // Dictionary keys strictly sorted in lexicographical ASCII order:
        // complete, incomplete, interval, min interval, peers
        var prefix = string.Create(
            CultureInfo.InvariantCulture,
            $"d8:completei{complete}e10:incompletei{incomplete}e8:intervali5e12:min intervali1e5:peers{compactPeers.Length}:");
        var prefixBytes = Encoding.ASCII.GetBytes(prefix);

        var body = new byte[prefixBytes.Length + compactPeers.Length + 1];
        Buffer.BlockCopy(prefixBytes, 0, body, 0, prefixBytes.Length);
        Buffer.BlockCopy(compactPeers, 0, body, prefixBytes.Length, compactPeers.Length);
        body[^1] = (byte)'e';
        return body;
    }

    private static byte[] BuildFailureResponse(string reason)
    {
        var reasonBytes = Encoding.UTF8.GetBytes(reason);
        var prefix = Encoding.ASCII.GetBytes($"d14:failure reason{reasonBytes.Length}:");
        var body = new byte[prefix.Length + reasonBytes.Length + 1];
        Buffer.BlockCopy(prefix, 0, body, 0, prefix.Length);
        Buffer.BlockCopy(reasonBytes, 0, body, prefix.Length, reasonBytes.Length);
        body[^1] = (byte)'e';
        return body;
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        string status,
        byte[] body,
        CancellationToken cancellationToken)
    {
        var headers = string.Create(
            CultureInfo.InvariantCulture,
            $"HTTP/1.1 {status}\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        var headerBytes = Encoding.ASCII.GetBytes(headers);

        await stream.WriteAsync(headerBytes, cancellationToken);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, cancellationToken);
        }

        await stream.FlushAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        try
        {
            await _acceptLoop;
        }
        catch (OperationCanceledException)
        {
        }

        _cts.Dispose();
    }

    private sealed record PeerEntry(ushort Port, bool IsSeeder);
}
