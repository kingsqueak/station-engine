// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Runtime.InteropServices;

namespace SimpleHPSDR.IqSources.SdrPlay;

/// <summary>What works the RSPs. Both have the same functions (SDRplay's API 3.x), so the rest is the same for either.</summary>
public enum RspDriver
{
    /// <summary>SDRplay's API with its service, from SDRplay's installer.</summary>
    SdrPlayApi = 0,
    /// <summary>simplersp, an optimized driver that comes with the engine (native/simplersp).</summary>
    SimpleRsp = 1,
}

/// <summary>The RSP driver the engine uses. It is changed only while no RSP is in use (<see cref="Use"/>).</summary>
public static partial class RspDrivers
{
    /// <summary>The driver in use.</summary>
    public static RspDriver Current { get; private set; } = For(null);

    /// <summary>simplersp's library: beside the engine, where the build puts it, and nowhere else.</summary>
    internal static IEnumerable<string> SimpleRspCandidates() =>
        [Path.Combine(AppContext.BaseDirectory,
            OperatingSystem.IsWindows() ? "simplersp.dll" : OperatingSystem.IsMacOS() ? "libsimplersp.dylib" : "libsimplersp.so")];

    /// <summary>simplersp is beside the engine.</summary>
    public static bool HasSimpleRsp => SimpleRspCandidates().Any(File.Exists);

    /// <summary>The driver to use for what was chosen, on this computer.</summary>
    public static RspDriver For(RspDriver? chosen) => For(chosen, HasSimpleRsp, OperatingSystem.IsWindows());

    /// <summary>
    /// The driver to use for what was chosen. Nothing chosen (null): simplersp on a Mac or Linux, whether SDRplay's API is
    /// installed or not; SDRplay's API on Windows, where simplersp finds no RSP before its USB driver has been changed.
    /// Without simplersp there is SDRplay's only.
    /// </summary>
    internal static RspDriver For(RspDriver? chosen, bool hasSimpleRsp, bool windows) =>
        hasSimpleRsp && (chosen ?? (windows ? RspDriver.SdrPlayApi : RspDriver.SimpleRsp)) == RspDriver.SimpleRsp
            ? RspDriver.SimpleRsp : RspDriver.SdrPlayApi;

    /// <summary>The driver as the settings and the HTTP API name it.</summary>
    public static string Id(RspDriver driver) => driver == RspDriver.SimpleRsp ? "simplersp" : "sdrplay";

    /// <summary>The driver with this <see cref="Id"/>, or null for anything else.</summary>
    public static RspDriver? Parse(string? id) => id?.Trim().ToLowerInvariant() switch
    {
        "simplersp" => RspDriver.SimpleRsp,
        "sdrplay" => RspDriver.SdrPlayApi,
        _ => null,
    };

    /// <summary>Use this driver from now on. Only while no RSP is in use: the one used until now is closed.</summary>
    /// <exception cref="InvalidOperationException">The one used until now is busy and does not let go.</exception>
    public static void Use(RspDriver driver)
    {
        if (driver == Current) return;
        SdrPlaySource.ChangeDriver(() => Current = driver);
    }

    /// <summary>Before simplersp is opened. A radio that is closed goes back to the state SDRplay's own software finds it in,
    /// so the two can be used in turn. Set for the C library too, which does not see what .NET sets on macOS and Linux.</summary>
    internal static void HandBackOnClose()
    {
        const string handBack = "SIMPLERSP_ROM_ON_CLOSE";
        if (Environment.GetEnvironmentVariable(handBack) is { Length: > 0 }) return;     // set by whoever started the program
        Environment.SetEnvironmentVariable(handBack, "1");
        if (!OperatingSystem.IsWindows()) SetEnv(handBack, "1", 1);
    }

    [LibraryImport("libc", EntryPoint = "setenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SetEnv(string name, string value, int overwrite);
}
