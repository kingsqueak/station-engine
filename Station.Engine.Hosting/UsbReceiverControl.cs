// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using SimpleHPSDR.IqSources;
using SimpleHPSDR.IqSources.Rtl;
using SimpleHPSDR.IqSources.SdrPlay;

namespace SimpleHPSDR.Server;

/// <summary>What GET /api/usb/receiver says: the connected USB receiver's controls and how it is doing.</summary>
public sealed record UsbReceiverStatus
{
    public bool Connected { get; init; }
    public string? Family { get; init; }
    public string? Model { get; init; }
    public string? Serial { get; init; }

    public IReadOnlyList<string> Antennas { get; init; } = [];
    public string? Antenna { get; init; }

    /// <summary>LNA: an attenuation step, 0 the most gain. Under <see cref="AutoGain"/> the step is the receiver's
    /// choice and <see cref="GainStep"/> the most gain it may use.</summary>
    public bool AutoGain { get; init; }
    public int GainStep { get; init; }
    public int ActiveGainStep { get; init; }
    /// <summary>The highest step at the present frequency.</summary>
    public int MaxGainStep { get; init; }
    /// <summary>The highest step this model has on any band.</summary>
    public int MostGainSteps { get; init; }

    /// <summary>The receiver has an IF gain the operator can set (SDRplay).</summary>
    public bool HasIfGain { get; init; }
    public bool IfAuto { get; init; }
    public int IfGainReductionDb { get; init; }
    public int MinIfGainReductionDb { get; init; }
    public int MaxIfGainReductionDb { get; init; }

    /// <summary>Total gain ahead of the samples, in dB (what the S-meter takes off).</summary>
    public double GainDb { get; init; }
    public bool Overloaded { get; init; }
    /// <summary>Overloads reported since the receiver was connected.</summary>
    public long OverloadCount { get; init; }

    public bool HasBiasT { get; init; }
    /// <summary>The socket the bias T feeds.</summary>
    public string? BiasTAntenna { get; init; }
    public bool BiasT { get; init; }
    public bool HasFmNotch { get; init; }
    public bool FmNotch { get; init; }
    public double Ppm { get; init; }

    /// <summary>The receiver can run at zero IF as well as low IF (SDRplay).</summary>
    public bool HasZeroIf { get; init; }
    public bool ZeroIf { get; init; }

    /// <summary>The receiver has HDR mode, used below 2 MHz (an RSPdx or RSPdx-R2 through simplersp).</summary>
    public bool HasHdr { get; init; }
    /// <summary>HDR mode is switched on: in force below 2 MHz.</summary>
    public bool Hdr { get; init; }
    /// <summary>HDR mode is in use at the present frequency.</summary>
    public bool HdrActive { get; init; }
    /// <summary>The width chosen for HDR mode, in kHz; 0: it follows the sample rate.</summary>
    public int HdrBandwidthKhz { get; init; }
    /// <summary>The width HDR mode uses, in kHz.</summary>
    public int ActiveHdrBandwidthKhz { get; init; }
    /// <summary>The widths HDR mode has, in kHz.</summary>
    public IReadOnlyList<int> HdrBandwidthsKhz { get; init; } = [];

    /// <summary>Samples its stream has lost since it was connected.</summary>
    public long LostSamples { get; init; }

    /// <summary>What the operator knows the front-end gain control as: "LNA" on an RSP, "Gain" on an RTL-SDR.</summary>
    public string GainName { get; init; } = "LNA";
    /// <summary>The gain of each step in dB, step 0 first, when the receiver's steps are gains (RTL-SDR); empty otherwise.</summary>
    public IReadOnlyList<double> GainStepsDb { get; init; } = [];
    /// <summary>A line about the receiver's front end now ("R820T tuner", "HF by direct sampling: no gain control"), or null.</summary>
    public string? Note { get; init; }
    /// <summary>The highest frequency it tunes to: the dial's limit while it is the radio.</summary>
    public long MaxFrequencyHz { get; init; }
}

/// <summary>Puts a USB receiver's settings on its source and reads them back.</summary>
internal static class UsbReceiverControl
{
    /// <summary>Reference oscillator corrections beyond this are taken as a mistake.</summary>
    public const double MaxPpm = 200;

