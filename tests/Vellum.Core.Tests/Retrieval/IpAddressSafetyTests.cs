using System.Net;
using Vellum.Core.Abstractions;
using Vellum.Core.Retrieval;

namespace Vellum.Core.Tests.Retrieval;

public sealed class IpAddressSafetyTests
{
    [Theory]
    [InlineData("127.0.0.1", IpAddressClassification.Loopback)]
    [InlineData("127.0.0.0", IpAddressClassification.Loopback)]
    [InlineData("127.255.255.254", IpAddressClassification.Loopback)]
    [InlineData("10.0.0.1", IpAddressClassification.Private)]
    [InlineData("10.255.255.254", IpAddressClassification.Private)]
    [InlineData("172.16.0.1", IpAddressClassification.Private)]
    [InlineData("172.31.255.254", IpAddressClassification.Private)]
    [InlineData("192.168.0.1", IpAddressClassification.Private)]
    [InlineData("192.168.255.254", IpAddressClassification.Private)]
    [InlineData("169.254.0.1", IpAddressClassification.LinkLocal)]
    [InlineData("169.254.169.254", IpAddressClassification.LinkLocal)]
    [InlineData("0.0.0.0", IpAddressClassification.Unspecified)]
    [InlineData("0.10.20.30", IpAddressClassification.Unspecified)]
    [InlineData("100.64.0.1", IpAddressClassification.Cgnat)]
    [InlineData("100.127.255.254", IpAddressClassification.Cgnat)]
    [InlineData("224.0.0.1", IpAddressClassification.Multicast)]
    [InlineData("239.255.255.255", IpAddressClassification.Multicast)]
    [InlineData("255.255.255.255", IpAddressClassification.Broadcast)]
    [InlineData("240.0.0.1", IpAddressClassification.Reserved)]
    [InlineData("192.0.0.1", IpAddressClassification.Reserved)]
    [InlineData("192.88.99.1", IpAddressClassification.Reserved)]
    [InlineData("198.18.0.1", IpAddressClassification.Reserved)]
    [InlineData("198.19.255.254", IpAddressClassification.Reserved)]
    [InlineData("192.0.2.1", IpAddressClassification.Documentation)]
    [InlineData("198.51.100.1", IpAddressClassification.Documentation)]
    [InlineData("203.0.113.1", IpAddressClassification.Documentation)]
    public void Classify_BlockedIPv4Ranges_ReturnsExpectedClassification(
        string ipText,
        IpAddressClassification expected)
    {
        var ip = IPAddress.Parse(ipText);

        Assert.Equal(expected, IpAddressSafety.Classify(ip));
        Assert.False(IpAddressSafety.IsAllowed(ip));
    }

    [Theory]
    [InlineData("::1", IpAddressClassification.Loopback)]
    [InlineData("::", IpAddressClassification.Unspecified)]
    [InlineData("fc00::1", IpAddressClassification.Private)]
    [InlineData("fd12:3456:789a::1", IpAddressClassification.Private)]
    [InlineData("fe80::1", IpAddressClassification.LinkLocal)]
    [InlineData("febf::abcd", IpAddressClassification.LinkLocal)]
    [InlineData("fec0::1", IpAddressClassification.Private)]
    [InlineData("ff00::1", IpAddressClassification.Multicast)]
    [InlineData("ff02::1", IpAddressClassification.Multicast)]
    [InlineData("2001:db8::1", IpAddressClassification.Documentation)]
    [InlineData("3fff::1", IpAddressClassification.Documentation)]
    [InlineData("2001::1", IpAddressClassification.Reserved)]
    [InlineData("2002:7f00:1::1", IpAddressClassification.Reserved)]
    [InlineData("100::1", IpAddressClassification.Reserved)]
    [InlineData("::ffff:127.0.0.1", IpAddressClassification.Loopback)]
    [InlineData("::ffff:10.0.0.1", IpAddressClassification.Private)]
    [InlineData("::ffff:172.16.0.1", IpAddressClassification.Private)]
    [InlineData("::ffff:192.168.1.1", IpAddressClassification.Private)]
    [InlineData("::ffff:169.254.169.254", IpAddressClassification.LinkLocal)]
    [InlineData("::ffff:100.64.0.1", IpAddressClassification.Cgnat)]
    [InlineData("::ffff:0.0.0.0", IpAddressClassification.Unspecified)]
    [InlineData("::ffff:224.0.0.1", IpAddressClassification.Multicast)]
    [InlineData("64:ff9b::127.0.0.1", IpAddressClassification.Reserved)]
    [InlineData("64:ff9b::10.0.0.1", IpAddressClassification.Private)]
    [InlineData("64:ff9b::169.254.169.254", IpAddressClassification.LinkLocal)]
    public void Classify_BlockedIPv6AndMappedRanges_ReturnsExpectedClassification(
        string ipText,
        IpAddressClassification expected)
    {
        var ip = IPAddress.Parse(ipText);

        Assert.Equal(expected, IpAddressSafety.Classify(ip));
        Assert.False(IpAddressSafety.IsAllowed(ip));
    }

