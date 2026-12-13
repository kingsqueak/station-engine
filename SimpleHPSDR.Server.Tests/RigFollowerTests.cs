// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using Microsoft.Extensions.Logging.Abstractions;
using SimpleHPSDR.Contracts;
using SimpleHPSDR.Server;

namespace SimpleHPSDR.Server.Tests;

// The follow logic alone: a rig and an engine that are plain values, and a clock the test moves.
public sealed class RigFollowerTests
{
    private sealed class Rig : IRigControl
    {
        public RigSnapshot Now = new() { State = RigLinkState.Connected, FrequencyHz = 14_195_000, Mode = RigMode.Usb };
        public readonly List<long> FrequencySets = [];
        public readonly List<RigMode> ModeSets = [];
        public string Kind => "test";
        public RigSnapshot Snapshot => Now;
        public event Action? Changed { add { } remove { } }
        public void Start() { }
        public long Requests;
        public long RequestFrequency(long hz) { FrequencySets.Add(hz); return ++Requests; }
        public long RequestMode(RigMode mode) { ModeSets.Add(mode); return ++Requests; }
        public long RequestTransmit(bool on, bool data) => 0;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        // What the rig says now, read after everything asked of it so far.
        public void At(long hz) => Now = Now with { FrequencyHz = hz, ReadBack = Requests };
        public void In(RigMode mode) => Now = Now with { Mode = mode, ReadBack = Requests };
        public void ReadAgain() => Now = Now with { ReadBack = Requests };
    }

    // As the engine behaves: a change between a sideband and CW moves the dial by the pitch.
    private sealed class Engine : IRigFollowTarget
    {
        public long Hz = 7_100_000;
        public RxMode Mode = RxMode.LSB;
        public int FrequencySets, ModeSets;
        public long MaxHz = 60_000_000;

        public (long VfoHz, RxMode Mode) Read() => (Hz, Mode);

        public (long VfoHz, RxMode Mode) SetFrequencyFromRig(long hz)
        {
            FrequencySets++;
            Hz = Math.Min(hz, MaxHz);
            return (Hz, Mode);
        }

        public (long VfoHz, RxMode Mode) SetModeFromRig(RxMode mode)
        {
            ModeSets++;
            Operator(mode);
            return (Hz, Mode);
        }

        public void Operator(RxMode mode)
        {
            Hz += CwOffset.DialBumpForModeTransition(Mode, mode);
            Mode = mode;
        }
    }

    private readonly Rig _rig = new();
    private readonly Engine _engine = new();
    private readonly RigFollower _follower;
    private long _now = 1_000_000;

    public RigFollowerTests()
    {
        _follower = new RigFollower(_rig, _engine, NullLogger.Instance);
    }

    private void Step(int afterMs = 20)
    {
        _now += afterMs;
        _follower.Step(_rig.Now, _now);
    }

    [Fact]
    public void OnFirstContactTheAppGoesToTheRig()
    {
        Step();
        Assert.Equal(14_195_000, _engine.Hz);
        Assert.Equal(RxMode.USB, _engine.Mode);
        Assert.Empty(_rig.FrequencySets);
        Assert.Empty(_rig.ModeSets);
    }

    [Fact]
    public void TheRigsKnobMovesTheAppAndNothingGoesBackToTheRig()
    {
        Step();
        for (long hz = 14_195_010; hz <= 14_196_000; hz += 10)
        {
            _rig.At(hz);
            Step();
            Assert.Equal(hz, _engine.Hz);
        }
        Step(500);
        Assert.Empty(_rig.FrequencySets);
    }

    [Fact]
    public void TuningTheAppSetsTheRigOnce()
    {
        Step();
        _engine.Hz = 14_250_000;
        Step();
        Assert.Equal([14_250_000], _rig.FrequencySets);
        _rig.At(14_250_000);                // the read-back
        Step();
        Step(2000);
        Assert.Equal([14_250_000], _rig.FrequencySets);
        Assert.Equal(14_250_000, _engine.Hz);
    }

    [Fact]
    public void AReportFromBeforeOurSetDoesNotPullTheAppBack()
    {
        Step();
        _engine.Hz = 14_250_000;
        Step();
        // The rig still says where it was: a poll answered before it acted on the set.
        Step(100);
        Step(100);
        Assert.Equal(14_250_000, _engine.Hz);
        _rig.At(14_250_000);
        Step();
        Assert.Equal(14_250_000, _engine.Hz);
        Assert.Equal(1, _engine.FrequencySets);         // only the first contact set the engine
    }

