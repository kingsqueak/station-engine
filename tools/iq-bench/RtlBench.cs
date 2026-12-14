// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using SimpleHPSDR.IqSources;
using SimpleHPSDR.IqSources.Rtl;

/// <summary>iq-bench for an RTL-SDR: on USB through librtlsdr ("rtl"), or served by rtl_tcp ("tcp=host:port").</summary>
static class RtlBench
{
    public static int Run(string[] words, Func<string, string?> opt, bool overTcp)
    {
        var log = new ConsoleLog();
        if (words[0] == "serve")
        {
            // A pretend rtl_tcp server (no dongle) on loopback, for trying the bench or the engine without hardware.
            using var fake = new FakeRtlTcpServer(port: words.Length > 1 ? int.Parse(words[1]) : 1234);
            Console.WriteLine($"fake rtl_tcp server on {fake.Address} (R820T; carriers at 3.6, 7.1, 10, 14.2 and 145.5 MHz). Ctrl-C to stop.");
            using var done = new ManualResetEventSlim();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };
            done.Wait();
            return 0;
        }
        if (!overTcp && !RtlSdrSource.LibraryLooksInstalled())
        {
            Console.Error.WriteLine("librtlsdr does not look installed here (brew install librtlsdr; on Linux the librtlsdr2 or librtlsdr0 package).");
            return 1;
        }
        if (words[0] == "list")
        {
            if (overTcp)
            {
                Console.Error.WriteLine("An rtl_tcp server cannot be listed: name it with tcp=host:port and run.");
                return 2;
            }
            foreach (var r in RtlSdrSource.ListRadios()) Console.WriteLine($"{r.Family}\t{r.Model}\t{r.Serial}");
            return 0;
        }
        if (words[0] != "run")
        {
            Console.Error.WriteLine($"Unknown command {words[0]}.");
            return 2;
        }

        int[] rates = words.Length > 1 && words[1] != "all"
            ? words[1].Split(',').Select(k => (int)Math.Round(double.Parse(k) * 1000)).ToArray()
            : [.. RtlSourceBase.Rates];
        double centerHz = words.Length > 2 ? double.Parse(words[2]) * 1e6 : 14.2e6;
        int seconds = words.Length > 3 ? int.Parse(words[3]) : 600;

        using RtlSourceBase src = overTcp ? new RtlTcpSource(log) : new RtlSdrSource(log);
        if (overTcp)
        {
            src.Serial = RtlTcpSource.NormalizeAddress(opt("tcp"));
            if (src.Serial is null)
            {
                Console.Error.WriteLine("tcp= wants host:port.");
                return 2;
            }
            src.OnlyThisRadio = true;
        }
        else if (opt("radio") is { } serial)
        {
            src.Serial = serial;
            src.OnlyThisRadio = true;
        }
        if (opt("gain") is { } gain)
        {
            src.AutoGain = false;
            src.GainStep = int.Parse(gain);
        }
        if (opt("ppm") is { } ppm) src.Ppm = double.Parse(ppm);
        string? iqFile = opt("iq");

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };
        src.Failed += why => Console.WriteLine($"FAILED: {why}");
        Console.WriteLine($"iq-bench: {rates.Length} rate(s) at {centerHz / 1e6:0.######} MHz, {seconds} s each; "
            + $"{(overTcp ? $"rtl_tcp at {src.Serial}" : "RTL-SDR on USB")}, gain {(src.AutoGain ? "automatic" : $"held at step {src.GainStep}")}"
            + " (\"LNA\" below is the tuner's gain step, 0 the most; IF GR is always 0)");

        var results = new List<RateResult>();
        foreach (int rate in rates)
        {
            if (cancel.IsCancellationRequested) break;
            var bench = new Bench(src, rate, centerHz, seconds, stall: false, rate == rates[^1] ? iqFile : null);
            try { results.Add(bench.Run(cancel.Token)); }
            catch (InvalidOperationException e)
            {
                Console.WriteLine($"{rate / 1e3:0} kHz: {e.Message}");
                results.Add(new RateResult(rate, 0, 0, 0, 0, 0, 0, 0, 0, double.NaN, double.NaN, false, e.Message));
            }
        }
        Report.Summary(results);
        return results.All(r => r.Error is null) ? 0 : 1;
    }
}
