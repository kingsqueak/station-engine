// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using SimpleHPSDR.Contracts;

namespace SimpleHPSDR.Server;

/// <summary>The engine as the follower needs it: VFO A's frequency and mode, read and set.</summary>
internal interface IRigFollowTarget
{
    (long VfoHz, RxMode Mode) Read();
    /// <summary>Bring VFO A to the rig's frequency. Returns what the engine then has (it may clamp).</summary>
    (long VfoHz, RxMode Mode) SetFrequencyFromRig(long hz);
    /// <summary>Bring the engine to the rig's mode. Returns what the engine then has (a change between a
    /// sideband and CW moves its dial by the CW pitch).</summary>
    (long VfoHz, RxMode Mode) SetModeFromRig(RxMode mode);
}

/// <summary>
/// Keeps the engine and the rig on one frequency and mode, both ways, without either correcting
/// the other in a loop.
///
/// It holds no events and no threads: <see cref="Step"/> is called whenever either side may have
/// changed (and a few times a second besides), reads both, and decides from the values alone. It
/// remembers where the two last agreed, each in its own terms:
/// - The engine differs from that: the operator (or a logging program) moved the app. The rig is
///   set to it. This is also why the rig's own reports never go back to the rig: applying one
///   moves the agreed value along with the engine.
/// - The rig differs from that: its knob or keys were used. The engine is brought to it.
/// - Both differ: the app wins.
///
/// After a set, the rig's reports say nothing until one was read from the rig after the set was
/// carried out (<see cref="RigSnapshot.ReadBack"/>): an older one would pull the app back, or
/// seem to confirm a value the rig is about to leave. If that read-back is not what was set, it
/// is set once more; if the rig still has not taken it (out of its range, a memory channel), or
/// no read-back comes within <see cref="SettleMs"/>, the rig wins: the app goes to where the rig
/// really is.
///
/// While the rig transmits nothing is read or set; a set still waiting when an over began is
/// made again when it ends. When the link has been away, the first report after it is taken as
/// it stands: the rig is the transmitter, the app goes to it.
/// </summary>
internal sealed class RigFollower
{
    /// <summary>How long a set of ours waits for its read-back before the rig's reports count again.</summary>
    internal const int SettleMs = 1000;

    private readonly record struct Pending<T>(T Value, long Since, long Request, bool Retried);

    private readonly IRigControl _rig;
    private readonly IRigFollowTarget _engine;
    private readonly ILogger _log;

    private bool _agreed;
    private long _rigHz, _engineHz;         // where the two last agreed; _rigHz is what we set while a set settles
    private RigMode _rigMode;
    private RxMode _engineMode;
    private Pending<long>? _freqSet;
    private Pending<RigMode>? _modeSet;
    private readonly Func<long, long> _requestFrequency;
    private readonly Func<RigMode, long> _requestMode;
    private bool _overSeen;

    public RigFollower(IRigControl rig, IRigFollowTarget engine, ILogger log)
    {
        _rig = rig;
        _engine = engine;
        _log = log;
        _requestFrequency = rig.RequestFrequency;
        _requestMode = rig.RequestMode;
    }

    /// <summary>The app follows the rig.</summary>
    public bool FollowRig { get; set; } = true;
    /// <summary>The rig follows the app.</summary>
    public bool DriveRig { get; set; } = true;
    /// <summary>In CW the rig's dial is this far above the app's frequency for the same signal.</summary>
    public int CwOffsetHz { get; set; }

    /// <summary>Forget where the two agreed: the rig's next report is taken as it stands.</summary>
    public void Reset()
    {
        _agreed = false;
        _freqSet = null;
        _modeSet = null;
        _overSeen = false;
    }

    private long CwOffset(RigMode mode) => RigModeMap.IsCw(mode) ? CwOffsetHz : 0;

