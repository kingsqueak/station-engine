// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Diagnostics;
using SimpleHPSDR.Contracts;
using SimpleHPSDR.Dsp;
using SimpleHPSDR.Dsp.Wdsp;
using SimpleHPSDR.IqSources;
using SimpleHPSDR.IqSources.Rtl;
using SimpleHPSDR.IqSources.SdrPlay;

namespace SimpleHPSDR.Server;

// A USB receiver (SimpleHPSDR.IqSources) as the connected radio: the third attach path,
// beside Protocol 1 (OnRadioConnected) and Protocol 2 (ConnectP2Async). Everything here
// runs only while such a receiver is connected or being connected; the P1 and P2 sinks
// and their clients are not touched.
//
// The receiver delivers samples in bursts on its own thread. They go into a PacedIqBuffer,
// whose thread hands them out evenly: that thread is the DSP thread for this radio, as the
// protocol client's receive thread is for the others.
public partial class DspPipelineService
{
    private IIqSource? _iqSource;
    private PacedIqBuffer? _iqPace;
    private IqSourceTuner? _iqTuner;
    private IqBlockHandler? _iqSamplesHandler;
    private Action<string>? _iqFailedHandler;
    private long _iqGeneration;
    private long _lastSentIqLoHz = long.MinValue;
    private long _iqDroppedSamples, _iqDropEvents, _iqLastHealthLogMs;
    private Func<string, IIqSource?>? _iqSourceFactoryForTest;

    /// <summary>The USB receiver connected now, or null.</summary>
    public IIqSource? ActiveIqSource => _iqSource;

    // The analog rig beside the receiver is keyed, as the rig link reports it. The receiver hears the
    // transmission at full scale on the shared antenna feed: its audio is silenced (read in the audio
    // mix) and its automatic gain is held, so an over does not leave it turned down afterwards.
    private volatile bool _rigTransmitMute;

    /// <summary>Called by RigLinkService when the rig's transmit state changes, and with both false when
    /// its link stops. <paramref name="mute"/> silences the receiver's audio; <paramref name="holdGain"/>
    /// freezes its automatic gain.</summary>
    internal void SetRigTransmitting(bool mute, bool holdGain)
    {
        _rigTransmitMute = mute;
        if (_iqSource is { } source)
        {
            try { source.HoldGain = holdGain; }
            catch (Exception ex) { _log.LogDebug(ex, "dsp.pipeline usb hold gain threw"); }
        }
    }

    /// <summary>True while the receiver's audio is silenced for the rig's transmission.</summary>
    internal bool RigTransmitMute => _rigTransmitMute;

    /// <summary>Samples the connected USB receiver's stream has lost since it was connected.</summary>
    public long IqSourceDroppedSamples => Interlocked.Read(ref _iqDroppedSamples);

    /// <summary>The paced buffer's state for diagnostics: fill, underruns, samples thrown away.</summary>
    public (double FillMs, long Underruns, long OverflowSamples, double RateTrim)? IqSourcePacing =>
        _iqPace is { } p ? (p.FillMs, p.Underruns, p.OverflowSamples, p.RateTrim) : null;

    /// <summary>Test seam: make the source for a family ("SDRplay", "Test") here instead of the real one.
    /// Returning null falls through to the real one.</summary>
    internal void SetIqSourceFactoryForTest(Func<string, IIqSource?>? factory) => _iqSourceFactoryForTest = factory;

