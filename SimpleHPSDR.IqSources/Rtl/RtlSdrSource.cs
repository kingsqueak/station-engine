// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace SimpleHPSDR.IqSources.Rtl;

/// <summary>
/// An RTL-SDR dongle on USB, through librtlsdr. A Blog V4 is told by its USB strings (manufacturer
/// "RTLSDRBlog", product "Blog V4"); librtlsdr 2.0.2 and later then upconvert HF inside the tuning
/// call. Dongles are remembered by their serial number, which many share ("00000001"): rtl_eeprom -s
/// gives each its own.
/// </summary>
public sealed unsafe class RtlSdrSource : RtlSourceBase
{
    public const string FamilyName = "RTL-SDR";
    /// <summary>Buffers librtlsdr keeps in flight, and their size: 12 of 64 KB, about 250 ms at 1536k.</summary>
    private const uint BufferCount = 12, BufferBytes = 65_536;

    private nint _dev;
    private Thread? _reader;
    private Stream? _stream;

    // One per stream: its own stop flag, and the handle librtlsdr's callback is given. The handle is freed by
    // the read thread once rtlsdr_read_async has returned (no callback can come after that), never before,
    // so a read that outlives its source cannot reach a freed handle or feed a later stream.
    private sealed class Stream(RtlSdrSource owner)
    {
        public readonly RtlSdrSource Owner = owner;
        public volatile bool Stopping;
    }

    public RtlSdrSource(ILogger log) : base(log) { }

    public override string Family => FamilyName;

    public static bool LibraryLooksInstalled() => RtlSdrNative.LooksInstalled();

    /// <summary>The dongles plugged in. Throws <see cref="InvalidOperationException"/> when librtlsdr cannot be loaded.</summary>
    public static IReadOnlyList<IqRadioInfo> ListRadios()
    {
        try
        {
            uint count = RtlSdrNative.GetDeviceCount();
            var list = new List<IqRadioInfo>();
            for (uint i = 0; i < count; i++)
            {
                var (manufacturer, product, serial) = UsbStrings(i);
                string name = RtlSdrNative.Text(RtlSdrNative.GetDeviceName(i));
                list.Add(new IqRadioInfo(FamilyName, ModelName(manufacturer, product, name), SerialFor(serial, i)));
            }
            return list;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new InvalidOperationException("librtlsdr could not be loaded: " + ex.Message, ex);
        }
    }

    public override IReadOnlyList<IqRadioInfo> Radios()
    {
        var all = ListRadios().ToList();
        if (Radio is { } open && IsRunning && !all.Any(r => r.Serial == open.Serial)) all.Insert(0, open);
        return all;
    }

    /// <summary>A Blog V4 (R828D tuner) or V4 Lite (R820T) upconverts HF itself, inside rtlsdr_set_center_freq.
    /// librtlsdr tells them by these exact USB strings (rtlsdr_check_dongle_model), so the same test here.</summary>
    internal static bool IsBlogV4(string manufacturer, string product) =>
        manufacturer == "RTLSDRBlog" && product is "Blog V4" or "Blog V4L";

    internal static string ModelName(string manufacturer, string product, string deviceName)
    {
        if (IsBlogV4(manufacturer, product)) return product == "Blog V4L" ? "RTL-SDR Blog V4 Lite" : "RTL-SDR Blog V4";
        if (manufacturer.Equals("RTLSDRBlog", StringComparison.OrdinalIgnoreCase) && product.Length > 0) return "RTL-SDR " + product;
        // librtlsdr names a dongle by its USB ids, and many makers keep Realtek's: "Generic RTL2832U OEM".
        // The maker's own strings say more ("Nooelec NESDR SMArt v5"), unless they are Realtek's too.
        if (deviceName.StartsWith("Generic", StringComparison.OrdinalIgnoreCase) && manufacturer.Length > 0 && product.Length > 0
            && !manufacturer.Equals("Realtek", StringComparison.OrdinalIgnoreCase))
            return $"{manufacturer} {product}";
        if (deviceName.Length > 0) return deviceName;
        return product.Length > 0 ? product : "RTL-SDR";
    }

    // A dongle with no serial at all is known by its place in the list (which may change when others are plugged in).
    private const string NoSerialPrefix = "rtl-index-";
    internal static string SerialFor(string serial, uint index) => serial.Trim().Length > 0 ? serial.Trim() : NoSerialPrefix + index;

    private static (string Manufacturer, string Product, string Serial) UsbStrings(uint index)
    {
        byte* m = stackalloc byte[256], p = stackalloc byte[256], s = stackalloc byte[256];
        m[0] = p[0] = s[0] = 0;
        if (RtlSdrNative.GetDeviceUsbStrings(index, m, p, s) != 0) return ("", "", "");
        return (RtlSdrNative.Text(m), RtlSdrNative.Text(p), RtlSdrNative.Text(s));
    }