    [Fact]
    public void AfterOurSetIsConfirmedTheKnobIsFollowedAgainAtOnce()
    {
        Step();
        _engine.Hz = 14_250_000;
        Step();
        _rig.At(14_250_000);
        Step();
        _rig.At(14_250_500);                // the operator's hand on the knob, well inside the settle time
        Step();
        Assert.Equal(14_250_500, _engine.Hz);
        Assert.Equal([14_250_000], _rig.FrequencySets);
    }

    [Fact]
    public void ASetTheRigDoesNotTakeIsSentAgainAndThenTheRigWins()
    {
        Step();
        _engine.Hz = 14_250_000;
        Step();
        _rig.ReadAgain();                   // read back: the rig has not moved
        Step();
        Assert.Equal([14_250_000, 14_250_000], _rig.FrequencySets);
        Assert.Equal(14_250_000, _engine.Hz);
        _rig.ReadAgain();
        Step();
        // The rig never moved: the app goes back to where the rig is.
        Assert.Equal(14_195_000, _engine.Hz);
        Step(500);
        Assert.Equal(14_195_000, _engine.Hz);
        Assert.Equal(2, _rig.FrequencySets.Count);      // and it is not sent a third time
    }

    [Fact]
    public void ASetNeverReadBackGivesWayToTheRigAfterTheSettleTime()
    {
        Step();
        _engine.Hz = 14_250_000;
        Step();
        Step(RigFollower.SettleMs - 100);
        Assert.Equal(14_250_000, _engine.Hz);
        Step(200);
        Assert.Equal(14_195_000, _engine.Hz);
        Assert.Single(_rig.FrequencySets);
    }

    [Fact]
    public void AnOlderReportEqualToWhatWasSetDoesNotConfirmIt()
    {
        Step();
        _engine.Hz = 14_195_100;            // a wheel step up
        Step();
        _engine.Hz = 14_195_000;            // and back, before the rig was read
        Step();
        Assert.Equal([14_195_100, 14_195_000], _rig.FrequencySets);
        // The read-back of the first set arrives: older than the second, it moves nothing.
        _rig.Now = _rig.Now with { FrequencyHz = 14_195_100, ReadBack = 1 };
        Step();
        Assert.Equal(14_195_000, _engine.Hz);
        _rig.At(14_195_000);
        Step();
        Assert.Equal(14_195_000, _engine.Hz);
        Assert.Equal(1, _engine.FrequencySets);         // the app never jumped: only first contact set it
        Assert.Equal(2, _rig.FrequencySets.Count);
    }

    [Fact]
    public void ASetWaitingWhenAnOverBeganIsMadeAgainWhenItEnds()
    {
        Step();
        _engine.Hz = 14_250_000;
        Step();                             // asked for, and the rig is keyed before it goes out
        _rig.Now = _rig.Now with { Transmitting = true };
        Step(5000);
        _rig.Now = _rig.Now with { Transmitting = false };
        Step();
        Assert.Equal([14_250_000, 14_250_000], _rig.FrequencySets);
        Assert.Equal(14_250_000, _engine.Hz);           // the operator's tuning is kept
        _rig.At(14_250_000);
        Step();
        Step(2000);
        Assert.Equal(14_250_000, _engine.Hz);
        Assert.Equal(2, _rig.FrequencySets.Count);
    }

    [Fact]
    public void ARigWithoutDataModesKeepsDigitalModesOnItsPlainSidebands()
    {
        _rig.Now = _rig.Now with { DataModes = false };
        Step();
        _engine.Operator(RxMode.DIGU);      // the rig is in USB: that is what DIGU goes with
        Step();
        Step(2000);
        Assert.Empty(_rig.ModeSets);
        Assert.Equal(RxMode.DIGU, _engine.Mode);
        _engine.Operator(RxMode.DIGL);
        Step();
        Assert.Equal([RigMode.Lsb], _rig.ModeSets);
        _rig.In(RigMode.Lsb);
        Step();
        Step(2000);
        Assert.Equal(RxMode.DIGL, _engine.Mode);        // and it is not pulled back to LSB
    }

    [Fact]
    public void WhenBothMoveAtOnceTheAppWins()
    {
        Step();
        _engine.Hz = 14_250_000;
        _rig.At(14_200_000);
        Step();
        Assert.Equal([14_250_000], _rig.FrequencySets);
        Assert.Equal(14_250_000, _engine.Hz);
    }

    [Fact]
    public void TheRigsModeChangeIsTakenAndTheEnginesDialShiftIsUndone()
    {
        Step();
        _rig.In(RigMode.Cw);                // the rig's dial stays at 14.195
        Step();
        Assert.Equal(RxMode.CWU, _engine.Mode);
        Assert.Equal(14_195_000, _engine.Hz);
        Step(500);
        Assert.Empty(_rig.ModeSets);
        Assert.Empty(_rig.FrequencySets);
    }