    /// <summary>Change the RSP driver. Refused while an RSP is connected; another radio may be.</summary>
    /// <exception cref="InvalidOperationException">An RSP is connected, or the driver in use does not let go.</exception>
    internal async Task ChangeRspDriverAsync(RspDriver driver, CancellationToken ct)
    {
        await _radio.RadioLifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_iqSource is SdrPlaySource) throw new InvalidOperationException("Disconnect the receiver first, then change its driver.");
            await Task.Run(() => RspDrivers.Use(driver), CancellationToken.None).ConfigureAwait(false);
        }
        finally { _radio.RadioLifecycleGate.Release(); }
    }

    private IIqSource CreateIqSource(string family)
    {
        if (_iqSourceFactoryForTest?.Invoke(family) is { } made) return made;
        if (string.Equals(family, SdrPlaySource.FamilyName, StringComparison.OrdinalIgnoreCase))
            return new SdrPlaySource(_loggerFactory.CreateLogger<SdrPlaySource>());
        if (string.Equals(family, RtlSdrSource.FamilyName, StringComparison.OrdinalIgnoreCase))
            return new RtlSdrSource(_loggerFactory.CreateLogger<RtlSdrSource>());
        if (string.Equals(family, RtlTcpSource.FamilyName, StringComparison.OrdinalIgnoreCase))
            return new RtlTcpSource(_loggerFactory.CreateLogger<RtlTcpSource>());
        if (string.Equals(family, ToneIqSource.FamilyName, StringComparison.OrdinalIgnoreCase))
            return new ToneIqSource();
        throw new InvalidOperationException($"No USB receiver of the kind '{family}' is known.");
    }

    /// <summary>
    /// Connect a USB receiver by serial number and make it the radio. Returns the sample rate in use.
    /// Throws <see cref="InvalidOperationException"/> when another radio is connected, or the receiver
    /// is missing, in use by another program, or its software is not installed.
    /// </summary>
    public async Task<int> ConnectIqSourceAsync(
        string family, string serial, int sampleRateHz, CancellationToken ct, bool zeroIf = false, string? antenna = null,
        UsbReceiverSettings? settings = null)
    {
        _radio.NotifyOperatorConnectionAction();
        await _radio.RadioLifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _radio.DisconnectSupersededP1AutomaticRetryAsync().ConfigureAwait(false);
            if (_iqSource is { } current)
            {
                if (string.Equals(current.Radio?.Serial, serial, StringComparison.OrdinalIgnoreCase))
                    return Volatile.Read(ref _sampleRateHz);
                throw new InvalidOperationException("Already connected (USB). Disconnect first.");
            }
            if (_p2Client is not null) throw new InvalidOperationException("Already connected (P2). Disconnect first.");
            if (_radio.ActiveClient is not null) throw new InvalidOperationException("Already connected (P1). Disconnect first.");

            int rateHz = RadioService.ResolveIqSourceSampleRateHz(sampleRateHz);
            var source = CreateIqSource(family);
            try
            {
                source.Serial = serial;
                source.OnlyThisRadio = true;
                // The operator's saved gain, notch, bias T and ppm, before the start (nothing is sent until then).
                if (settings is not null) UsbReceiverControl.Apply(source, settings);
                if (source is SdrPlaySource rsp) rsp.LowIf = !zeroIf;
                // Before the start: the receiver opens on this socket (one it does not have falls back to its first).
                if (!string.IsNullOrWhiteSpace(antenna))
                    source.Antenna = UsbReceiverControl.AntennaName(antenna);
                long centreHz = _radio.ToHardwareFrequencyHz(_radio.Snapshot().RadioLoHz);
                // The vendor's API blocks while it opens the radio: not on a request thread's time.
                await Task.Run(() => source.Start(rateHz, centreHz), ct).ConfigureAwait(false);

                var newEngine = OpenIqSourceEngine(rateHz, out int newChannelId);
                IDspEngine? old;
                int oldChannel;
                lock (_engineLock)
                {
                    old = _engine;
                    oldChannel = _channelId;
                    PublishPrimaryEngineLocked(newEngine, newChannelId);
                    ResetSecondaryRxChannels();
                    Volatile.Write(ref _sampleRateHz, rateHz);
                }
                TeardownEngine(old, oldChannel);
                _log.LogInformation("dsp.pipeline usb engine={Engine} rate={Rate} radio={Radio}",
                    newEngine.GetType().Name, rateHz, source.Description);
                RaiseEngineChanged(newEngine);

                long generation = Interlocked.Increment(ref _iqGeneration);
                Interlocked.Exchange(ref _iqDroppedSamples, 0);
                Interlocked.Exchange(ref _iqDropEvents, 0);
                _iqSource = source;
                _lastSentIqLoHz = centreHz;
                _iqTuner = new IqSourceTuner(source, _log);
                _iqFailedHandler = why => OnIqSourceFailed(source, generation, why);
                source.Failed += _iqFailedHandler;
                StartIqSourceFlow(source, rateHz);
                // As after a P1 or P2 connect: the new engine starts at its defaults.
                _psResyncRequired = true;
                _appliedTxMonitorEnabled = false;
                _radio.MarkIqSourceConnected(
                    RadioService.IqSourceEndpointPrefix + (source.Radio?.Serial ?? serial), rateHz, source.Description,
                    (long)source.MaxFrequencyHz);
                // The operator may have tuned while the radio was opening.
                PushIqSourceCentre(_radio.ToHardwareFrequencyHz(_radio.Snapshot().RadioLoHz));
                return rateHz;
            }
            catch
            {
                if (ReferenceEquals(_iqSource, source))
                    await DisconnectIqSourceCoreAsync(CancellationToken.None).ConfigureAwait(false);
                else
                    await Task.Run(() => { try { source.Dispose(); } catch { } }).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _radio.RadioLifecycleGate.Release();
        }
    }

    private IDspEngine OpenIqSourceEngine(int rateHz, out int channelId)
    {
        try
        {
            var wdsp = new WdspDspEngine(_loggerFactory.CreateLogger<WdspDspEngine>(), Volatile.Read(ref _rxAnalyzerFftSize));
            channelId = wdsp.OpenChannel(rateHz, _panadapterWidth);
            // There is no transmitter, but the TX channel is opened as for a P1 radio: the mic
            // meters, the TX monitor and the TX display read it, and keying is refused upstream.
            SeedTxDisplayConfig(wdsp);
            wdsp.OpenTxChannel(outputRateHz: 48_000);
            try { ApplyStateToNewChannel(wdsp, channelId); }
            catch (EntryPointNotFoundException ex)
            {
                _log.LogWarning(ex, "dsp.pipeline usb wdsp missing entry point - partial config applied");
            }
            return wdsp;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "dsp.pipeline usb wdsp open failed, falling back to synthetic engine");
            var synth = new SyntheticDspEngine();
            channelId = synth.OpenChannel(rateHz, _panadapterWidth);
            try { ApplyStateToNewChannel(synth, channelId); }
            catch (EntryPointNotFoundException) { }
            return synth;
        }
    }

    // The source is running at rateHz: buffer its samples and start handing them to the sink.
    private void StartIqSourceFlow(IIqSource source, int rateHz)
    {
        var pace = new PacedIqBuffer(rateHz, block => OnIqSourceBlock(block, rateHz));
        _iqPace = pace;
        double[] swapped = [];
        _iqSamplesHandler = (ReadOnlySpan<double> iq, in IqBlockInfo info) =>
        {
            if (info.Dropped > 0)
            {
                Interlocked.Add(ref _iqDroppedSamples, info.Dropped);
                Interlocked.Increment(ref _iqDropEvents);
            }
            // The HPSDR radios' frames carry the spectrum the other way round from the usual I/Q
            // convention, and the channels, the display and the IQ tap are set up for that. A USB
            // receiver gives the usual order, which they would show mirrored about the centre (found
            // 2026-12-13: WWV on 10 MHz at twice the centre less 10 MHz). Swap I and Q to match.
            // On the radio's thread, which is the only one that calls this, so one buffer will do.
            if (swapped.Length < iq.Length) swapped = new double[iq.Length];
            for (int k = 0; k + 1 < iq.Length; k += 2)
            {
                swapped[k] = iq[k + 1];
                swapped[k + 1] = iq[k];
            }
            pace.Write(swapped.AsSpan(0, iq.Length & ~1));
        };
        source.Samples += _iqSamplesHandler;
        // As AttachRxSinkP1: a fresh tick clock, then the sink is the DSP thread.
        Volatile.Write(ref _lastTickStopwatchTicks, 0);
        Volatile.Write(ref _lastInlineTickStopwatchTicks, 0);
        Volatile.Write(ref _inlineTickDeadlineStopwatchTicks, 0);
        Volatile.Write(ref _inlineDisplayDeadlineStopwatchTicks, 0);
        _rxSinkAttached = true;
        pace.Start();
        _log.LogInformation("dsp.pipeline rx-sink attached protocol=usb rate={Rate} buffer={Ms}ms", rateHz, pace.TargetMs);
    }

    // Stop the hand-out. On return the sink is no longer being called and the timer drives Tick.
    private void StopIqSourceFlow(IIqSource source)
    {
        if (_iqSamplesHandler is { } handler) source.Samples -= handler;
        _iqSamplesHandler = null;
        var pace = _iqPace;
        _iqPace = null;
        _rxSinkAttached = false;
        if (pace is not null)
        {
            pace.Stop();
            _log.LogInformation(
                "dsp.pipeline rx-sink detached protocol=usb underruns={Under} thrownAway={Over} lost={Lost}",
                pace.Underruns, pace.OverflowSamples, Interlocked.Read(ref _iqDroppedSamples));
        }
    }

    // ---- the sink ---------------------------------------------------------------------------
    // Called on the paced buffer's thread, about 750 times a second. The same shape as the
    // Protocol 1 sink: commands, feed RX1 (and RX2 inside the same span), the IQ tap, the tick.
    private void OnIqSourceBlock(ReadOnlyMemory<double> block, int sampleRateHz)
    {
        DrainDspCommands();
        var engine = Volatile.Read(ref _engine);
        if (engine is not null)
        {
            var iq = block.Span;
            int channel = Volatile.Read(ref _channelId);
            LogRxIqRms(0, iq, ref _rx1IqRmsLogMs);
            if (Volatile.Read(ref _retuneProbeActive) != 0) NoteRetuneProbe(iq, sampleRateHz);
            FeedProtocol1Iq(engine, channel, Volatile.Read(ref _secondaryRx[1].ChannelId), iq);
            RxIqAvailable?.Invoke(0, sampleRateHz, block);
        }
        MaybeTickInline();
        LogIqSourceHealth();
    }

    // Once a minute while anything has gone wrong: lost samples, the buffer running dry or over.
    private long _iqLoggedTrouble;
    private void LogIqSourceHealth()
    {
        long now = Environment.TickCount64;
        if (now - _iqLastHealthLogMs < 60_000) return;
        _iqLastHealthLogMs = now;
        var pace = _iqPace;
        if (pace is null) return;
        long trouble = Interlocked.Read(ref _iqDroppedSamples) + pace.Underruns + pace.OverflowSamples;
        if (trouble == _iqLoggedTrouble) return;
        _iqLoggedTrouble = trouble;
        _log.LogWarning(
            "dsp.pipeline usb stream lost={Lost} in {Events} gaps, buffer underruns={Under} thrownAway={Over} fill={Fill:F0}ms trim={Trim:F4}",
            Interlocked.Read(ref _iqDroppedSamples), Interlocked.Read(ref _iqDropEvents),
            pace.Underruns, pace.OverflowSamples, pace.FillMs, pace.RateTrim);
    }

    // ---- tuning -----------------------------------------------------------------------------
    // Called from OnRadioStateChanged (under the engine lock) beside the Protocol 2 push: the
    // receiver's centre follows RadioLoHz. The vendor call is made on the tuner's own thread.
    private void PushIqSourceCentre(long loHw)
    {
        var tuner = _iqTuner;
        if (tuner is null || loHw == _lastSentIqLoHz || loHw <= 0) return;
        _lastSentIqLoHz = loHw;
        tuner.Request(loHw);
    }

    // The last centre asked for wins; a retune in flight is never queued behind.
    private sealed class IqSourceTuner : IDisposable
    {
        private readonly IIqSource _source;
        private readonly ILogger _log;
        private readonly AutoResetEvent _signal = new(false);
        private readonly Thread _thread;
        private long _wanted = long.MinValue;
        private volatile bool _stop;

        public IqSourceTuner(IIqSource source, ILogger log)
        {
            _source = source;
            _log = log;
            _thread = new Thread(Run) { IsBackground = true, Name = "iq-tune" };
            _thread.Start();
        }

        public void Request(long hz)
        {
            Interlocked.Exchange(ref _wanted, hz);
            _signal.Set();
        }

        private void Run()
        {
            long done = long.MinValue;
            while (true)
            {
                _signal.WaitOne();
                if (_stop) return;
                long hz = Interlocked.Read(ref _wanted);
                if (hz == done) continue;
                done = hz;
                try { _source.Tune(hz); }
                catch (Exception ex) { _log.LogWarning(ex, "dsp.pipeline usb retune to {Hz} failed", hz); }
            }
        }

        public void Dispose()
        {
            _stop = true;
            _signal.Set();
            if (Thread.CurrentThread != _thread) _thread.Join(2000);
        }
    }

    // ---- sample rate ------------------------------------------------------------------------
    // Called from OnRadioSampleRateChanged when a USB receiver is the radio. The receiver is
    // stopped, the RX channel re-rated in place (as RerateRxChannelForP2 does, for the same
    // reasons) and the receiver started again at the new rate: a gap of about a second.
    private async Task RerateIqSourceAsync(int rateHz)
    {
        await _radio.RadioLifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var source = _iqSource;
            if (source is null) return;
            rateHz = RadioService.ResolveIqSourceSampleRateHz(rateHz);
            if (source.IsRunning && source.SampleRateHz == rateHz && Volatile.Read(ref _sampleRateHz) == rateHz) return;
            StopIqSourceFlow(source);
            await Task.Run(source.StopForRestart).ConfigureAwait(false);

            // On the DSP thread, which is the timer now that the sink is stopped. If the service
            // is not running (tests), nothing drains the queue: do it here after a short wait.
            int ran = 0;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Rerate()
            {
                if (Interlocked.Exchange(ref ran, 1) != 0) return;
                try { RerateRxChannelForIqSource(rateHz); }
                finally { done.TrySetResult(); }
            }
            PostDspCommand(Rerate);
            if (await Task.WhenAny(done.Task, Task.Delay(1000)).ConfigureAwait(false) != done.Task) Rerate();
            await done.Task.ConfigureAwait(false);

            long centreHz = _radio.ToHardwareFrequencyHz(_radio.Snapshot().RadioLoHz);
            try
            {
                await Task.Run(() => source.Start(rateHz, centreHz)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "dsp.pipeline usb restart at {Rate} failed; disconnecting", rateHz);
                await DisconnectIqSourceCoreAsync(CancellationToken.None).ConfigureAwait(false);
                return;
            }
            _lastSentIqLoHz = centreHz;
            StartIqSourceFlow(source, rateHz);
        }
        finally
        {
            _radio.RadioLifecycleGate.Release();
        }
    }

    // RerateRxChannelForP2Locked without the Protocol 2 client: close the receiver channels,
    // open RX1 at the new rate on the same engine, apply the state, reopen the secondaries.
    private void RerateRxChannelForIqSource(int rateHz)
    {
        IDspEngine? engine;
        lock (_engineLock)
        {
            engine = Volatile.Read(ref _engine);
            if (engine is null) return;
            int oldChannel = Volatile.Read(ref _channelId);
            try
            {
                for (int i = 1; i < MaxReceivers; i++)
                {
                    int sc = Volatile.Read(ref _secondaryRx[i].ChannelId);
                    if (sc < 0) continue;
                    Volatile.Write(ref _secondaryRx[i].ChannelId, -1);
                    _secondaryRx[i].ResetAppliedState();
                    try { engine.CloseChannel(sc); } catch { /* best-effort */ }
                }
                engine.CloseChannel(oldChannel);
                int newChannel = engine.OpenChannel(rateHz, _panadapterWidth);
                try { ApplyStateToNewChannel(engine, newChannel); }
                catch (EntryPointNotFoundException ex)
                {
                    _log.LogWarning(ex, "dsp.pipeline usb re-rate missing entry point - partial config applied");
                }
                Volatile.Write(ref _channelId, newChannel);
                Volatile.Write(ref _sampleRateHz, rateHz);
                var state = _radio.Snapshot();
                for (int i = 1; i < MaxReceivers; i++)
                    _ = EnsureSecondaryRxChannel(engine, i, state);
                _log.LogInformation("dsp.pipeline usb re-rate channel={Ch} rate={Rate}", newChannel, rateHz);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "dsp.pipeline usb re-rate failed rate={Rate}", rateHz);
                return;
            }
        }
        ReconcileCwNoiseReductionAfterRerate(engine);
    }

    // ---- receiver controls --------------------------------------------------------------------

    /// <summary>The connected USB receiver's controls and state (GET /api/usb/receiver).</summary>
    public UsbReceiverStatus IqSourceStatus() => UsbReceiverControl.Status(_iqSource, IqSourceDroppedSamples);

    /// <summary>
    /// Change the connected USB receiver's settings. All take effect at once but the choice of zero or
    /// low IF, which restarts the receiver (a second or two without samples). Throws
    /// <see cref="InvalidOperationException"/> when no USB receiver is connected.
    /// </summary>
    public async Task<UsbReceiverStatus> UpdateIqSourceAsync(UsbReceiverSettings change, CancellationToken ct)
    {
        await _radio.RadioLifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var source = _iqSource ?? throw new InvalidOperationException("No USB receiver is connected.");
            // The vendor's calls can block for a while: not on a request thread's time, nor under a lock of ours.
            await Task.Run(() => UsbReceiverControl.Apply(source, change with { ZeroIf = null }), ct).ConfigureAwait(false);
            if (change.ZeroIf is bool zeroIf && source is SdrPlaySource rsp && rsp.LowIf == zeroIf)
                await RestartIqSourceCoreAsync(rsp, () => rsp.LowIf = !zeroIf, zeroIf ? "zero IF" : "low IF").ConfigureAwait(false);
            _log.LogInformation("dsp.pipeline usb receiver settings {Change}", change);
            return IqSourceStatus();
        }
        finally
        {
            _radio.RadioLifecycleGate.Release();
        }
    }

    // With RadioLifecycleGate held: stop the receiver, change what is read only at its start, start it
    // again at the same rate and centre. The DSP channel is left as it is: the rate does not change.
    private async Task RestartIqSourceCoreAsync(IIqSource source, Action changeWhileStopped, string why)
    {
        int rateHz = Volatile.Read(ref _sampleRateHz);
        StopIqSourceFlow(source);
        await Task.Run(source.StopForRestart).ConfigureAwait(false);
        changeWhileStopped();
        long centreHz = _radio.ToHardwareFrequencyHz(_radio.Snapshot().RadioLoHz);
        try
        {
            await Task.Run(() => source.Start(rateHz, centreHz)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "dsp.pipeline usb restart for {Why} failed; disconnecting", why);
            await DisconnectIqSourceCoreAsync(CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException($"The receiver did not start again: {ex.Message}", ex);
        }
        _lastSentIqLoHz = centreHz;
        StartIqSourceFlow(source, rateHz);
        _log.LogInformation("dsp.pipeline usb restarted for {Why}", why);
    }

    // What the S-meter adds to WDSP's reading for a USB receiver, in place of the HPSDR board's offset and
    // attenuator: the receiver's whole gain ahead of the samples comes off, so turning the LNA or the IF gain,
    // or either automatic loop moving it, leaves the reading where it was. The reference level is the same
    // for every SDRplay model in its own units (dB from the antenna to the converter): +10 dB brought an
    // RSPdx into line with a TS-590SG's S-meter on the same signal (Chris, 2026-12-13; 0 read about 10 dB
    // low). A receiver whose samples sit elsewhere against full scale (an RTL-SDR's 8-bit converter)
    // says by how much in MeterTrimDb. The operator's S-meter trim covers what is left.
    internal const double IqSourceMeterReferenceDb = 10.0;
    internal static double IqSourceMeterOffsetDb(IIqSource source) =>
        IqSourceMeterReferenceDb + source.MeterTrimDb - source.GainDb;

    // ---- disconnect -------------------------------------------------------------------------

    public async Task DisconnectIqSourceAsync(CancellationToken ct)
    {
        _radio.NotifyOperatorConnectionAction();
        await _radio.RadioLifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DisconnectIqSourceCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _radio.RadioLifecycleGate.Release();
        }
    }

    // With RadioLifecycleGate held. Also what RadioService's own disconnect paths call for a USB receiver.
    private async Task DisconnectIqSourceCoreAsync(CancellationToken ct)
    {
        var source = _iqSource;
        _iqSource = null;
        _rigTransmitMute = false;
        Interlocked.Increment(ref _iqGeneration);
        var tuner = _iqTuner;
        _iqTuner = null;
        _lastSentIqLoHz = long.MinValue;
        if (source is null)
        {
            // As for P2: an earlier partial failure must not leave the state saying connected.
            if (_radio.IsIqSourceActive) _radio.MarkIqSourceDisconnected();
            return;
        }
        if (_iqFailedHandler is { } failed) source.Failed -= failed;
        _iqFailedHandler = null;
        StopIqSourceFlow(source);
        tuner?.Dispose();
        await Task.Run(() =>
        {
            try { source.Stop(); } catch { }
            try { source.Dispose(); } catch { }
        }, CancellationToken.None).ConfigureAwait(false);

        var disconnectedEngine = CreateDisconnectedEngine(out int channelId);
        IDspEngine? old;
        int oldChannel;
        lock (_engineLock)
        {
            old = _engine;
            oldChannel = _channelId;
            PublishPrimaryEngineLocked(disconnectedEngine, channelId);
            ResetSecondaryRxChannels();
            Volatile.Write(ref _sampleRateHz, SyntheticSampleRateHz);
        }
        TeardownEngine(old, oldChannel);
        RaiseEngineChanged(disconnectedEngine);
        _psResyncRequired = true;
        _appliedTxMonitorEnabled = false;
        _radio.MarkIqSourceDisconnected();
        _log.LogInformation("dsp.pipeline usb disconnected, engine={Engine}", disconnectedEngine.GetType().Name);
    }

    // The receiver stopped by itself (unplugged, the vendor's service failed) and could not recover.
    private void OnIqSourceFailed(IIqSource source, long generation, string why)
    {
        _log.LogWarning("dsp.pipeline usb receiver failed: {Why}; disconnecting", why);
        _ = Task.Run(async () =>
        {
            await _radio.RadioLifecycleGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(_iqSource, source) || Interlocked.Read(ref _iqGeneration) != generation) return;
                await DisconnectIqSourceCoreAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) { _log.LogError(ex, "dsp.pipeline usb disconnect after failure threw"); }
            finally { _radio.RadioLifecycleGate.Release(); }
        });
    }

    // Host shutdown: let go of the receiver so the vendor's service frees it for the next program.
    private void ShutdownIqSource()
    {
        var source = _iqSource;
        _iqSource = null;
        var tuner = _iqTuner;
        _iqTuner = null;
        if (source is null) return;
        if (_iqFailedHandler is { } failed) source.Failed -= failed;
        _iqFailedHandler = null;
        StopIqSourceFlow(source);
        tuner?.Dispose();
        try { source.Dispose(); } catch { }
    }
}
