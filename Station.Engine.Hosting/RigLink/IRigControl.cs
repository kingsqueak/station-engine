// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using SimpleHPSDR.Contracts;

namespace SimpleHPSDR.Server;

// The rig link: an analog transceiver controlled beside a USB receiver. The receiver is the
// source of IQ, the rig is the transmitter, and the two are kept on one frequency and mode.
//
// IRigControl is one kind of link to a rig (Kenwood serial CAT, a TCI client, rigctld, flrig).
// It only talks to the rig: it reports what the rig says and passes on what it is asked to set. Deciding who follows whom is RigFollower's job, the same for every kind.
//
// A link can also key the rig (RequestTransmit), when the operator has allowed it. Whoever
// asked, the link itself ends the over: at the time-out, when the rig stops answering, and
// when the link is closed.

/// <summary>A rig's mode as the rig names it. The engine's own modes map onto these (<see cref="RigModeMap"/>).</summary>
public enum RigMode : byte
{
    Unknown,
    Lsb, Usb, Cw, CwR, Fm, Am, Fsk, FskR,
    /// <summary>A sideband, FM or AM with the rig's data input selected (the TS-590's DATA mode).</summary>
    DataLsb, DataUsb, DataFm, DataAm,
}

public enum RigLinkState : byte
{
    /// <summary>The port is being opened, or the rig has not been asked yet.</summary>
    Opening,
    /// <summary>The rig answers: its frequency, mode and transmit state are known.</summary>
    Connected,
    /// <summary>The port is open but the rig says nothing.</summary>
    NotAnswering,
    /// <summary>The rig answers that it is switched off.</summary>
    PoweredOff,
    /// <summary>The port could not be opened, or failed.</summary>
    PortError,
}

/// <summary>What a rig link knows about its rig. Replaced whole on every change.</summary>
public sealed record RigSnapshot
{
    public RigLinkState State { get; init; } = RigLinkState.Opening;
    /// <summary>A sentence for the operator when the state is not <see cref="RigLinkState.Connected"/>, or a
    /// remark while it is (the rig is on a memory channel).</summary>
    public string? Message { get; init; }
    /// <summary>The rig's model, once it has said ("TS-590SG").</summary>
    public string? Model { get; init; }
    /// <summary>The rig's receive frequency as its dial shows it, in Hz. 0 until known. Not updated while
    /// the rig transmits (in split it would be the transmit frequency).</summary>
    public long FrequencyHz { get; init; }
    public RigMode Mode { get; init; }
    public bool Transmitting { get; init; }
    /// <summary>The rig has the DATA variants of its modes. False for one without: its plain sideband is
    /// then what the engine's DIGL and DIGU go with.</summary>
    public bool DataModes { get; init; } = true;
    /// <summary>The number of the latest request (<see cref="IRigControl.RequestFrequency"/>) this snapshot
    /// shows the outcome of: the frequency and mode here were read from the rig after that request was
    /// carried out. A report older than a request says nothing about whether the rig took it.</summary>
    public long ReadBack { get; init; }
    /// <summary>This link has keyed the rig (<see cref="IRigControl.RequestTransmit"/>) and has not unkeyed it.</summary>
    public bool Keyed { get; init; }
    /// <summary>Why the link itself ended the last over it keyed (the time-out, a rig that did not go to
    /// transmit or went back by itself). Null while keyed, and after an over ended as asked.</summary>
    public string? KeyDropped { get; init; }
    /// <summary>The number of the latest key request (<see cref="IRigControl.RequestTransmit"/>) the link has
    /// taken up: from then on <see cref="Keyed"/> and <see cref="KeyDropped"/> are about that request.</summary>
    public long KeySeen { get; init; }
}

public interface IRigControl : IAsyncDisposable
{
    /// <summary>The kind of link ("kenwood", "tci", "hamlib", "rigctld", "flrig").</summary>
    string Kind { get; }

    /// <summary>What is known of the rig now. Never null.</summary>
    RigSnapshot Snapshot { get; }

    /// <summary>Raised, on the link's own thread, after <see cref="Snapshot"/> changed.</summary>
    event Action? Changed;

    /// <summary>Open the link and keep it open: a port that fails or a rig that goes quiet is tried again.</summary>
    void Start();

    /// <summary>
    /// Set the rig's receive frequency. The latest request wins. Returns the request's number: once
    /// <see cref="RigSnapshot.ReadBack"/> has reached it, the snapshot shows what the rig made of it.
    /// A request made while the rig is not connected or is transmitting is dropped, and its number
    /// (<see cref="long.MaxValue"/>) is never reached.
    /// </summary>
    long RequestFrequency(long hz);

    /// <summary>Set the rig's mode, under the same rules as <see cref="RequestFrequency"/>.</summary>
    long RequestMode(RigMode mode);

