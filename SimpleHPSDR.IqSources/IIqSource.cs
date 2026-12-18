// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris
//
// Adapted from SimpleScanner (src/SimpleScanner/Radio/IIqSource.cs, same author and licence).

namespace SimpleHPSDR.IqSources;

/// <summary>A USB receiver that is plugged in and free to open.</summary>
/// <param name="Family">The kind of hardware, as the picker shows it ("SDRplay").</param>
/// <param name="Model">The model ("RSPdx").</param>
/// <param name="Serial">Its serial number: what the engine remembers it by.</param>
public sealed record IqRadioInfo(string Family, string Model, string Serial)
{
    public string Label => $"{Model}  {Serial}";
    /// <summary>Its antenna inputs, as a connect request may name them; empty when it has one or isn't known.</summary>
    public IReadOnlyList<string> Antennas { get; init; } = [];
}

/// <summary>What came with one block of samples.</summary>
/// <param name="SampleRateHz">The rate the samples are at (the output rate, after the radio's decimation).</param>
/// <param name="Retuned">The first block at a new centre frequency.</param>
/// <param name="Dropped">Samples the radio's stream lost just before this block (a gap in its sample numbers).</param>
public readonly record struct IqBlockInfo(int SampleRateHz, bool Retuned, long Dropped);

/// <summary>
/// One block of samples: I and Q interleaved, full scale at +-1, as the P1 and P2 frames give them.
/// Raised on the radio's own thread; <paramref name="interleavedIq"/> is reused for the next block,
/// so a handler that keeps the samples copies them.
/// </summary>
public delegate void IqBlockHandler(ReadOnlySpan<double> interleavedIq, in IqBlockInfo info);

/// <summary>
/// A USB receiver as the engine sees it: a stream of IQ samples round a centre frequency at one of
/// the engine's sample rates, with a gain control and a choice of antenna. No transmitter.
/// Each kind of hardware is one implementation.
/// </summary>
public interface IIqSource : IDisposable
{
    /// <summary>The kind of hardware ("SDRplay").</summary>
    string Family { get; }
    /// <summary>Model and serial number, once started.</summary>
    string Description { get; }
    /// <summary>The radios that can be chosen now: those that are free, and the one this source has open.
    /// Throws <see cref="InvalidOperationException"/> when the radio's software is missing or not answering.</summary>
    IReadOnlyList<IqRadioInfo> Radios();
    /// <summary>The radio open now, or the one last open; null before the first start.</summary>
    IqRadioInfo? Radio { get; }
    /// <summary>The serial number of the radio to open at the next <see cref="Start"/>.</summary>
    string? Serial { get; set; }
    /// <summary>When the radio named by <see cref="Serial"/> is not there, <see cref="Start"/> fails rather than opening another.</summary>
    bool OnlyThisRadio { get; set; }

    /// <summary>The output rates this source gives, in Hz.</summary>
    IReadOnlyList<int> SampleRates { get; }
    int SampleRateHz { get; }
    double CenterHz { get; }
    /// <summary>The highest frequency this kind of receiver tunes to, in Hz.</summary>
    double MaxFrequencyHz => 60_000_000;
    bool IsRunning { get; }

    /// <summary>Raised on the radio's own thread. Samples that arrive while a retune is in flight are held back.</summary>
    event IqBlockHandler? Samples;
    /// <summary>The radio stopped by itself (unplugged, driver failure) and could not be started again.</summary>
    event Action<string>? Failed;

    void Start(int sampleRateHz, double centerHz);
    void Stop();
    /// <summary>Stop in order to start again at once with other settings. The receiver may be kept open meanwhile, which
    /// makes the gap shorter; <see cref="Stop"/> lets go of it for good.</summary>
    void StopForRestart() => Stop();
    void Tune(double centerHz);

    IReadOnlyList<string> Antennas { get; }
    string Antenna { get; set; }

    /// <summary>The radio can put DC on an antenna socket to power a preamplifier there (known once started).</summary>
    bool HasBiasT { get; }
    /// <summary>DC on the antenna socket that has it. Off unless asked for.</summary>
    bool BiasT { get; set; }
    /// <summary>The radio has a notch filter for the MW and FM broadcast bands (known once started).</summary>
    bool HasFmNotch { get; }
    bool FmNotch { get; set; }
    /// <summary>Correction for the error of the radio's reference oscillator, in parts per million.</summary>
    double Ppm { get; set; }

    /// <summary>Let the radio choose its front-end gain. <see cref="GainStep"/> is then the most gain it may use.</summary>
    bool AutoGain { get; set; }
    /// <summary>Front-end attenuation step: 0 is the most gain.</summary>
    int GainStep { get; set; }
    /// <summary>The highest step at the present frequency.</summary>
    int MaxGainStep { get; }
    /// <summary>The highest step this model has on any band.</summary>
    int MostGainSteps { get; }
    /// <summary>The step in use now (differs from <see cref="GainStep"/> under automatic gain).</summary>
    int ActiveGainStep { get; }
    /// <summary>Total gain ahead of the samples, in dB, for turning sample levels into signal levels.</summary>
    double GainDb { get; }
    /// <summary>Added to the S-meter's reference level for this receiver, in dB: what its samples read
    /// against the SDRplay scale the reference was set on, with <see cref="GainDb"/> already taken off.</summary>
    double MeterTrimDb => 0;
    bool Overloaded { get; }
    /// <summary>How many overloads the radio has reported since this source was made, so that one too short
    /// to be seen in <see cref="Overloaded"/> between two looks is not missed.</summary>
    long OverloadCount => 0;

    /// <summary>
    /// A transmitter on the same antenna feed is keyed: the automatic gain stands still and overload reports
    /// are not acted on, and on release the gain is back where it was before the transmission. Without this
    /// each over leaves the receiver turned down for many seconds. Set by the rig link.
    /// </summary>
    bool HoldGain { get => false; set { } }
}
