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
            if (change.Kind is { } kind && !RigLinkSettings.Kinds.Contains(kind.Trim(), StringComparer.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = $"kind must be one of {string.Join(", ", RigLinkSettings.Kinds.Select(k => $"\"{k}\""))}." });
            if (change.TciPort is { } tciPort && tciPort is < 1 or > 65535)
                return Results.BadRequest(new { error = "tciPort must be between 1 and 65535." });
            if (change.RigctldPort is { } rigctldPort && rigctldPort is < 1 or > 65535)
                return Results.BadRequest(new { error = "rigctldPort must be between 1 and 65535." });
            if (change.FlrigPort is { } flrigPort && flrigPort is < 1 or > 65535)
                return Results.BadRequest(new { error = "flrigPort must be between 1 and 65535." });
            if (change.HamlibModel is { } model && model < 0)
                return Results.BadRequest(new { error = "hamlibModel must be a Hamlib rig number (rigctld -l), or 0." });
            if (!RigLinkSettings.IsValidHamlibConf(change.HamlibConf))
                return Results.BadRequest(new { error = "hamlibConf must be name=value pairs separated by commas (civaddr=0x94,…), and none about DTR, RTS, DCD or PTT: the link keys the rig by command only." });
            if (change.RigctldPath is { Length: > 0 } path && !RigctldRunner.IsRigctldPath(path))
                return Results.BadRequest(new { error = $"{path.Trim()} is not a rigctld program (the file must be called rigctld, or rigctld.exe)." });
            if (change.Baud is { } baud && !RigLinkSettings.BaudRates.Contains(baud))
                return Results.BadRequest(new { error = $"baud must be one of {string.Join(", ", RigLinkSettings.BaudRates)}." });
            if (change.CwOffsetHz is { } offset && Math.Abs(offset) > RigLinkSettings.MaxCwOffsetHz)
                return Results.BadRequest(new { error = $"cwOffsetHz must be between -{RigLinkSettings.MaxCwOffsetHz} and {RigLinkSettings.MaxCwOffsetHz}." });
            if (change.KeyTimeoutSec is { } seconds && seconds is < RigLinkSettings.MinKeyTimeoutSec or > RigLinkSettings.MaxKeyTimeoutSec)
                return Results.BadRequest(new { error = $"keyTimeoutSec must be between {RigLinkSettings.MinKeyTimeoutSec} and {RigLinkSettings.MaxKeyTimeoutSec}." });
            return Results.Ok(rig.Update(change));
        });

        // The Hamlib on this computer: rigctld's path and version, and its list of rig models (cached; ?refresh=true
        // runs it again, after Hamlib was installed).
        endpoints.MapGet("/api/rig/hamlib", async (bool? refresh, RigLinkService rig, CancellationToken ct) =>
            Results.Ok(await RigctldRunner.InfoAsync(rig.Settings.RigctldPath, refresh == true, ct)));

        return endpoints;
    }
}
