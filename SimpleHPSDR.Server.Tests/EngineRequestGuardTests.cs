// SPDX-License-Identifier: GPL-2.0-or-later
using System.Net;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace SimpleHPSDR.Server.Tests;

/// <summary>Which requests the engine's HTTP surface lets in: this machine's
/// own programs, never a web page that isn't the engine's own.</summary>
public class EngineRequestGuardTests
{
    private static bool Allowed(string host, string? origin = null, string method = "POST", bool lan = false,
        bool lanHttps = false, string scheme = "http")
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        ctx.Request.Scheme = scheme;
        ctx.Request.Method = method;
        if (host.Length > 0) ctx.Request.Host = new HostString(host);
        if (origin is not null) ctx.Request.Headers.Origin = origin;
        return EngineRequestGuard.Refusal(ctx, lan, allowLanSameHost: lan && !lanHttps, allowLanHttpsSameHost: lanHttps) is null;
    }

    [Theory]
    [InlineData("127.0.0.1:51234")]
    [InlineData("127.0.0.1")]
    [InlineData("localhost:51234")]
    [InlineData("LOCALHOST:51234")]
    [InlineData("[::1]:51234")]
    [InlineData("[::ffff:7f00:1]:51234")]
    public void OwnProgramsPass(string host) => Assert.True(Allowed(host));

    [Theory]
    [InlineData("evil.example:51234")]      // DNS rebinding
    [InlineData("localhost.evil.example:51234")]
    [InlineData("127.0.0.1.nip.io:51234")]
    [InlineData("192.168.16.1:51234")]      // loopback mode: not this listener's address
    [InlineData("shack.local:51234")]
    [InlineData("shack:51234")]
    [InlineData("2130706433:51234")]        // 127.0.0.1 as one number
    [InlineData("0x7f.0.0.1:51234")]
    [InlineData("127.1:51234")]
    [InlineData("0.0.0.0:51234")]
    [InlineData("")]
    public void ForeignHostIsRefusedInLoopbackMode(string host) => Assert.False(Allowed(host));

    [Fact]
    public void ReboundNameIsRefusedEvenForGetAndSameOrigin()
    {
        Assert.False(Allowed("evil.example:51234", method: "GET"));
        Assert.False(Allowed("evil.example:51234", "http://evil.example:51234"));
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("http://example.com")]
    [InlineData("https://127.0.0.1:51234")]
    [InlineData("null")]
    [InlineData("file://")]
    [InlineData("")]
    public void ForeignPageIsRefused(string origin)
    {
        Assert.False(Allowed("127.0.0.1:51234", origin));
        Assert.False(Allowed("127.0.0.1:51234", origin, method: "GET"));
        Assert.False(Allowed("127.0.0.1:51234", origin, method: "DELETE"));
    }

    [Fact]
    public void TwoOriginsAreRefused()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Scheme = "http";
        ctx.Request.Method = "POST";
        ctx.Request.Host = new HostString("127.0.0.1:51234");
        ctx.Request.Headers.Origin = new[] { "http://127.0.0.1:51234", "https://example.com" };
        Assert.NotNull(EngineRequestGuard.Refusal(ctx, lanMode: false));
    }

    [Fact]
    public void PreflightToAForeignHostIsRefused() =>
        Assert.False(Allowed("evil.example:51234", "http://evil.example:51234", method: "OPTIONS"));

    // LAN mode is upstream's and the app never uses it: names with a dot other
    // than .local are refused there on purpose, since public DNS can serve them.
    [Theory]
    [InlineData("shack.lan:6060")]
    [InlineData("pc.fritz.box:6060")]
    public void LanModeRefusesDottedNames(string host) => Assert.False(Allowed(host, lan: true));

    [Fact]
    public void PreflightGoesOnToCors() => Assert.True(Allowed("127.0.0.1:51234", "https://example.com", method: "OPTIONS"));

    [Theory]
    [InlineData("http://127.0.0.1:51234")]  // the engine's own address
    [InlineData("http://127.0.0.1:3000")]   // what the CORS policy already accepts
    [InlineData("http://localhost")]
    [InlineData("capacitor://localhost")]
    public void OriginsTheCorsPolicyAcceptsStillPass(string origin) => Assert.True(Allowed("127.0.0.1:51234", origin));

    [Theory]
    [InlineData("192.168.16.1:6060")]
    [InlineData("8.8.4.4:6060")]
    [InlineData("[fe80::1]:6060")]
    [InlineData("shack.local:6060")]
    [InlineData("shack:6060")]
    [InlineData("127.0.0.1:6060")]
    public void LanModeTakesAddressesAndLocalNames(string host) => Assert.True(Allowed(host, lan: true));

    [Theory]
    [InlineData("evil.example:6060")]
    [InlineData("shack.local.evil.example:6060")]
    public void LanModeStillRefusesPublicNames(string host) => Assert.False(Allowed(host, lan: true));

    [Fact]
    public void LanModeOrigins()
    {
        Assert.True(Allowed("192.168.16.1:6060", "http://192.168.16.1:6060", lan: true));
        Assert.True(Allowed("192.168.16.1:6443", "https://192.168.16.1:6443", lan: true, lanHttps: true, scheme: "https"));
        Assert.False(Allowed("192.168.16.1:6060", "https://example.com", lan: true));
        Assert.False(Allowed("192.168.16.1:6060", "http://192.168.16.9:6060", lan: true));
    }

    [Fact]
    public void BrowserOriginIsSeen()
    {
        var ctx = new DefaultHttpContext();
        Assert.False(LocalRequestGuard.HasBrowserOrigin(ctx));
        ctx.Request.Headers.Origin = "http://127.0.0.1:51234";
        Assert.True(LocalRequestGuard.HasBrowserOrigin(ctx));
    }
}
