// SPDX-License-Identifier: GPL-2.0-or-later
// SimpleHPSDR fork (2026-12-21).

using System.Net;

namespace SimpleHPSDR.Server;

/// <summary>
/// Keeps web pages away from the engine's HTTP and WebSocket surface. Two
/// checks on every request, before routing:
/// <list type="number">
/// <item>The <c>Host</c> header must name this machine by address, not by a
/// DNS name somebody else controls. A page on <c>evil.example</c> whose name is
/// re-pointed at 127.0.0.1 (DNS rebinding) is same-origin as far as the browser
/// is concerned, so CORS never sees it; its <c>Host</c> header still says
/// <c>evil.example</c>.</item>
/// <item>An <c>Origin</c> header, when present, must be one the engine's CORS
/// policy accepts, or the request's own address. CORS alone only stops a page
/// reading the answer; a "simple" cross-site request (a POST with no body,
/// such as <c>/api/disconnect</c> or <c>/api/fm/burst</c>) is still carried
/// out. Here it is refused before it runs.</item>
/// </list>
/// Clients that are not browsers (the SimpleHPSDR app, scripts) send no
/// <c>Origin</c> and a literal address, and are not affected. The TCI listener
/// has its own rule (<c>TciServer.OriginAllowed</c>) and is left out.
/// </summary>
public static class EngineRequestGuard
{
    public static IApplicationBuilder UseEngineRequestGuard(
        this IApplicationBuilder app,
        bool lanMode,
        bool allowLanSameHost,
        bool allowLanHttpsSameHost,
        int? tciPort)
    {
        ArgumentNullException.ThrowIfNull(app);
        var log = app.ApplicationServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("SimpleHPSDR.Server.EngineRequestGuard");
        long lastLogTicks = 0;
        return app.Use(async (context, next) =>
        {
            if (tciPort is { } tci && context.Connection.LocalPort == tci)
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            var refusal = Refusal(context, lanMode, allowLanSameHost, allowLanHttpsSameHost);
            if (refusal is null)
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            // At most one line every 10 s: a page that keeps trying must not
            // fill the log.
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref lastLogTicks);
            if ((last == 0 || now - last >= 10_000)
                && Interlocked.CompareExchange(ref lastLogTicks, now, last) == last)
            {
                log.LogWarning(
                    "engine.requestRefused reason={Reason} method={Method} path={Path} host={Host} origin={Origin} remote={Remote}",
                    refusal,
                    context.Request.Method,
                    context.Request.Path.Value,
                    context.Request.Host.Value,
                    context.Request.Headers.Origin.ToString(),
                    context.Connection.RemoteIpAddress);
            }

            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = refusal }).ConfigureAwait(false);
        });
    }

    /// <summary>Null when the request may go on; otherwise why it may not.</summary>
    internal static string? Refusal(
        HttpContext context,
        bool lanMode,
        bool allowLanSameHost = false,
        bool allowLanHttpsSameHost = false)
    {
        var host = context.Request.Host;
        if (!host.HasValue || !HostAllowed(host.Host, lanMode))
            return "The engine only answers requests addressed to this machine.";

        var origins = context.Request.Headers.Origin;
        if (origins.Count == 0) return null;
        // A preflight changes nothing; the CORS middleware answers it, without
        // the allow headers when the origin is not accepted.
        if (HttpMethods.IsOptions(context.Request.Method)) return null;
        if (origins.Count != 1 || string.IsNullOrWhiteSpace(origins[0]))
            return "The engine does not take requests from web pages.";
        // Same-origin is safe to trust only because the Host was checked above.
        if (LocalRequestGuard.IsSameOriginOrNoOrigin(context)) return null;
        return StationEngineEndpoints.IsBrowserOriginAllowed(
            origins[0]!, allowLanSameHost, allowLanHttpsSameHost, host.Host)
            ? null
            : "The engine does not take requests from web pages.";
    }

    /// <summary>
    /// Loopback mode: <c>localhost</c> or a loopback address. LAN mode: any
    /// literal address, or a name that public DNS cannot serve (one label, or
    /// <c>.local</c>), the same names the LAN CORS rule accepts.
    /// </summary>
    internal static bool HostAllowed(string host, bool lanMode)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        var literal = host.Length > 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;
        // IPAddress.TryParse also takes "1", "0x7f.1" and the like; a browser
        // would turn those into an address before sending, so only the plain
        // forms are expected here. Four decimal parts or an IPv6 literal.
        if (IPAddress.TryParse(literal, out var address) && IsPlainLiteral(literal, address))
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            return lanMode || IPAddress.IsLoopback(address);
        }

        return lanMode && StationEngineEndpoints.IsLanApplianceHost(host);
    }

    private static bool IsPlainLiteral(string text, IPAddress address) =>
        address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? text.Contains(':')
            : text.Split('.') is { Length: 4 } parts
              && parts.All(part => part.Length is >= 1 and <= 3 && part.All(char.IsAsciiDigit));
}
