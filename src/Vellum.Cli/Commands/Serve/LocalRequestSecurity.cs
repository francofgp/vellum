using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace Vellum.Cli.Commands.Serve;

public static class LocalRequestSecurity
{
    public const long MaxPostBodyBytes = 64 * 1024;

    public const string ContentSecurityPolicy =
        "default-src 'self'; style-src 'self'; script-src 'self'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";

    public static bool IsAllowedHostHeader(string? hostHeader, int boundPort)
    {
        if (string.IsNullOrWhiteSpace(hostHeader))
        {
            return false;
        }

        var trimmed = hostHeader.Trim();
        if (trimmed.Contains('/', StringComparison.Ordinal) ||
            trimmed.Contains('@', StringComparison.Ordinal) ||
            trimmed.Contains(' ', StringComparison.Ordinal))
        {
            return false;
        }

        string hostPart;
        int? portPart = null;

        if (trimmed.StartsWith('['))
        {
            // IPv6 host literal — we bind strictly to IPv4 127.0.0.1, reject non-127.0.0.1/localhost.
            return false;
        }

        var colonIndex = trimmed.LastIndexOf(':');
        if (colonIndex >= 0)
        {
            hostPart = trimmed[..colonIndex];
            var rawPort = trimmed[(colonIndex + 1)..];
            if (!int.TryParse(rawPort, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPort) ||
                parsedPort < 1 || parsedPort > 65_535)
            {
                return false;
            }

            portPart = parsedPort;
        }
        else
        {
            hostPart = trimmed;
        }

        if (!IsLoopbackHostName(hostPart))
        {
            return false;
        }

        var effectivePort = portPart ?? 80;
        return effectivePort == boundPort;
    }

    public static bool IsAllowedSameOrigin(string? originHeader, int boundPort)
    {
        if (string.IsNullOrWhiteSpace(originHeader))
        {
            return false;
        }

        var trimmed = originHeader.Trim();
        if (string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var originUri))
        {
            return false;
        }

        if (!string.Equals(originUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(originUri.UserInfo) ||
            !string.Equals(originUri.AbsolutePath, "/", StringComparison.Ordinal) ||
            !string.IsNullOrEmpty(originUri.Query) ||
            !string.IsNullOrEmpty(originUri.Fragment))
        {
            return false;
        }

        return IsLoopbackHostName(originUri.Host) && originUri.Port == boundPort;
    }

    public static bool IsAllowedFetchSite(string? secFetchSite)
    {
        if (string.IsNullOrWhiteSpace(secFetchSite))
        {
            return true;
        }

        var trimmed = secFetchSite.Trim();
        return string.Equals(trimmed, "same-origin", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsMutatingMethod(string method) =>
        !HttpMethods.IsGet(method) &&
        !HttpMethods.IsHead(method) &&
        !HttpMethods.IsOptions(method);

    public static void ApplySecurityHeaders(IHeaderDictionary headers, bool isApiRoute)
    {
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Content-Security-Policy"] = ContentSecurityPolicy;

        if (isApiRoute)
        {
            headers["Cache-Control"] = "no-store";
        }
    }

    private static bool IsLoopbackHostName(string host) =>
        string.Equals(host, "127.0.0.1", StringComparison.Ordinal) ||
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);
}
