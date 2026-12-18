// SPDX-License-Identifier: GPL-2.0-or-later

using SimpleHPSDR.Contracts;

namespace SimpleHPSDR.Server;

/// <summary>
/// Hosting-only zoom request. <see cref="CenterHz"/> is optional so existing
/// callers that send only <c>{ "level": n }</c> retain identical behavior.
/// </summary>
public sealed record SpectralZoomSetRequest(int Level, long? CenterHz = null);

/// <summary>Sides: each receiver's side of the pan by index (+1 with RX1, -1
/// opposite, 0 centred); absent leaves the sides as they are (RX1 against RX2
/// until an app says otherwise).</summary>
public sealed record RxPanSetRequest(double Pan, int[]? Sides = null);

/// <summary>Maps engine-owned receiver configuration and tuning routes.</summary>
public static class ReceiverControlEndpoints
{
    public static IEndpointRouteBuilder MapReceiverConfigurationEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        var log = endpoints.ServiceProvider.GetRequiredService<ILogger<object>>();

        // Receive pan for stereo outputs: -1 = RX1's side left and the opposite
        // side right, 0 = all centred, +1 the other way round.
        endpoints.MapPut("/api/rx/pan", (RxPanSetRequest body, DspPipelineService pipe) =>
            Results.Ok(new { pan = pipe.SetRxPan(body.Pan, body.Sides), sides = pipe.RxPanSides }));
        endpoints.MapGet("/api/rx/pan", (DspPipelineService pipe) =>
            Results.Ok(new { pan = pipe.RxPan, sides = pipe.RxPanSides }));

        // Configure any receiver by index for full multi-DDC (RX1=0, RX2=1, RX3+=2..).
        endpoints.MapPost("/api/receivers/{index:int}", (
            int index,
            ReceiverSetRequest req,
            RadioService radio) =>
        {
            if (index < 0 || index >= WireContract.MaxReceivers)
                return Results.BadRequest(new
                {
                    error = $"receiver index out of range (0..{WireContract.MaxReceivers - 1})",
                });

            if (req.Agc is { } agc && (!Enum.IsDefined(agc.Mode) || (agc.FixedGainDb is double fixedGain && !double.IsFinite(fixedGain))))
                return Results.BadRequest(new { error = "invalid AGC configuration" });
            if (req.AgcTopDb is double top && !double.IsFinite(top))
                return Results.BadRequest(new { error = "AGC gain must be finite" });
            if (req.Nr is { } nr && (!Enum.IsDefined(nr.NbMode) || !double.IsFinite(nr.NbThreshold)))
                return Results.BadRequest(new { error = "invalid noise configuration" });
            if (req.SourceReceiver is int source && (index is not (2 or 3) || source is not (0 or 1)))
                return Results.BadRequest(new { error = "only receivers 2 and 3 can share receiver 0's or 1's stream" });

            log.LogInformation(
                "api.receivers index={Index} enabled={Enabled} vfoHz={VfoHz} adc={Adc} mode={Mode}",
                index,
                req.Enabled,
                req.VfoHz,
                req.AdcSource,
                req.Mode);
            return Results.Ok(radio.SetReceiver(
                index,
                enabled: req.Enabled,
                vfoHz: req.VfoHz,
                adcSource: req.AdcSource,
                mode: req.Mode,
                filterLowHz: req.FilterLowHz,
                filterHighHz: req.FilterHighHz,
                afGainDb: req.AfGainDb,
                filterPresetName: req.FilterPresetName,
                zoomLevel: req.ZoomLevel,
                nrMode: req.NrMode,
                agc: req.Agc, agcTopDb: req.AgcTopDb, autoAgcEnabled: req.AutoAgcEnabled,
                nr: req.Nr,
                sourceReceiver: req.SourceReceiver));
        });