    /// <summary>
    /// Key the rig (<paramref name="on"/>) or unkey it. <paramref name="data"/>: transmit from the rig's
    /// data input (its USB or accessory audio), not its microphone. Keying is refused (false) unless the
    /// link was made with keying allowed and the rig is connected; <see cref="RigSnapshot.Keyed"/> then
    /// shows the over, and <see cref="RigSnapshot.KeyDropped"/> says why if the link ended it itself.
    /// Unkeying is never refused; it is sent only for an over this link keyed.
    /// Returns the key request's number (see <see cref="RigSnapshot.KeySeen"/>), 0 when keying is refused;
    /// for an unkey the value means nothing.
    /// </summary>
    long RequestTransmit(bool on, bool data);
}

/// <summary>What keys the rig beside a USB receiver: <see cref="RigLinkService"/>, as the transmit path sees it.</summary>
public interface IRigKeyer
{
    bool TryKey(bool on, MoxSource source, out string? error);
    /// <summary>Who keyed the rig from here; null while it is not keyed from here.</summary>
    MoxSource? KeyOwner { get; }
}

/// <summary>The engine's modes against a rig's.</summary>
public static class RigModeMap
{
    /// <summary>The rig mode to ask for when the engine is put in <paramref name="mode"/>. For a rig without
    /// DATA modes (<paramref name="dataModes"/> false) the digital modes go with its plain sidebands.</summary>
    public static RigMode ToRig(RxMode mode, bool dataModes = true)
    {
        var rig = ToRigWithData(mode);
        return dataModes ? rig : Plain(rig);
    }

    /// <summary>A mode without its DATA variant.</summary>
    public static RigMode Plain(RigMode mode) => mode switch
    {
        RigMode.DataLsb => RigMode.Lsb,
        RigMode.DataUsb => RigMode.Usb,
        RigMode.DataFm => RigMode.Fm,
        RigMode.DataAm => RigMode.Am,
        _ => mode,
    };

    private static RigMode ToRigWithData(RxMode mode) => mode switch
    {
        RxMode.LSB => RigMode.Lsb,
        RxMode.USB => RigMode.Usb,
        RxMode.CWU => RigMode.Cw,
        RxMode.CWL => RigMode.CwR,
        RxMode.AM or RxMode.SAM => RigMode.Am,
        RxMode.FM => RigMode.Fm,
        RxMode.DIGL => RigMode.DataLsb,
        RxMode.DIGU => RigMode.DataUsb,
        // DSB and FreeDV have no counterpart on an analog rig: its upper sideband, as the CAT server reports them.
        _ => RigMode.Usb,
    };

    /// <summary>
    /// True when the engine in <paramref name="engine"/> already matches a rig in <paramref name="rig"/>,
    /// so neither side needs changing. Several engine modes fit one rig mode (AM and SAM), and several rig
    /// modes one engine mode (FSK and LSB-data are both DIGL): without this the two would take turns
    /// correcting each other.
    /// </summary>
    public static bool Accepts(RigMode rig, RxMode engine, bool dataModes = true) => rig switch
    {
        RigMode.Lsb => engine is RxMode.LSB || (!dataModes && engine is RxMode.DIGL),
        RigMode.Usb => engine is RxMode.USB or RxMode.DSB or RxMode.FreeDv || (!dataModes && engine is RxMode.DIGU),
        RigMode.Cw => engine is RxMode.CWU,
        RigMode.CwR => engine is RxMode.CWL,
        RigMode.Fm or RigMode.DataFm => engine is RxMode.FM,
        RigMode.Am or RigMode.DataAm => engine is RxMode.AM or RxMode.SAM,
        RigMode.Fsk or RigMode.DataLsb => engine is RxMode.DIGL,
        RigMode.FskR or RigMode.DataUsb => engine is RxMode.DIGU,
        _ => true,      // unknown: leave the engine as it is
    };

    /// <summary>The engine mode to use for a rig in <paramref name="rig"/>; null for one it has no word for.</summary>
    public static RxMode? ToEngine(RigMode rig) => rig switch
    {
        RigMode.Lsb => RxMode.LSB,
        RigMode.Usb => RxMode.USB,
        // Kenwood's CW has its BFO on the upper side, CW-R on the lower: the engine's CWU and CWL.
        RigMode.Cw => RxMode.CWU,
        RigMode.CwR => RxMode.CWL,
        RigMode.Fm or RigMode.DataFm => RxMode.FM,
        RigMode.Am or RigMode.DataAm => RxMode.AM,
        // RTTY is received on the lower sideband by convention.
        RigMode.Fsk or RigMode.DataLsb => RxMode.DIGL,
        RigMode.FskR or RigMode.DataUsb => RxMode.DIGU,
        _ => null,
    };

    public static bool IsCw(RigMode mode) => mode is RigMode.Cw or RigMode.CwR;
}