    public void Step(RigSnapshot rig, long nowMs)
    {
        if (rig.State != RigLinkState.Connected)
        {
            Reset();
            return;
        }
        // An over: in split the rig reports its transmit frequency, and it is not to be retuned under the operator.
        if (rig.Transmitting || rig.FrequencyHz <= 0)
        {
            _overSeen |= rig.Transmitting;
            return;
        }

        var (engineHz, engineMode) = _engine.Read();
        bool data = rig.DataModes;
        if (!_agreed)
        {
            _agreed = true;
            _freqSet = null;
            _modeSet = null;
            if (FollowRig)
            {
                ApplyRig(rig.FrequencyHz, rig.Mode, modeMoved: true, engineHz, engineMode, data);
                _log.LogInformation("rig.link follow: the app took the rig's {Hz} Hz {Mode}", rig.FrequencyHz, rig.Mode);
            }
            else
            {
                (_engineHz, _engineMode) = (engineHz, engineMode);
            }
            (_rigHz, _rigMode) = (rig.FrequencyHz, rig.Mode);
            _overSeen = false;
            return;
        }

        if (_overSeen)
        {
            // An over has ended. A set that was waiting when it began was dropped by the link: made again
            // now, the mode first, as the app's tuning during the over is.
            _overSeen = false;
            if (_modeSet is { } m) _modeSet = new Pending<RigMode>(m.Value, nowMs, _rig.RequestMode(m.Value), m.Retried);
            if (_freqSet is { } f) _freqSet = new Pending<long>(f.Value, nowMs, _rig.RequestFrequency(f.Value), f.Retried);
        }

        bool rigFreqMoved = Settle(ref _freqSet, rig.FrequencyHz, _rigHz, rig.ReadBack, nowMs, _requestFrequency, "frequency");
        bool rigModeMoved = Settle(ref _modeSet, rig.Mode, _rigMode, rig.ReadBack, nowMs, _requestMode, "mode");

        bool engineFreqMoved = engineHz != _engineHz;
        bool engineModeMoved = engineMode != _engineMode;
        if (engineFreqMoved || engineModeMoved)
        {
            // The app moved. (With both sides moved in the same instant the app wins.)
            if (DriveRig)
            {
                bool modeSent = false;
                if (engineModeMoved && !RigModeMap.Accepts(_rigMode, engineMode, data))
                {
                    _rigMode = RigModeMap.ToRig(engineMode, data);
                    _modeSet = new Pending<RigMode>(_rigMode, nowMs, _rig.RequestMode(_rigMode), false);
                    modeSent = true;
                }
                // With a mode change the frequency always goes too, after it: the rig may move its dial with
                // the mode, as the engine does between a sideband and CW.
                long rigHz = engineHz + CwOffset(_rigMode);
                if (modeSent || rigHz != _rigHz)
                {
                    _rigHz = rigHz;
                    _freqSet = new Pending<long>(rigHz, nowMs, _rig.RequestFrequency(rigHz), false);
                }
            }
            (_engineHz, _engineMode) = (engineHz, engineMode);
            return;
        }

        if (!rigFreqMoved && !rigModeMoved) return;
        // The rig moved.
        long newRigHz = rigFreqMoved ? rig.FrequencyHz : _rigHz;
        RigMode newRigMode = rigModeMoved ? rig.Mode : _rigMode;
        if (FollowRig) ApplyRig(newRigHz, newRigMode, rigModeMoved, engineHz, engineMode, data);
        (_rigHz, _rigMode) = (newRigHz, newRigMode);
    }

    // The engine to the rig's mode (when that moved) and frequency; what the engine then has is the new agreed value.
    private void ApplyRig(long rigHz, RigMode rigMode, bool modeMoved, long engineHz, RxMode engineMode, bool dataModes)
    {
        var now = (VfoHz: engineHz, Mode: engineMode);
        if (modeMoved && !RigModeMap.Accepts(rigMode, engineMode, dataModes) && RigModeMap.ToEngine(rigMode) is { } mode)
            now = _engine.SetModeFromRig(mode);
        // After the mode, never before: the engine's own dial shift on a mode change is overwritten here.
        long appHz = rigHz - CwOffset(rigMode);
        if (now.VfoHz != appHz) now = _engine.SetFrequencyFromRig(appHz);
        (_engineHz, _engineMode) = (now.VfoHz, now.Mode);
    }

    // A report against a set of ours that may still be settling. True when the rig moved by itself, or
    // did not take the set: the rig then wins.
    private bool Settle<T>(ref Pending<T>? set, T reported, T agreed, long readBack, long nowMs,
        Func<T, long> request, string what)
    {
        var same = EqualityComparer<T>.Default;
        if (set is not { } p) return !same.Equals(reported, agreed);
        if (readBack >= p.Request)
        {
            // Read from the rig after it was set.
            if (same.Equals(reported, p.Value))
            {
                set = null;         // the rig took it
                return false;
            }
            if (!p.Retried)
            {
                set = new Pending<T>(p.Value, nowMs, request(p.Value), true);
                return false;
            }
            set = null;
            _log.LogInformation("rig.link follow: the rig did not take the {What} {Value}; it is at {Reported}", what, p.Value, reported);
            return true;
        }
        if (nowMs - p.Since < SettleMs) return false;       // an older report: it says nothing yet
        // No read-back came: the set never went out (the link lost the rig for a moment).
        set = null;
        if (same.Equals(reported, p.Value)) return false;
        _log.LogInformation("rig.link follow: the {What} {Value} was not read back; the rig is at {Reported}", what, p.Value, reported);
        return true;
    }
}