        endpoints.MapPost("/api/receivers/{index:int}/mute", (
            int index,
            MuteSetRequest req,
            RadioService radio) =>
        {
            if (index < 0 || index >= WireContract.MaxReceivers)
                return Results.BadRequest(new
                {
                    error = $"receiver index out of range (0..{WireContract.MaxReceivers - 1})",
                });

            log.LogInformation(
                "api.receivers.mute index={Index} muted={Muted}",
                index,
                req.Muted);

            return Results.Ok(radio.SetReceiverMuted(index, req.Muted));
        });

        return endpoints;
    }

    public static IEndpointRouteBuilder MapReceiverLoEndpoint(
        this IEndpointRouteBuilder endpoints)
    {
        var log = endpoints.ServiceProvider.GetRequiredService<ILogger<object>>();

        endpoints.MapPost("/api/receivers/{index:int}/lo", (
            int index,
            RadioLoSetRequest req,
            RadioService radio,
            DspPipelineService pipeline) =>
        {
            if (index < 0 || index >= WireContract.MaxReceivers)
                return Results.BadRequest(new
                {
                    error = $"receiver index out of range (0..{WireContract.MaxReceivers - 1})",
                });
            bool validFrequency = radio.IsExternalFrequencyAvailable(req.Hz, allowZero: true);
            if (!validFrequency)
            {
                log.LogInformation(
                    "api.receivers.lo rejected index={Index} hz={Hz}",
                    index,
                    req.Hz);
                return Results.BadRequest(new { error = "hz is outside the receiver's available range" });
            }

            log.LogInformation("api.receivers.lo index={Index} hz={Hz}", index, req.Hz);
            if (index <= 0)
                return Results.Ok(radio.SetRadioLo(req.Hz));

            pipeline.RequestSecondaryLo(index, req.Hz);
            return Results.Ok(radio.Snapshot());
        });

        return endpoints;
    }

    public static IEndpointRouteBuilder MapModeEndpoint(
        this IEndpointRouteBuilder endpoints)
    {
        var log = endpoints.ServiceProvider.GetRequiredService<ILogger<object>>();

        endpoints.MapPost("/api/mode", (
            ModeSetRequest req,
            RadioService radio,
            IAudioModemPort modem) =>
        {
            if (req.Receiver is not (0 or 1))
                return Results.BadRequest(new { error = $"unknown receiver {req.Receiver}" });
            if (req.Mode == RxMode.FreeDv && !modem.Available)
                return Results.Conflict(new
                {
                    error = "FreeDV plugin is not installed or active.",
                });

            var receiver = req.Receiver == 1 ? TxVfo.B : TxVfo.A;
            log.LogInformation(
                "api.mode mode={Mode} receiver={Receiver}",
                req.Mode,
                receiver);
            return Results.Ok(radio.SetMode(req.Mode, receiver));
        });

        return endpoints;
    }

    public static IEndpointRouteBuilder MapSpectralZoomEndpoint(
        this IEndpointRouteBuilder endpoints)
    {
        var log = endpoints.ServiceProvider.GetRequiredService<ILogger<object>>();

        endpoints.MapPost("/api/rx/zoom", (
            SpectralZoomSetRequest req,
            RadioService radio,
            DspPipelineService pipeline) =>
        {
            log.LogInformation(
                "api.rx.zoom level={Level} centerHz={CenterHz}",
                req.Level,
                req.CenterHz);
            int maxZoom = radio.CurrentMaxDisplayZoomLevel;
            if (req.Level < RadioService.MinDisplayZoomLevel
                || req.Level > maxZoom)
            {
                return Results.BadRequest(new
                {
                    error =
                        $"zoom level must be in [{RadioService.MinDisplayZoomLevel},{maxZoom}]; got {req.Level}",
                });
            }

            if (req.CenterHz is { } centre && (centre < 0 || centre > radio.TuningMaximumHz))
            {
                return Results.BadRequest(new
                {
                    error = $"zoom center must be in [0,{radio.TuningMaximumHz}] Hz; got {req.CenterHz}",
                });
            }

            return Results.Ok(pipeline.ApplyWidebandZoomRequest(req.Level, req.CenterHz));
        });

        return endpoints;
    }
}