    [Fact]
    public void TheAppsModeChangeGoesToTheRigWithTheFrequencyAfterIt()
    {
        Step();
        _engine.Operator(RxMode.CWU);       // the engine's dial moves by the pitch
        long dial = _engine.Hz;
        Assert.NotEqual(14_195_000, dial);
        Step();
        Assert.Equal([RigMode.Cw], _rig.ModeSets);
        Assert.Equal([dial], _rig.FrequencySets);
        _rig.In(RigMode.Cw);
        _rig.At(dial);
        Step();
        Step(2000);
        Assert.Equal(RxMode.CWU, _engine.Mode);
        Assert.Equal(dial, _engine.Hz);
        Assert.Single(_rig.ModeSets);
    }

    [Fact]
    public void ModesThatAlreadyMatchAreLeftAlone()
    {
        _rig.In(RigMode.Am);
        Step();
        Assert.Equal(RxMode.AM, _engine.Mode);
        _engine.Operator(RxMode.SAM);       // the rig's AM is right for SAM
        Step();
        Assert.Empty(_rig.ModeSets);

        _rig.In(RigMode.Fsk);               // the engine's word for the rig's RTTY is DIGL
        Step();
        Assert.Equal(RxMode.DIGL, _engine.Mode);
        Step(500);
        Step(500);
        Assert.Empty(_rig.ModeSets);        // and it is not "corrected" to LSB-data
        Assert.Equal(RxMode.DIGL, _engine.Mode);
    }

    [Fact]
    public void DataModesGoBothWays()
    {
        Step();
        _engine.Operator(RxMode.DIGU);
        Step();
        Assert.Equal([RigMode.DataUsb], _rig.ModeSets);
        _rig.In(RigMode.DataUsb);
        Step();
        _rig.In(RigMode.DataLsb);
        Step();
        Assert.Equal(RxMode.DIGL, _engine.Mode);
        Assert.Single(_rig.ModeSets);
    }

    [Fact]
    public void TheCwOffsetIsAppliedBothWays()
    {
        _follower.CwOffsetHz = 700;
        _rig.In(RigMode.Cw);
        _rig.At(14_030_700);
        Step();
        Assert.Equal(14_030_000, _engine.Hz);       // the rig's dial is a pitch above the app's
        _engine.Hz = 14_040_000;
        Step();
        Assert.Equal([14_040_700], _rig.FrequencySets);
    }

    [Fact]
    public void NothingIsReadOrSetWhileTheRigTransmits()
    {
        Step();
        _rig.Now = _rig.Now with { Transmitting = true, FrequencyHz = 14_300_000 };     // split: its transmit frequency
        Step();
        _engine.Hz = 14_210_000;            // the operator tunes the app during the over
        Step();
        Assert.Empty(_rig.FrequencySets);
        Assert.Equal(14_210_000, _engine.Hz);
        _rig.Now = _rig.Now with { Transmitting = false, FrequencyHz = 14_195_000 };
        Step();
        Assert.Equal([14_210_000], _rig.FrequencySets);     // sent once the over has ended
    }

    [Fact]
    public void ARigThatWasAwayIsTakenAsItStandsWhenItIsBack()
    {
        Step();
        _rig.Now = new RigSnapshot { State = RigLinkState.NotAnswering };
        Step();
        _engine.Hz = 14_300_000;            // tuned while the rig was away: nobody to tell
        Step();
        _rig.Now = new RigSnapshot { State = RigLinkState.Connected, FrequencyHz = 7_050_000, Mode = RigMode.Lsb };
        Step();
        Assert.Equal(7_050_000, _engine.Hz);
        Assert.Equal(RxMode.LSB, _engine.Mode);
        Assert.Empty(_rig.FrequencySets);
    }

    [Fact]
    public void AFrequencyTheEngineCannotTakeIsNotFoughtOver()
    {
        Step();
        _rig.At(70_000_000);                // beyond the engine's range: it stops at its limit
        Step();
        Assert.Equal(60_000_000, _engine.Hz);
        Step(500);
        Step(500);
        Assert.Empty(_rig.FrequencySets);   // the limit is not sent back to the rig
        Assert.Equal(2, _engine.FrequencySets);
    }

    [Fact]
    public void WithFollowOffTheRigsKnobLeavesTheAppAlone()
    {
        _follower.FollowRig = false;
        Step();
        Assert.Equal(7_100_000, _engine.Hz);
        _rig.At(14_200_000);
        Step();
        Assert.Equal(7_100_000, _engine.Hz);
        _engine.Hz = 7_150_000;
        Step();
        Assert.Equal([7_150_000], _rig.FrequencySets);
    }

