// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Runtime.InteropServices;

namespace SimpleHPSDR.IqSources.Rtl;

/// <summary>The tuner chip of an RTL-SDR (librtlsdr's enum rtlsdr_tuner; rtl_tcp sends it in its greeting).</summary>
public enum RtlTuner { Unknown = 0, E4000 = 1, Fc0012 = 2, Fc0013 = 3, Fc2580 = 4, R820T = 5, R828D = 6 }

/// <summary>
/// librtlsdr (osmocom rtl-sdr 2.0.2 or later, which knows the RTL-SDR Blog V4), as its header
/// <c>rtl-sdr.h</c> declares it. The packages for the Mac and Windows carry a copy built by the
/// engine's CI; Linux uses the system's package (librtlsdr0 or librtlsdr2); Homebrew's and
/// MacPorts' copies are found too. Loaded only when a search for radios finds the file.
/// </summary>
internal static unsafe partial class RtlSdrNative
{
    private const string Lib = "rtlsdr";

    static RtlSdrNative() => NativeResolver.Add(Lib, LibraryCandidates);

    /// <summary>Where librtlsdr may be, most likely first: the packages' copy beside WDSP
    /// (runtimes/&lt;rid&gt;/native, committed in SimpleHPSDR.Dsp from the native CI's artifacts), the
    /// engine's own folder, then the system's. Bare names are left to the system's own search.</summary>
    internal static IEnumerable<string> LibraryCandidates()
    {
        string own = AppContext.BaseDirectory;
        string packaged = Path.Combine(own, "runtimes", CurrentRid(), "native");
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(packaged, "rtlsdr.dll");
            yield return Path.Combine(own, "rtlsdr.dll");
            yield return "rtlsdr.dll";
            yield return "librtlsdr.dll";
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return Path.Combine(packaged, "librtlsdr.dylib");
            yield return Path.Combine(own, "librtlsdr.dylib");
            yield return Path.Combine(own, "librtlsdr.0.dylib");
            yield return "/opt/homebrew/lib/librtlsdr.dylib";
            yield return "/usr/local/lib/librtlsdr.dylib";
            yield return "/opt/local/lib/librtlsdr.dylib";
        }
        else
        {
            yield return Path.Combine(own, "librtlsdr.so");
            yield return "librtlsdr.so.2";
            yield return "librtlsdr.so.0";
            yield return "librtlsdr.so";
            yield return "/usr/local/lib/librtlsdr.so";
        }
    }

    /// <summary>
    /// Whether librtlsdr looks installed, without loading it: one of its files exists. A search
    /// for radios skips the RTL part when this is false.
    /// </summary>
    public static bool LooksInstalled() =>
        LibraryCandidates().Concat(SystemCopies()).Any(c => Path.IsPathRooted(c) && File.Exists(c));

    private static string CurrentRid()
    {
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.Arm => "arm",
            Architecture.X86 => "x86",
            _ => "x64",
        };
        return $"{os}-{arch}";
    }

    // The system's own folders, which the bare names above reach through the loader's search.
    private static IEnumerable<string> SystemCopies()
    {
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(Environment.SystemDirectory, "rtlsdr.dll");
            yield break;
        }
        if (!OperatingSystem.IsLinux()) yield break;
        foreach (string dir in new[] { "/usr/lib", "/usr/lib64", "/usr/lib/x86_64-linux-gnu", "/usr/lib/aarch64-linux-gnu", "/usr/lib/arm-linux-gnueabihf" })
            foreach (string file in new[] { "librtlsdr.so.2", "librtlsdr.so.0", "librtlsdr.so" })
                yield return Path.Combine(dir, file);
    }

    [LibraryImport(Lib, EntryPoint = "rtlsdr_get_device_count")] public static partial uint GetDeviceCount();
    [LibraryImport(Lib, EntryPoint = "rtlsdr_get_device_name")] public static partial byte* GetDeviceName(uint index);
    /// <summary>Each buffer at least 256 bytes. 0 on success.</summary>
    [LibraryImport(Lib, EntryPoint = "rtlsdr_get_device_usb_strings")] public static partial int GetDeviceUsbStrings(uint index, byte* manufact, byte* product, byte* serial);
    [LibraryImport(Lib, EntryPoint = "rtlsdr_open")] public static partial int Open(nint* dev, uint index);
    [LibraryImport(Lib, EntryPoint = "rtlsdr_close")] public static partial int Close(nint dev);
    [LibraryImport(Lib, EntryPoint = "rtlsdr_get_usb_strings")] public static partial int GetUsbStrings(nint dev, byte* manufact, byte* product, byte* serial);
    [LibraryImport(Lib, EntryPoint = "rtlsdr_get_tuner_type")] public static partial RtlTuner GetTunerType(nint dev);
    /// <summary>With gains null, the number of gains; otherwise fills it (tenths of a dB, lowest first).</summary>
    [LibraryImport(Lib, EntryPoint = "rtlsdr_get_tuner_gains")] public static partial int GetTunerGains(nint dev, int* gains);
    [LibraryImport(Lib, EntryPoint = "rtlsdr_set_tuner_gain")] public static partial int SetTunerGain(nint dev, int tenthsDb);
    /// <summary>manual 1: the gain set; 0: the tuner's own AGC.</summary>
    [LibraryImport(Lib, EntryPoint = "rtlsdr_set_tuner_gain_mode")] public static partial int SetTunerGainMode(nint dev, int manual);
    [LibraryImport(Lib, EntryPoint = "rtlsdr_set_agc_mode")] public static partial int SetAgcMode(nint dev, int on);
    [LibraryImport(Lib, EntryPoint = "rtlsdr_set_center_freq")] public static partial int SetCenterFreq(nint dev, uint hz);
    /// <summary>Returns -2 when the value is the one already set.</summary>
    [LibraryImport(Lib, EntryPoint = "rtlsdr_set_freq_correction")] public static partial int SetFreqCorrection(nint dev, int ppm);
    [LibraryImport(Lib, EntryPoint = "rtlsdr_set_sample_rate")] public static partial int SetSampleRate(nint dev, uint hz);
    /// <summary>0 off, 1 the ADC's I branch, 2 its Q branch.</summary>
    [LibraryImport(Lib, EntryPoint = "rtlsdr_set_direct_sampling")] public static partial int SetDirectSampling(nint dev, int on);
    [LibraryImport(Lib, EntryPoint = "rtlsdr_set_bias_tee")] public static partial int SetBiasTee(nint dev, int on);
    [LibraryImport(Lib, EntryPoint = "rtlsdr_reset_buffer")] public static partial int ResetBuffer(nint dev);
    /// <summary>Blocks, calling <paramref name="cb"/> on this thread for each buffer, until <see cref="CancelAsync"/>
    /// or the device is lost.</summary>
    [LibraryImport(Lib, EntryPoint = "rtlsdr_read_async")]
    public static partial int ReadAsync(nint dev, delegate* unmanaged[Cdecl]<byte*, uint, nint, void> cb, nint ctx, uint bufNum, uint bufLen);
    [LibraryImport(Lib, EntryPoint = "rtlsdr_cancel_async")] public static partial int CancelAsync(nint dev);

    public static string Text(byte* s) => s == null ? "" : Marshal.PtrToStringUTF8((nint)s) ?? "";
}
