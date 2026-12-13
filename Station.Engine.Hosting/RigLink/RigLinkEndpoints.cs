// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

namespace SimpleHPSDR.Server;

/// <summary>The rig link's routes: its settings and state, for Config's Rig page.</summary>
public static class RigLinkEndpoints
{
    public static IEndpointRouteBuilder MapRigLinkEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // The settings, what the link is doing now, and this computer's serial ports.
        endpoints.MapGet("/api/rig", (RigLinkService rig) => Results.Ok(rig.Status()));

        // Change the settings: only the values given. The link restarts with them.
        endpoints.MapPost("/api/rig", (RigLinkSettingsChange change, RigLinkService rig) =>
        {
            if (change.Kind is { } kind && !string.Equals(kind, KenwoodRigLink.KindName, StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = $"kind must be \"{KenwoodRigLink.KindName}\"." });
            if (change.Baud is { } baud && !RigLinkSettings.BaudRates.Contains(baud))
                return Results.BadRequest(new { error = $"baud must be one of {string.Join(", ", RigLinkSettings.BaudRates)}." });
            if (change.CwOffsetHz is { } offset && Math.Abs(offset) > RigLinkSettings.MaxCwOffsetHz)
                return Results.BadRequest(new { error = $"cwOffsetHz must be between -{RigLinkSettings.MaxCwOffsetHz} and {RigLinkSettings.MaxCwOffsetHz}." });
            return Results.Ok(rig.Update(change));
        });

        return endpoints;
    }
}
