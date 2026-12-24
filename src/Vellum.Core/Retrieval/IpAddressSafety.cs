using System.Net;
using System.Net.Sockets;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Retrieval;

public sealed record HttpSecurityOptions(
    bool AllowLoopbackForTesting = false,
    bool AllowHttpForTesting = false);

public enum IpAddressClassification
{
    Public = 0,
    Loopback = 1,
    Private = 2,
    LinkLocal = 3,
    Unspecified = 4,
    Cgnat = 5,
    Multicast = 6,
    Broadcast = 7,
    Documentation = 8,
    Reserved = 9
}

public static class IpAddressSafety
{
    public static IpAddressClassification Classify(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (address.IsIPv4MappedToIPv6)
        {
            return ClassifyIPv4(address.MapToIPv4());
        }

        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => ClassifyIPv4(address),
            AddressFamily.InterNetworkV6 => ClassifyIPv6(address),
            _ => IpAddressClassification.Reserved
        };
    }

    public static bool IsAllowed(IPAddress address, HttpSecurityOptions? options = null)
    {
        return TryValidate(address, options, out _);
    }

    public static bool TryValidate(
        IPAddress address,
        HttpSecurityOptions? options,
        out string? rejectionReason)
    {
        ArgumentNullException.ThrowIfNull(address);

        var effectiveOptions = options ?? new HttpSecurityOptions();
        var classification = Classify(address);

        if (classification == IpAddressClassification.Public)
        {
            rejectionReason = null;
            return true;
        }

        if (classification == IpAddressClassification.Loopback && effectiveOptions.AllowLoopbackForTesting)
        {
            rejectionReason = null;
            return true;
        }

        rejectionReason = classification switch
        {
            IpAddressClassification.Loopback => "loopback IP addresses are blocked by SSRF policy",
            IpAddressClassification.Private => "private network IP addresses are blocked by SSRF policy",
            IpAddressClassification.LinkLocal => "link-local IP addresses are blocked by SSRF policy",
            IpAddressClassification.Unspecified => "unspecified IP addresses are blocked by SSRF policy",
            IpAddressClassification.Cgnat => "CGNAT shared IP addresses are blocked by SSRF policy",
            IpAddressClassification.Multicast => "multicast IP addresses are blocked by SSRF policy",
            IpAddressClassification.Broadcast => "broadcast IP addresses are blocked by SSRF policy",
            IpAddressClassification.Documentation => "documentation IP addresses are blocked by SSRF policy",
            _ => "reserved or non-public IP addresses are blocked by SSRF policy"
        };

        return false;
    }

    public static void ValidateUriScheme(Uri uri, HttpSecurityOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(uri);

        if (!uri.IsAbsoluteUri)
        {
            throw new VellumOperationalException($"URI '{uri}' must be an absolute URI.");
        }

        var effectiveOptions = options ?? new HttpSecurityOptions();
        var isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isAllowedHttp = effectiveOptions.AllowHttpForTesting &&
            string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);

        if (!isHttps && !isAllowedHttp)
        {
            throw new VellumOperationalException(
                $"Blocked URI '{uri}': only HTTPS scheme is permitted (got '{uri.Scheme}').");
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new VellumOperationalException($"URI '{uri}' must include a target host.");
        }
    }

    private static IpAddressClassification ClassifyIPv4(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out var written) || written != 4)
        {
            return IpAddressClassification.Reserved;
        }

        return ClassifyIPv4Bytes(bytes);
    }

    private static IpAddressClassification ClassifyIPv4Bytes(ReadOnlySpan<byte> b)
    {
        // 0.0.0.0/8 - "This network" / Unspecified (RFC 1122)
        if (b[0] == 0)
        {
            return IpAddressClassification.Unspecified;
        }

        // 10.0.0.0/8 - Private-Use (RFC 1918)
        if (b[0] == 10)
        {
            return IpAddressClassification.Private;
        }

        // 100.64.0.0/10 - Shared Address Space / CGNAT (RFC 6598)
        if (b[0] == 100 && (b[1] & 0xC0) == 64)
        {
            return IpAddressClassification.Cgnat;
        }

        // 127.0.0.0/8 - Loopback (RFC 1122)
        if (b[0] == 127)
        {
            return IpAddressClassification.Loopback;
        }

        // 169.254.0.0/16 - Link-Local (RFC 3927)
        if (b[0] == 169 && b[1] == 254)
        {
            return IpAddressClassification.LinkLocal;
        }

        // 172.16.0.0/12 - Private-Use (RFC 1918)
        if (b[0] == 172 && (b[1] & 0xF0) == 16)
        {
            return IpAddressClassification.Private;
        }

        // 192.0.0.0/24 - IETF Protocol Assignments (RFC 6890)
        if (b[0] == 192 && b[1] == 0 && b[2] == 0)
        {
            return IpAddressClassification.Reserved;
        }

        // 192.0.2.0/24 - TEST-NET-1 Documentation (RFC 5737)
        if (b[0] == 192 && b[1] == 0 && b[2] == 2)
        {
            return IpAddressClassification.Documentation;
        }

        // 192.88.99.0/24 - 6to4 Relay Anycast deprecated (RFC 7526)
        if (b[0] == 192 && b[1] == 88 && b[2] == 99)
        {
            return IpAddressClassification.Reserved;
        }

        // 192.168.0.0/16 - Private-Use (RFC 1918)
        if (b[0] == 192 && b[1] == 168)
        {
            return IpAddressClassification.Private;
        }

        // 198.18.0.0/15 - Benchmarking (RFC 2544)
        if (b[0] == 198 && (b[1] == 18 || b[1] == 19))
        {
            return IpAddressClassification.Reserved;
        }

        // 198.51.100.0/24 - TEST-NET-2 Documentation (RFC 5737)
        if (b[0] == 198 && b[1] == 51 && b[2] == 100)
        {
            return IpAddressClassification.Documentation;
        }

        // 203.0.113.0/24 - TEST-NET-3 Documentation (RFC 5737)
        if (b[0] == 203 && b[1] == 0 && b[2] == 113)
        {
            return IpAddressClassification.Documentation;
        }

        // 224.0.0.0/4 - Multicast (RFC 5771)
        if ((b[0] & 0xF0) == 224)
        {
            return IpAddressClassification.Multicast;
        }

        // 255.255.255.255/32 - Limited Broadcast (RFC 919)
        if (b[0] == 255 && b[1] == 255 && b[2] == 255 && b[3] == 255)
        {
            return IpAddressClassification.Broadcast;
        }

        // 240.0.0.0/4 - Reserved for future use (RFC 1112)
        if ((b[0] & 0xF0) == 240)
        {
            return IpAddressClassification.Reserved;
        }

        return IpAddressClassification.Public;
    }

    private static IpAddressClassification ClassifyIPv6(IPAddress address)
    {
        Span<byte> b = stackalloc byte[16];
        if (!address.TryWriteBytes(b, out var written) || written != 16)
        {
            return IpAddressClassification.Reserved;
        }

        // :: - Unspecified
        if (IsAllZero(b))
        {
            return IpAddressClassification.Unspecified;
        }

        // ::1 - Loopback
        if (IsAllZero(b[..15]) && b[15] == 1)
        {
            return IpAddressClassification.Loopback;
        }

        // ::w.x.y.z - Deprecated IPv4-compatible IPv6
        if (IsAllZero(b[..12]))
        {
            return IpAddressClassification.Reserved;
        }

        // ff00::/8 - Multicast (RFC 4291)
        if (b[0] == 0xFF)
        {
            return IpAddressClassification.Multicast;
        }

        // fc00::/7 - Unique Local Addresses (RFC 4193)
        if ((b[0] & 0xFE) == 0xFC)
        {
            return IpAddressClassification.Private;
        }

        // fe80::/10 - Link-Local Unicast (RFC 4291)
        if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80)
        {
            return IpAddressClassification.LinkLocal;
        }

        // fec0::/10 - Deprecated Site-Local (RFC 3879)
        if (b[0] == 0xFE && (b[1] & 0xC0) == 0xC0)
        {
            return IpAddressClassification.Private;
        }

        // 64:ff9b::/96 (NAT64 well-known, RFC 6052) and 64:ff9b:1::/48 (NAT64 local-use, RFC 8215)
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B)
        {
            if (IsAllZero(b[4..12]))
            {
                var embedded = ClassifyIPv4Bytes(b[12..16]);
                return embedded == IpAddressClassification.Public
                    ? IpAddressClassification.Public
                    : embedded == IpAddressClassification.Loopback
                        ? IpAddressClassification.Reserved
                        : embedded;
            }

            if (b[4] == 0x00 && b[5] == 0x01)
            {
                return IpAddressClassification.Private;
            }

            return IpAddressClassification.Reserved;
        }

        // 100::/64 - Discard-Only (RFC 6666)
        if (b[0] == 0x01 && b[1] == 0x00 && IsAllZero(b[2..8]))
        {
            return IpAddressClassification.Reserved;
        }

        // 2001::/16 sub-ranges
        if (b[0] == 0x20 && b[1] == 0x01)
        {
            // 2001::/32 - Teredo (RFC 4380)
            if (b[2] == 0x00 && b[3] == 0x00)
            {
                return IpAddressClassification.Reserved;
            }

            // 2001:2::/48 - Benchmarking (RFC 5180)
            if (b[2] == 0x00 && b[3] == 0x02 && b[4] == 0x00 && b[5] == 0x00)
            {
                return IpAddressClassification.Reserved;
            }

            // 2001:10::/28 and 2001:20::/28 - ORCHID / ORCHIDv2
            if (b[2] == 0x00 && (b[3] & 0xF0) is 0x10 or 0x20)
            {
                return IpAddressClassification.Reserved;
            }

            // 2001:db8::/32 - Documentation (RFC 3849)
            if (b[2] == 0x0D && b[3] == 0xB8)
            {
                return IpAddressClassification.Documentation;
            }
        }

        // 2002::/16 - 6to4 deprecated (RFC 7526)
        if (b[0] == 0x20 && b[1] == 0x02)
        {
            return IpAddressClassification.Reserved;
        }

        // 3fff::/20 - Documentation (RFC 9637)
        if (b[0] == 0x3F && b[1] == 0xFF && (b[2] & 0xF0) == 0x00)
        {
            return IpAddressClassification.Documentation;
        }

        // Global Unicast Address Space (2000::/3)
        if ((b[0] & 0xE0) == 0x20)
        {
            return IpAddressClassification.Public;
        }

        return IpAddressClassification.Reserved;
    }

    private static bool IsAllZero(ReadOnlySpan<byte> bytes)
    {
        foreach (var value in bytes)
        {
            if (value != 0)
            {
                return false;
            }
        }

        return true;
    }
}