    /// <summary>
    /// Put the values <paramref name="settings"/> gives on the source. Before the start, all of them;
    /// on a running source, all but <see cref="UsbReceiverSettings.ZeroIf"/> take effect at once (that
    /// one needs a restart, which the caller does).
    /// </summary>
    public static void Apply(IIqSource source, UsbReceiverSettings settings)
    {
        // The IF gain first: under the automatic LNA its level decides the next LNA step.
        if (source is SdrPlaySource rsp)
        {
            if (settings.IfGainReductionDb is int gr) rsp.IfGainReductionDb = gr;
            if (settings.IfAuto is bool ifAuto) rsp.IfAuto = ifAuto;
            if (settings.ZeroIf is bool zeroIf && !rsp.IsRunning) rsp.LowIf = !zeroIf;
            // The width first: switching HDR mode on then starts with it.
            if (settings.HdrBandwidthKhz is int hdrBw) rsp.HdrBandwidthKhz = hdrBw;
            if (settings.Hdr is bool hdr) rsp.Hdr = hdr;
        }
        if (settings.GainStep is int step) source.GainStep = Math.Max(0, step);
        if (settings.AutoGain is bool auto) source.AutoGain = auto;
        if (settings.FmNotch is bool notch) source.FmNotch = notch;
        if (settings.BiasT is bool biasT) source.BiasT = biasT;
        if (settings.Ppm is double ppm && double.IsFinite(ppm)) source.Ppm = Math.Clamp(ppm, -MaxPpm, MaxPpm);
        if (!string.IsNullOrWhiteSpace(settings.Antenna)) source.Antenna = AntennaName(settings.Antenna);
    }

    /// <summary>"C" as "Antenna C"; a full name as given.</summary>
    public static string AntennaName(string antenna)
    {
        string a = antenna.Trim();
        return a.Length == 1 ? "Antenna " + a.ToUpperInvariant() : a;
    }

    public static UsbReceiverStatus Status(IIqSource? source, long lostSamples)
    {
        if (source is null) return new UsbReceiverStatus();
        var rsp = source as SdrPlaySource;
        var rtl = source as RtlSourceBase;
        return new UsbReceiverStatus
        {
            Connected = true,
            Family = source.Family,
            Model = source.Radio?.Model,
            Serial = source.Radio?.Serial ?? source.Serial,
            Antennas = source.Antennas,
            Antenna = source.Antenna,
            AutoGain = source.AutoGain,
            GainStep = source.GainStep,
            ActiveGainStep = source.ActiveGainStep,
            MaxGainStep = source.MaxGainStep,
            MostGainSteps = source.MostGainSteps,
            HasIfGain = rsp is not null,
            IfAuto = rsp?.IfAuto ?? false,
            IfGainReductionDb = rsp?.IfGainReductionDb ?? 0,
            MinIfGainReductionDb = rsp is null ? 0 : SdrPlaySource.MinIfGainReductionDb,
            MaxIfGainReductionDb = rsp is null ? 0 : SdrPlaySource.MaxIfGainReductionDb,
            GainDb = Math.Round(source.GainDb, 1),
            Overloaded = source.Overloaded,
            OverloadCount = source.OverloadCount,
            HasBiasT = source.HasBiasT,
            BiasTAntenna = rsp?.BiasTAntenna,
            BiasT = source.BiasT,
            HasFmNotch = source.HasFmNotch,
            FmNotch = source.FmNotch,
            Ppm = source.Ppm,
            HasZeroIf = rsp is not null,
            ZeroIf = rsp is not null && !rsp.LowIf,
            HasHdr = rsp?.HasHdr ?? false,
            Hdr = rsp?.Hdr ?? false,
            HdrActive = rsp?.HdrActive ?? false,
            HdrBandwidthKhz = rsp?.HdrBandwidthKhz ?? 0,
            ActiveHdrBandwidthKhz = rsp is { HasHdr: true } ? rsp.ActiveHdrBandwidthKhz : 0,
            HdrBandwidthsKhz = rsp is { HasHdr: true } ? SdrPlaySource.HdrBandwidthsKhz : [],
            LostSamples = lostSamples,
            GainName = rtl is null ? "LNA" : "Gain",
            GainStepsDb = rtl?.GainStepsDb ?? [],
            Note = rtl is null ? null : RtlNote(rtl),
            MaxFrequencyHz = (long)source.MaxFrequencyHz,
        };
    }

    internal static string RtlNote(RtlSourceBase rtl) => rtl.HfPath switch
    {
        RtlHfPath.DirectSampling => "HF by direct sampling (Q branch): no gain control.",
        RtlHfPath.Upconverter => $"HF through the dongle's upconverter, {rtl.TunerChip} tuner",
        _ => rtl.TunerChip.Length > 0 ? $"{rtl.TunerChip} tuner" : "",
    };
}
