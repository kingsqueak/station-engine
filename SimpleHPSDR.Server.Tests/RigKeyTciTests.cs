// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using SimpleHPSDR.Contracts;

namespace SimpleHPSDR.Server.Tests;

// Keying the rig from the app (step 7) through a TCI server, against the fake 590Ctrl: trx:0,true; (or
// trx:0,true,tci; for the rig's data input) and trx:0,false;, and nothing else.
public sealed partial class RigLinkTciTests
{
    private TxService _tx = null!;
    private readonly List<(bool Keyed, string? Why)> _keyEvents = [];
    private bool _keyingOn;

    private Task KeyLinked()
    {
        _keyingOn = true;
        return Linked(new RigLinkSettingsChange { KeyRig = true });
    }

    private string? LastDrop { get { lock (_keyEvents) return _keyEvents.LastOrDefault(e => !e.Keyed).Why; } }

    [Fact]
    public async Task KeyingIsOffUntilTheOperatorSwitchesItOn()
    {
        await Linked();
        Assert.False(_radio.Snapshot().RigKeyAvailable);
        Assert.False(_tx.TrySetMox(true, out string? error));
        Assert.Equal(RigLinkService.KeyingOff, error);
        await Task.Delay(300);
        Assert.Empty(Fake.KeyingCommands);
    }

    [Fact]
    public async Task MoxKeysTheRigAndUnkeysIt()
    {
        await KeyLinked();
        Assert.True(await Eventually(() => _radio.Snapshot().RigKeyAvailable, 1000));
        Assert.True(_tx.TrySetMox(true, out string? error), error);
        Assert.True(_dsp.RigTransmitMute);
        Assert.True(await Eventually(() => Fake.Transmitting, 500));
        Assert.Equal(["trx:0,true;"], Fake.KeyingCommands);
        Assert.True(await Eventually(() => _radio.Snapshot() is { RigTransmitting: true, RigKeyed: true }, 500));

        _radio.SetVfo(14_222_000);              // tuning the app during the over
        await Task.Delay(600);
        Assert.Equal(14_195_000, Fake.Vfo);

        Assert.True(_tx.TrySetMox(false, out _));
        Assert.True(await Eventually(() => !Fake.Transmitting, 300));
        Assert.Equal(["trx:0,true;", "trx:0,false;"], Fake.KeyingCommands);
        Assert.True(await Eventually(() => !_radio.Snapshot().RigTransmitting, 1000));
        Assert.True(await Eventually(() => !_dsp.RigTransmitMute, 1500));
        Assert.True(await Eventually(() => Fake.Vfo == 14_222_000));
        Assert.Null(LastDrop);
    }

    [Fact]
    public async Task InADataModeTheServerIsAskedForTheDataInput()
    {
        Fake.Preset(14_074_000, "digu");
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, MoxSource.Tci, out _));
        Assert.True(await Eventually(() => Fake.Transmitting, 500));
        Assert.Equal(["trx:0,true,tci;"], Fake.KeyingCommands);
        Assert.True(_tx.TrySetMox(false, MoxSource.Tci, out _));
        Assert.True(await Eventually(() => !Fake.Transmitting, 300));
    }

    [Fact]
    public async Task TheTimeOutUnkeysTheRig()
    {
        RigLinkSettings.KeyTimeoutMsForTest = 1000;
        try
        {
            await KeyLinked();
            Assert.True(_tx.TrySetMox(true, out _));
            Assert.True(await Eventually(() => Fake.Transmitting, 500));
            Assert.True(await Eventually(() => !Fake.Transmitting, 2500));
            Assert.True(await Eventually(() => !_radio.Snapshot().RigKeyed, 500));
            Assert.Contains("time-out", LastDrop);
        }
        finally { RigLinkSettings.KeyTimeoutMsForTest = null; }
    }

    [Fact]
    public async Task DisconnectingTheReceiverUnkeysTheRig()
    {
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => Fake.Transmitting, 500));
        await _dsp.DisconnectIqSourceAsync(CancellationToken.None);
        Assert.True(await Eventually(() => !Fake.Transmitting, 2000));
        Assert.Equal("trx:0,false;", Fake.KeyingCommands[^1]);
        Assert.False(_radio.Snapshot().RigKeyed);
    }

    [Fact]
    public async Task AServersRadioStoppingEndsTheOver()
    {
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => Fake.Transmitting, 500));
        Fake.StopRadio();
        Assert.True(await Eventually(() => !_radio.Snapshot().RigKeyed, 1500));
        Assert.True(await Eventually(() => Fake.KeyingCommands.Contains("trx:0,false;"), 1000));   // told all the same
        Fake.Key(false);
    }

    [Fact]
    public async Task ARigThatDoesNotKeyIsLetGoOf()
    {
        await KeyLinked();
        Fake.DeafKey = true;
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => !_radio.Snapshot().RigKeyed, 3000));
        Assert.Contains("did not go to transmit", LastDrop);
        Assert.Equal("trx:0,false;", Fake.KeyingCommands[^1]);
    }

    [Fact]
    public async Task ARigThatGoesBackToReceiveByItselfEndsTheOver()
    {
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => _radio.Snapshot().RigTransmitting && Fake.Transmitting, 500));
        await Task.Delay(300);
        Fake.Key(false);
        Assert.True(await Eventually(() => !_radio.Snapshot().RigKeyed, 1500));
        Assert.Contains("by itself", LastDrop);
    }

    [Fact]
    public async Task AServerGoingAwayInAnOverKeyedHereEndsItAndIsToldWhenItIsBack()
    {
        await KeyLinked();
        Assert.True(_tx.TrySetMox(true, out _));
        Assert.True(await Eventually(() => Fake.Transmitting, 500));
        Fake.DropClients();
        Assert.True(await Eventually(() => !_radio.Snapshot().RigKeyed, 1500));
        Assert.True(await Eventually(() => !_dsp.RigTransmitMute, 1500));
        Assert.True(await Eventually(() => _rig.Status().State == "connected", 8000), _rig.Status().Message);
        // The unkey that could not be sent as the connection broke is the first thing said on the new one.
        Assert.True(await Eventually(() => Fake.KeyingCommands[^1] == "trx:0,false;", 1500), string.Join(" ", Fake.KeyingCommands));
        await Task.Delay(300);
        Assert.False(Fake.Transmitting);
        Assert.DoesNotContain("trx:0,true;", Fake.KeyingCommands.Skip(1));     // never keyed again by itself
    }

    [Fact]
    public void OnlyTrxForReceiverZeroIsAKeyCommand()
    {
        Assert.True(TciRigLink.IsKeyCommand("trx:0,true;"));
        Assert.True(TciRigLink.IsKeyCommand("trx:0,true,tci;"));
        Assert.True(TciRigLink.IsKeyCommand("trx:0,false;"));
        Assert.False(TciRigLink.IsKeyCommand("tune:0,true;"));
        Assert.False(TciRigLink.IsKeyCommand("trx:1,true;"));
        Assert.False(TciRigLink.IsKeyCommand("cw_macros:0,cq;"));
        Assert.False(TciRigLink.IsAllowed("trx:0,true;"));          // never from the following path
        Assert.False(TciRigLink.IsAllowed("tune:0,true;"));
    }
}
