// SPDX-License-Identifier: GPL-2.0-or-later
using System.Net;
using Microsoft.AspNetCore.Http;
using SimpleHPSDR.Server.Tci;
using Xunit;

namespace SimpleHPSDR.Server.Tests;

/// <summary>Which TCI handshakes are let in: no web page from this computer's
/// browser or from outside, any device on a private network.</summary>
public class TciOriginTests
{
    private static bool Allowed(string remote, string host, params string[] origin)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        ctx.Request.Scheme = "http";
        ctx.Request.Host = new HostString(host);
        if (origin.Length > 0) ctx.Request.Headers.Origin = origin;
        return TciServer.OriginAllowed(ctx);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("192.168.16.4")]
    [InlineData("8.8.8.8")]
    [InlineData("100.64.1.2")]
    public void NoOriginAlwaysPasses(string remote) => Assert.True(Allowed(remote, "127.0.0.1:40001"));

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("https://127.0.0.1:40001")]
    [InlineData("null")]
    [InlineData("file://")]
    public void ThisComputersBrowserIsRefused(string origin) => Assert.False(Allowed("127.0.0.1", "127.0.0.1:40001", origin));

    [Fact]
    public void ReboundDnsNameIsRefused() => Assert.False(Allowed("127.0.0.1", "evil.example:40001", "http://evil.example:40001"));

    [Theory]
    [InlineData("127.0.0.1:40001", "http://127.0.0.1:40001")]
    [InlineData("localhost:40001", "http://localhost:40001")]
    [InlineData("[::1]:40001", "http://[::1]:40001")]
    public void OwnAddressAsOriginPassesFromLoopback(string host, string origin) => Assert.True(Allowed("127.0.0.1", host, origin));

    [Theory]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.9")]
    [InlineData("172.31.255.1")]
    [InlineData("192.168.16.4")]
    [InlineData("169.254.7.7")]
    [InlineData("100.64.1.2")]
    [InlineData("100.127.255.254")]
    [InlineData("::ffff:192.168.1.20")]
    [InlineData("fd12:3456::1")]
    [InlineData("fe80::1")]
    public void PrivateNetworkPassesWithAnyOrigin(string remote)
    {
        Assert.True(Allowed(remote, "192.168.16.1:50001", "http://192.168.16.1:50001"));
        Assert.True(Allowed(remote, "shack.local:50001", "http://shack.local:50001"));
        Assert.True(Allowed(remote, "192.168.16.1:50001", "https://remote.example"));
        Assert.True(Allowed(remote, "192.168.16.1:50001", "null"));
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("172.32.0.1")]
    [InlineData("172.15.0.1")]
    [InlineData("100.63.255.1")]
    [InlineData("100.128.0.1")]
    [InlineData("2001:db8::1")]
    public void ElsewhereAForeignOriginIsRefused(string remote) =>
        Assert.False(Allowed(remote, "203.0.113.5:50001", "https://example.com"));
}