    [Fact]
    public void WithDriveOffTheAppsTuningLeavesTheRigAlone()
    {
        _follower.DriveRig = false;
        Step();
        _engine.Hz = 14_250_000;
        Step();
        Step(500);
        Assert.Empty(_rig.FrequencySets);
        Assert.Equal(14_250_000, _engine.Hz);
        _rig.At(14_196_000);
        Step();
        Assert.Equal(14_196_000, _engine.Hz);
    }
}

public sealed class KenwoodCatTests
{
    // An IF answer as the command reference lays it out: frequency 11, 5 spaces, RIT/XIT offset 5, RIT, XIT,
    // memory channel 3, TX, mode, function, scan, split, tone, tone number 2, and a 0.
    private static string If(long hz, bool tx, char mode, char function, bool split, string offset = "+0000") =>
        $"IF{hz:D11}     {offset}00000{(tx ? 1 : 0)}{mode}{function}0{(split ? 1 : 0)}0000";

    [Fact]
    public void AnIfAnswerIsRead()
    {
        string frame = If(14_195_000, tx: false, '2', '0', split: false);
        Assert.Equal(KenwoodCat.IfFrameLength, frame.Length);
        Assert.True(KenwoodCat.TryParseIf(frame, out var info));
        Assert.Equal(14_195_000, info.FrequencyHz);
        Assert.False(info.Transmitting);
        Assert.Equal('2', info.ModeDigit);
        Assert.Equal('0', info.Function);
        Assert.False(info.Split);

        Assert.True(KenwoodCat.TryParseIf(If(7_030_000, tx: true, '3', '1', split: true, offset: "-0120"), out info));
        Assert.Equal(7_030_000, info.FrequencyHz);
        Assert.True(info.Transmitting);
        Assert.Equal('3', info.ModeDigit);
        Assert.Equal('1', info.Function);
        Assert.True(info.Split);
    }

    [Fact]
    public void AMalformedIfAnswerIsRefusedWhole()
    {
        string good = If(14_195_000, tx: false, '2', '0', split: false);
        Assert.False(KenwoodCat.TryParseIf(good[..^1], out _));                                  // cut short
        Assert.False(KenwoodCat.TryParseIf(good + "0", out _));                                  // too long
        Assert.False(KenwoodCat.TryParseIf(good.Remove(12, 1).Insert(12, "x"), out _));          // not a frequency
        Assert.False(KenwoodCat.TryParseIf(good.Remove(28, 1).Insert(28, " "), out _));          // no transmit flag
        Assert.False(KenwoodCat.TryParseIf("FA00014195000", out _));
    }

    [Fact]
    public void FramesAreBuiltAsTheRigWantsThem()
    {
        Assert.Equal("FA00014195000;", KenwoodCat.SetVfo('A', 14_195_000));
        Assert.Equal("FB00000472000;", KenwoodCat.SetVfo('B', 472_000));
        Assert.Equal(["MD2;", "DA1;"], KenwoodCat.SetMode(RigMode.DataUsb, dataSupported: true));
        Assert.Equal(["MD1;", "DA0;"], KenwoodCat.SetMode(RigMode.Lsb, dataSupported: true));
        Assert.Equal(["MD1;"], KenwoodCat.SetMode(RigMode.Lsb, dataSupported: false));
        Assert.Equal(["MD3;"], KenwoodCat.SetMode(RigMode.Cw, dataSupported: true));       // DA is an error in CW
        Assert.Equal(["MD7;"], KenwoodCat.SetMode(RigMode.CwR, dataSupported: true));
        Assert.Empty(KenwoodCat.SetMode(RigMode.Unknown, dataSupported: true));
        Assert.True(KenwoodCat.TryParseVfo("FA00007100000", out long hz));
        Assert.Equal(7_100_000, hz);
        Assert.Equal(RigMode.DataLsb, KenwoodCat.Mode('1', data: true));
        Assert.Equal(RigMode.Unknown, KenwoodCat.Mode('8', data: false));
        Assert.Equal("TS-590SG", KenwoodCat.ModelName("023"));
    }

    [Fact]
    public void EveryEngineModeMapsToARigModeThatAcceptsIt()
    {
        foreach (RxMode mode in Enum.GetValues<RxMode>())
        {
            Assert.True(RigModeMap.Accepts(RigModeMap.ToRig(mode), mode), mode.ToString());
            Assert.True(RigModeMap.Accepts(RigModeMap.ToRig(mode, dataModes: false), mode, dataModes: false), mode.ToString());
        }
        foreach (RigMode rig in Enum.GetValues<RigMode>())
            if (RigModeMap.ToEngine(rig) is { } engine)
                Assert.True(RigModeMap.Accepts(rig, engine), rig.ToString());
    }
}
