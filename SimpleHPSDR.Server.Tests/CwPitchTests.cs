// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using Microsoft.Extensions.Logging.Abstractions;
using SimpleHPSDR.Contracts;

namespace SimpleHPSDR.Server.Tests;

/// <summary>The CW pitch is process-wide (CwPitch), so the tests that change it run with nothing
/// else beside them and put 600 Hz back afterwards.</summary>
[CollectionDefinition(Collection, DisableParallelization = true)]
public sealed class CwPitchSerial
{
    public const string Collection = "cw pitch";
}

/// <summary>
/// The CW pitch as a setting: the receive offset, the CW filters (live, remembered and stored) and
/// the preset tables all follow the sidetone pitch, and the dial stays on the carrier.
/// </summary>
[Collection(CwPitchSerial.Collection)]
public sealed class CwPitchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "shpsdr-cwpitch-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _open = [];

    public CwPitchTests()
    {
        Directory.CreateDirectory(_dir);
        CwPitch.Set(CwDefaults.PitchHz);
    }

    public void Dispose()
    {
        for (int i = _open.Count - 1; i >= 0; i--) _open[i].Dispose();
        CwPitch.Set(CwDefaults.PitchHz);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private T Open<T>(T thing) where T : IDisposable { _open.Add(thing); return thing; }

    private RadioService Radio(RadioStateStore? state = null, CwSettingsStore? cw = null) =>
        Open(new RadioService(
            NullLoggerFactory.Instance,
            Open(new DspSettingsStore(NullLogger<DspSettingsStore>.Instance, Path.Combine(_dir, $"dsp-{Guid.NewGuid():N}.db"))),
            Open(new PaSettingsStore(NullLogger<PaSettingsStore>.Instance, Path.Combine(_dir, $"pa-{Guid.NewGuid():N}.db"))),
            radioStateStore: state,
            cwSettingsStore: cw));

    private static int Centre(StateDto s) => (s.FilterLowHz + s.FilterHighHz) / 2;
    private static int Width(StateDto s) => s.FilterHighHz - s.FilterLowHz;

    // ---- the arithmetic --------------------------------------------------

    [Fact]
    public void AFilterMovesWithThePitchAndKeepsItsWidth()
    {
        Assert.Equal((375, 625), CwPitchFilters.Shift(RxMode.CWU, 475, 725, -100));
        Assert.Equal((-625, -375), CwPitchFilters.Shift(RxMode.CWL, -725, -475, -100));
        Assert.Equal((675, 925), CwPitchFilters.Shift(RxMode.CWU, 475, 725, +200));
    }

    [Fact]
    public void OtherModesAreLeftAlone()
    {
        Assert.Equal((100, 2850), CwPitchFilters.Shift(RxMode.USB, 100, 2850, -100));
        Assert.Equal((-3000, 0), CwPitchFilters.Shift(RxMode.DIGL, -3000, 0, 250));
        Assert.Equal((-4000, 4000), CwPitchFilters.Shift(RxMode.AM, -4000, 4000, 250));
    }

    [Fact]
    public void AWideFilterAtALowPitchStopsAtZero()
    {
        // 1 kHz wide at 600 is 100..1100; at 200 the low edge would be -300.
        Assert.Equal((0, 700), CwPitchFilters.Shift(RxMode.CWU, 100, 1100, -400));
        Assert.Equal((-700, 0), CwPitchFilters.Shift(RxMode.CWL, -1100, -100, -400));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(450)]
    [InlineData(600)]
    [InlineData(750)]
    [InlineData(1200)]
    public void StoredEdgesComeBackTheSame(int pitch)
    {
        // A filter centred on the pitch, as the presets make them.
        foreach (int half in new[] { 13, 125, 250 })
        {
            if (pitch - half < 0) continue;   // not a filter the engine makes: it stops at 0
            var live = (pitch - half, pitch + half);
            var stored = CwPitchFilters.ToReference(RxMode.CWU, live.Item1, live.Item2, pitch);
            Assert.Equal((600 - half, 600 + half), stored);
            Assert.Equal(live, CwPitchFilters.FromReference(RxMode.CWU, stored.low, stored.high, pitch));
        }
    }

    [Fact]
    public void ThePresetTablesAreCentredOnThePitch()
    {
        var at600 = FilterPresets.DefaultsForMode(RxMode.CWU);
        Assert.Equal((475, 725), (at600.Single(e => e.SlotName == "F6").LowHz, at600.Single(e => e.SlotName == "F6").HighHz));
        Assert.Equal((100, 1100), (at600[0].LowHz, at600[0].HighHz));

        CwPitch.Set(450);
        var cwu = FilterPresets.DefaultsForMode(RxMode.CWU);
        var cwl = FilterPresets.DefaultsForMode(RxMode.CWL);
        Assert.Equal((325, 575), (cwu.Single(e => e.SlotName == "F6").LowHz, cwu.Single(e => e.SlotName == "F6").HighHz));
        Assert.Equal((-575, -325), (cwl.Single(e => e.SlotName == "F6").LowHz, cwl.Single(e => e.SlotName == "F6").HighHz));
        // 1 kHz wide at 450 would start at -50.
        Assert.Equal((0, 950), (cwu[0].LowHz, cwu[0].HighHz));
        Assert.All(cwu, e => Assert.True(e.LowHz >= 0 && e.HighHz > e.LowHz));
        Assert.All(cwl, e => Assert.True(e.HighHz <= 0 && e.HighHz > e.LowHz));
    }

    [Fact]
    public void ThePitchIsKeptInRange()
    {
        CwPitch.Set(50);
        Assert.Equal(CwPitch.MinHz, CwPitch.Hz);
        CwPitch.Set(5000);
        Assert.Equal(CwPitch.MaxHz, CwPitch.Hz);
    }

    // ---- the radio -------------------------------------------------------

    [Fact]
    public void AtTheDefaultNothingHasChanged()
    {
        var radio = Radio();
        radio.SetVfo(7_030_000);
        var s = radio.SetMode(RxMode.CWU);
        Assert.Equal(600, s.CwPitchHz);
        Assert.Equal(s.VfoHz - 600, s.RadioLoHz);
        Assert.Equal((475, 725), (s.FilterLowHz, s.FilterHighHz));
    }

    [Fact]
    public void ChangingThePitchMovesTheLoAndTheFilterButNotTheDial()
    {
        var radio = Radio();
        radio.SetVfo(7_030_000);
        var before = radio.SetMode(RxMode.CWU);
        long dial = before.VfoHz;

        var s = radio.SetCwPitch(500);

        Assert.Equal(500, s.CwPitchHz);
        Assert.Equal(dial, s.VfoHz);
        Assert.Equal(dial - 500, s.RadioLoHz);
        Assert.Equal(CwOffset.EffectiveLoHz(s), s.RadioLoHz);
        Assert.Equal(500, Centre(s));
        Assert.Equal(Width(before), Width(s));
        Assert.Equal((375, 625), (s.TxFilterLowHz, s.TxFilterHighHz));
    }

    [Fact]
    public void InCwlTheLoGoesTheOtherWay()
    {
        var radio = Radio();
        radio.SetVfo(3_530_000);
        var before = radio.SetMode(RxMode.CWL);
        long dial = before.VfoHz;
        Assert.Equal(dial + 600, before.RadioLoHz);

        var s = radio.SetCwPitch(750);

        Assert.Equal(dial, s.VfoHz);
        Assert.Equal(dial + 750, s.RadioLoHz);
        Assert.Equal(-750, Centre(s));
        Assert.True(s.FilterHighHz < 0);
    }

    [Fact]
    public void TheKeyerSettingsCarryThePitch()
    {
        // The route the app's pitch control arrives by.
        var radio = Radio();
        radio.SetVfo(7_030_000);
        radio.SetMode(RxMode.CWU);
        radio.SetCwKeyerConfig(20, CwKeyerMode.IambicB, 440, -20, breakIn: true, hangMs: 250, weight: 50, paddleReverse: false);
        var s = radio.Snapshot();
        Assert.Equal(440, s.CwPitchHz);
        Assert.Equal(s.VfoHz - 440, s.RadioLoHz);
        Assert.Equal(440, Centre(s));
    }

    [Fact]
    public void AModeChangeUsesTheNewPitch()
    {
        var radio = Radio();
        radio.SetVfo(7_030_000);
        radio.SetMode(RxMode.USB);
        radio.SetCwPitch(500);
        long usbDial = radio.Snapshot().VfoHz;

        // USB to CWU: the LO stays, the dial takes up the pitch.
        var cw = radio.SetMode(RxMode.CWU);
        Assert.Equal(usbDial + 500, cw.VfoHz);
        Assert.Equal(usbDial, cw.RadioLoHz);
        // The remembered CW filter moved with the pitch while we were in USB.
        Assert.Equal(500, Centre(cw));

        var usb = radio.SetMode(RxMode.USB);
        Assert.Equal(usbDial, usb.VfoHz);
        Assert.Equal((100, 2850), (usb.FilterLowHz, usb.FilterHighHz));
    }

    [Fact]
    public void OutsideCwOnlyThePitchChanges()
    {
        var radio = Radio();
        radio.SetVfo(14_200_000);
        var before = radio.SetMode(RxMode.USB);
        var s = radio.SetCwPitch(700);
        Assert.Equal(700, s.CwPitchHz);
        Assert.Equal(before.VfoHz, s.VfoHz);
        Assert.Equal(before.RadioLoHz, s.RadioLoHz);
        Assert.Equal((before.FilterLowHz, before.FilterHighHz), (s.FilterLowHz, s.FilterHighHz));
        Assert.Equal((before.TxFilterLowHz, before.TxFilterHighHz), (s.TxFilterLowHz, s.TxFilterHighHz));
    }

    [Fact]
    public void AFrozenLoStaysWhereItIs()
    {
        var radio = Radio();
        radio.SetVfo(7_030_000);
        radio.SetMode(RxMode.CWU);
        var frozen = radio.SetCtunEnabled(true);

        var s = radio.SetCwPitch(500);

        Assert.Equal(frozen.RadioLoHz, s.RadioLoHz);
        Assert.Equal(frozen.VfoHz, s.VfoHz);
        Assert.Equal(500, Centre(s));
    }

    [Fact]
    public void TheSecondReceiverFollowsToo()
    {
        var radio = Radio();
        radio.SetVfo(7_030_000);
        radio.SetMode(RxMode.USB);
        radio.SetRx2(new Rx2SetRequest(Enabled: true));
        var b = radio.SetMode(RxMode.CWU, TxVfo.B).Rx2();
        Assert.Equal(600, (b.FilterLowHz + b.FilterHighHz) / 2);

        var after = radio.SetCwPitch(800).Rx2();

        Assert.Equal(b.VfoHz, after.VfoHz);
        Assert.Equal(800, (after.FilterLowHz + after.FilterHighHz) / 2);
        Assert.Equal(b.FilterHighHz - b.FilterLowHz, after.FilterHighHz - after.FilterLowHz);
    }

    [Fact]
    public void SettingTheSamePitchAgainDoesNothing()
    {
        var radio = Radio();
        radio.SetVfo(7_030_000);
        radio.SetMode(RxMode.CWU);
        var a = radio.SetCwPitch(500);
        int changes = 0;
        radio.StateChanged += _ => changes++;
        var b = radio.SetCwPitch(500);
        Assert.Equal(0, changes);
        Assert.Equal((a.FilterLowHz, a.FilterHighHz, a.RadioLoHz), (b.FilterLowHz, b.FilterHighHz, b.RadioLoHz));
    }

    // ---- what is on disk -------------------------------------------------

    [Fact]
    public void StoredFiltersStayAtTheReferenceAndComeBackAtThePitch()
    {
        string statePath = Path.Combine(_dir, "state.db");
        string cwPath = Path.Combine(_dir, "cw.db");

        long dial;
        using (var state = new RadioStateStore(NullLogger<RadioStateStore>.Instance, statePath))
        using (var cw = new CwSettingsStore(NullLogger<CwSettingsStore>.Instance, cwPath))
        {
            cw.Write(new CwSettingsSetRequest(SidetoneHz: 500));
            using var radio = new RadioService(
                NullLoggerFactory.Instance,
                Open(new DspSettingsStore(NullLogger<DspSettingsStore>.Instance, Path.Combine(_dir, "dsp-a.db"))),
                Open(new PaSettingsStore(NullLogger<PaSettingsStore>.Instance, Path.Combine(_dir, "pa-a.db"))),
                radioStateStore: state, cwSettingsStore: cw);
            Assert.Equal(500, radio.Snapshot().CwPitchHz);
            radio.SetVfo(7_030_000);
            var s = radio.SetMode(RxMode.CWU);
            dial = s.VfoHz;
            Assert.Equal((375, 625), (s.FilterLowHz, s.FilterHighHz));
            radio.Dispose();   // flushes

            // On disk as a 600 Hz pitch would have it: what an older build wrote and reads.
            var row = state.Get()!;
            Assert.Equal((475, 725), (row.FilterLowHz, row.FilterHighHz));
            Assert.Equal((475, 725), (row.CwFilterLoAbs, row.CwFilterHiAbs));
            Assert.Equal((475, 725), (row.CwTxFilterLoAbs, row.CwTxFilterHiAbs));
        }

        // The same files, the same pitch: back where it was.
        using (var state = new RadioStateStore(NullLogger<RadioStateStore>.Instance, statePath))
        using (var cw = new CwSettingsStore(NullLogger<CwSettingsStore>.Instance, cwPath))
        {
            using var radio = new RadioService(
                NullLoggerFactory.Instance,
                Open(new DspSettingsStore(NullLogger<DspSettingsStore>.Instance, Path.Combine(_dir, "dsp-b.db"))),
                Open(new PaSettingsStore(NullLogger<PaSettingsStore>.Instance, Path.Combine(_dir, "pa-b.db"))),
                radioStateStore: state, cwSettingsStore: cw);
            var s = radio.Snapshot();
            Assert.Equal(RxMode.CWU, s.Mode);
            Assert.Equal(dial, s.VfoHz);
            Assert.Equal(dial - 500, s.RadioLoHz);
            Assert.Equal((375, 625), (s.FilterLowHz, s.FilterHighHz));
            Assert.Equal((375, 625), (s.TxFilterLowHz, s.TxFilterHighHz));
        }

        // The same filter file with the pitch put back to 600 (as if the two had fallen out of
        // step): the filter is still centred on the pitch.
        using (var state = new RadioStateStore(NullLogger<RadioStateStore>.Instance, statePath))
        using (var cw = new CwSettingsStore(NullLogger<CwSettingsStore>.Instance, cwPath))
        {
            cw.Write(new CwSettingsSetRequest(SidetoneHz: 600));
            using var radio = new RadioService(
                NullLoggerFactory.Instance,
                Open(new DspSettingsStore(NullLogger<DspSettingsStore>.Instance, Path.Combine(_dir, "dsp-c.db"))),
                Open(new PaSettingsStore(NullLogger<PaSettingsStore>.Instance, Path.Combine(_dir, "pa-c.db"))),
                radioStateStore: state, cwSettingsStore: cw);
            var s = radio.Snapshot();
            Assert.Equal(dial - 600, s.RadioLoHz);
            Assert.Equal((475, 725), (s.FilterLowHz, s.FilterHighHz));
        }
    }
}
