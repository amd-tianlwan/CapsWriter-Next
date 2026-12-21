using CapsWriter.Platform.Net;

namespace CapsWriter.Tests;

public sealed class UdpEndpointTests
{
    [Theory]
    [InlineData("127.0.0.1:1", "127.0.0.1", 1)]
    [InlineData("127.255.255.255:65535", "127.255.255.255", 65535)]
    [InlineData("[::1]:6018", "::1", 6018)]
    public void LiteralEndpointsPreserveAddressAndPort(string value, string host, int port)
    {
        Assert.True(UdpBroadcaster.TryParseEndpoint(value, out var endpoint));
        Assert.Equal(host, endpoint.Address.ToString());
        Assert.Equal(port, endpoint.Port);
    }

    [Theory]
    [InlineData("")] [InlineData("127.0.0.1")] [InlineData(":6018")]
    [InlineData("127.0.0.1:0")] [InlineData("127.0.0.1:-1")]
    [InlineData("127.0.0.1:65536")] [InlineData("127.0.0.1:port")]
    public void InvalidEndpointsAreRejectedWithoutResolvingDns(string value)
        => Assert.False(UdpBroadcaster.TryParseEndpoint(value, out _));

    [Fact]
    public void InvalidBroadcastTargetsAreReportedWithoutSending()
    {
        var logs = new List<string>();
        UdpBroadcaster.Send("text", ["missing-port", "127.0.0.1:0"], logs.Add);
        Assert.Equal(2, logs.Count);
        Assert.All(logs, log => Assert.StartsWith("Invalid UDP target", log));
    }
}