    [Theory]
    [InlineData("1.1.1.1")]
    [InlineData("8.8.8.8")]
    [InlineData("93.184.216.34")]
    [InlineData("104.18.32.7")]
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.1")]
    [InlineData("100.63.255.255")]
    [InlineData("100.128.0.1")]
    [InlineData("::ffff:93.184.216.34")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("2606:2800:220:1:248:1893:25c8:1946")]
    public void Classify_PublicIpAddresses_AreAllowed(string ipText)
    {
        var ip = IPAddress.Parse(ipText);

        Assert.Equal(IpAddressClassification.Public, IpAddressSafety.Classify(ip));
        Assert.True(IpAddressSafety.IsAllowed(ip));
        Assert.True(IpAddressSafety.TryValidate(ip, new HttpSecurityOptions(), out var reason));
        Assert.Null(reason);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public void IsAllowed_Loopback_OnlyAllowedWhenOptedInForTesting(string ipText)
    {
        var ip = IPAddress.Parse(ipText);

        Assert.False(IpAddressSafety.IsAllowed(ip, new HttpSecurityOptions(AllowLoopbackForTesting: false)));
        Assert.True(IpAddressSafety.IsAllowed(ip, new HttpSecurityOptions(AllowLoopbackForTesting: true)));
    }

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("fc00::1")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:10.0.0.1")]
    public void IsAllowed_NonLoopbackPrivateRanges_RemainBlockedEvenWhenLoopbackTestingEnabled(string ipText)
    {
        var ip = IPAddress.Parse(ipText);
        var testOptions = new HttpSecurityOptions(AllowLoopbackForTesting: true, AllowHttpForTesting: true);

        Assert.False(IpAddressSafety.IsAllowed(ip, testOptions));
    }

    [Fact]
    public void ValidateUriScheme_EnforcesHttpsUnlessHttpTestingEnabled()
    {
        var httpsUri = new Uri("https://api.openalex.org/works/1");
        var httpUri = new Uri("http://api.openalex.org/works/1");
        var fileUri = new Uri("file:///etc/passwd");
        var ftpUri = new Uri("ftp://example.org/file.pdf");

        IpAddressSafety.ValidateUriScheme(httpsUri, new HttpSecurityOptions());

        Assert.Throws<VellumOperationalException>(() =>
            IpAddressSafety.ValidateUriScheme(httpUri, new HttpSecurityOptions(AllowHttpForTesting: false)));

        IpAddressSafety.ValidateUriScheme(httpUri, new HttpSecurityOptions(AllowHttpForTesting: true));

        Assert.Throws<VellumOperationalException>(() =>
            IpAddressSafety.ValidateUriScheme(fileUri, new HttpSecurityOptions(AllowHttpForTesting: true)));

        Assert.Throws<VellumOperationalException>(() =>
            IpAddressSafety.ValidateUriScheme(ftpUri, new HttpSecurityOptions(AllowHttpForTesting: true)));
    }
}