    protected override Opened OpenDevice(string? serial, bool onlyThis)
    {
        uint count;
        try { count = RtlSdrNative.GetDeviceCount(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new InvalidOperationException("Could not start the receiver: librtlsdr is not installed.", ex);
        }
        if (count == 0) throw new InvalidOperationException("Could not start the receiver: no RTL-SDR is plugged in.");

        uint? index = null;
        int sameSerial = 0;
        for (uint i = 0; i < count; i++)
        {
            string s = SerialFor(UsbStrings(i).Serial, i);
            if (serial is null || s.Equals(serial, StringComparison.Ordinal))
            {
                index ??= i;
                sameSerial++;
            }
        }
        if (sameSerial > 1)
            _log.LogWarning("rtl.open {Count} dongles have the serial {Serial}; opening the first. rtl_eeprom -s gives each its own.", sameSerial, serial);
        if (index is null)
        {
            if (onlyThis) throw new InvalidOperationException($"Could not start the receiver: the RTL-SDR {serial} is not plugged in.");
            index = 0;
        }

        nint dev;
        int r = RtlSdrNative.Open(&dev, index.Value);
        if (r < 0 || dev == 0)
            throw new InvalidOperationException(r is -6 or -3
                ? "Could not start the receiver: another program has this RTL-SDR open. Close it there, then try again."
                : $"Could not start the receiver: librtlsdr could not open it (error {r}).");
        _dev = dev;

        byte* m = stackalloc byte[256], p = stackalloc byte[256], s2 = stackalloc byte[256];
        m[0] = p[0] = s2[0] = 0;
        RtlSdrNative.GetUsbStrings(dev, m, p, s2);
        string manufacturer = RtlSdrNative.Text(m), product = RtlSdrNative.Text(p);
        string openedSerial = SerialFor(RtlSdrNative.Text(s2), index.Value);
        var tuner = RtlSdrNative.GetTunerType(dev);
        int n = RtlSdrNative.GetTunerGains(dev, null);
        int[] gains = RtlSourceBase.GainsFor(tuner);
        if (n > 0)
        {
            gains = new int[n];
            fixed (int* g = gains) RtlSdrNative.GetTunerGains(dev, g);
        }
        bool v4 = IsBlogV4(manufacturer, product) && tuner is RtlTuner.R828D or RtlTuner.R820T;
        // RTL-SDR Blog's dongles (V3, V4) have a bias T on GPIO 0; a plain dongle may have something else there.
        bool biasT = manufacturer.Equals("RTLSDRBlog", StringComparison.OrdinalIgnoreCase);
        string name = RtlSdrNative.Text(RtlSdrNative.GetDeviceName(index.Value));
        var info = new IqRadioInfo(FamilyName, ModelName(manufacturer, product, name), openedSerial);
        return new Opened(info, gains, v4, biasT, TunerName(tuner));
    }

    protected override void CloseDevice()
    {
        nint dev = _dev;
        _dev = 0;
        if (dev != 0) RtlSdrNative.Close(dev);
    }

    private void Check(int r, string what)
    {
        if (r < 0) throw new InvalidOperationException($"librtlsdr refused {what} (error {r}).");
    }

    protected override void DeviceSetSampleRate(int hz) => Check(RtlSdrNative.SetSampleRate(_dev, (uint)hz), "the sample rate");
    protected override void DeviceSetCenter(uint hz) => Check(RtlSdrNative.SetCenterFreq(_dev, hz), "the frequency");
    protected override void DeviceSetDirectSampling(int mode) => Check(RtlSdrNative.SetDirectSampling(_dev, mode), "direct sampling");

    protected override void DeviceSetTunerGain(int tenthsDb)
    {
        Check(RtlSdrNative.SetTunerGainMode(_dev, 1), "manual gain");
        Check(RtlSdrNative.SetTunerGain(_dev, tenthsDb), "the gain");
    }

    protected override void DeviceSetRtlAgc(bool on) => Check(RtlSdrNative.SetAgcMode(_dev, on ? 1 : 0), "the RTL AGC");

    protected override void DeviceSetPpm(int ppm)
    {
        int r = RtlSdrNative.SetFreqCorrection(_dev, ppm);
        if (r != -2) Check(r, "the ppm correction");     // -2: already that value
    }

    protected override void DeviceSetBiasT(bool on) => Check(RtlSdrNative.SetBiasTee(_dev, on ? 1 : 0), "the bias T");

    protected override void DeviceStartStream()
    {
        Check(RtlSdrNative.ResetBuffer(_dev), "a buffer reset");
        var stream = new Stream(this);
        var handle = GCHandle.Alloc(stream);
        nint dev = _dev;
        var reader = new Thread(() => ReadLoop(dev, stream, handle)) { IsBackground = true, Name = "rtl-usb" };
        _stream = stream;
        _reader = reader;
        reader.Start();
    }

    private void ReadLoop(nint dev, Stream stream, GCHandle handle)
    {
        int r;
        try { r = RtlSdrNative.ReadAsync(dev, &OnBuffer, GCHandle.ToIntPtr(handle), BufferCount, BufferBytes); }
        catch (Exception ex) { r = -1; _log.LogWarning(ex, "rtl.usb read threw"); }
        finally { handle.Free(); }
        // librtlsdr returns from here when asked to stop, and by itself when the dongle is lost.
        if (!stream.Stopping) OnStreamEnded(r < 0 ? $"the dongle stopped answering (error {r})" : "the dongle was unplugged");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnBuffer(byte* buf, uint len, nint ctx)
    {
        try
        {
            if (GCHandle.FromIntPtr(ctx).Target is Stream { Stopping: false } stream)
                stream.Owner.OnRawBytes(new ReadOnlySpan<byte>(buf, (int)len));
        }
        catch
        {
            // Nothing may cross back into librtlsdr.
        }
    }

    protected override void DeviceStopStream()
    {
        var reader = _reader;
        var stream = _stream;
        _reader = null;
        _stream = null;
        if (reader is null || stream is null) return;
        stream.Stopping = true;
        if (reader == Thread.CurrentThread) return;
        // rtlsdr_cancel_async only acts on a read already running: one asked to stop before its thread got
        // there would run on. So ask again until the thread is gone.
        var until = Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency;
        while (true)
        {
            if (_dev != 0) RtlSdrNative.CancelAsync(_dev);
            if (reader.Join(TimeSpan.FromMilliseconds(50))) return;
            if (Stopwatch.GetTimestamp() > until) break;
        }
        // Closing the device under a read still running would free what it is using: leave it open.
        _log.LogWarning("rtl.usb the read did not stop within 5 s; the dongle is left open");
        _dev = 0;
    }
}
