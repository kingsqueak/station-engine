// SPDX-License-Identifier: GPL-2.0-or-later

using Microsoft.Extensions.Logging;

namespace SimpleHPSDR.Server.Tci;

/// <summary>
/// Dedicated, promoted thread that services TX_CHRONO while MOX is on. Each
/// pass sends whatever chronos are due and says how long to sleep before the
/// next one can be due, so requests leave within about a millisecond of their
/// schedule. It replaced a 20 ms <see cref="System.Threading.Timer"/> that sent
/// them 0-20 ms late plus thread-pool delay.
/// </summary>
internal sealed class TciTxChronoPump
{
    /// <summary>One service pass: how long to sleep next, how many chronos
    /// went out, and how late the first of them was against its schedule.</summary>
    internal readonly record struct Result(int WaitMs, int Sent, double LateMs);

    private readonly Func<Result> _service;
    private readonly ILogger _log;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _stop = new(false);
    private double _lateMsMax;
    private int _chronos;

    public TciTxChronoPump(Func<Result> service, ILogger log)
    {
        _service = service;
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "tci-tx-chrono" };
    }

    public double LateMsMax => Volatile.Read(ref _lateMsMax);
    public int Chronos => Volatile.Read(ref _chronos);

    public void Start() => _thread.Start();

    public void Stop()
    {
        _stop.Set();
        if (Thread.CurrentThread != _thread) _thread.Join(TimeSpan.FromSeconds(1));
    }

    private void Run()
    {
        SimpleHPSDR.Protocol2.RealtimeThreadPriority.PromoteCallingThreadToProAudio(_log);
        try
        {
            while (!_stop.IsSet)
            {
                int waitMs;
                try
                {
                    var r = _service();
                    waitMs = r.WaitMs;
                    if (r.Sent > 0) Interlocked.Add(ref _chronos, r.Sent);
                    if (r.LateMs > _lateMsMax) Volatile.Write(ref _lateMsMax, r.LateMs);
                }
                catch (Exception ex)
                {
                    // Never let one bad session end chrono service mid-over.
                    _log.LogWarning(ex, "tci.tx.chrono service threw");
                    waitMs = 1;
                }
                if (waitMs > 0) _stop.Wait(waitMs);
            }
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
