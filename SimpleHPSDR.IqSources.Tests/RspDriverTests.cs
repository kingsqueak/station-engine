// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Runtime.InteropServices;
using SimpleHPSDR.IqSources.SdrPlay;

namespace SimpleHPSDR.IqSources.Tests;

public class RspDriverTests
{
    [Fact]
    public void SimplerspIsUsedUnlessOnWindowsOrTheOtherIsChosen()
    {
        Assert.Equal(RspDriver.SimpleRsp, RspDrivers.For(null, hasSimpleRsp: true, windows: false));
        Assert.Equal(RspDriver.SdrPlayApi, RspDrivers.For(null, hasSimpleRsp: true, windows: true));
        Assert.Equal(RspDriver.SdrPlayApi, RspDrivers.For(null, hasSimpleRsp: false, windows: false));
        foreach (bool w in new[] { true, false })
        {
            Assert.Equal(RspDriver.SimpleRsp, RspDrivers.For(RspDriver.SimpleRsp, hasSimpleRsp: true, windows: w));
            Assert.Equal(RspDriver.SdrPlayApi, RspDrivers.For(RspDriver.SdrPlayApi, hasSimpleRsp: true, windows: w));
            Assert.Equal(RspDriver.SdrPlayApi, RspDrivers.For(RspDriver.SimpleRsp, hasSimpleRsp: false, windows: w));
        }
    }

    [Fact]
    public void ADriverIsReadBackFromItsName()
    {
        foreach (var d in Enum.GetValues<RspDriver>()) Assert.Equal(d, RspDrivers.Parse(RspDrivers.Id(d)));
        Assert.Null(RspDrivers.Parse(null));
        Assert.Null(RspDrivers.Parse("other"));
    }

    // Loaded by its path, and nothing in it is called, so no radio is looked for.
    [Fact]
    public void SimplerspHasTheFunctionsTheEngineCalls()
    {
        if (RspDrivers.SimpleRspCandidates().FirstOrDefault(File.Exists) is not { } path) return;     // not in this build
        nint lib = NativeLibrary.Load(path);
        foreach (string f in new[] { "Open", "Close", "ApiVersion", "LockDeviceApi", "UnlockDeviceApi", "GetDevices", "SelectDevice",
            "ReleaseDevice", "GetErrorString", "GetDeviceParams", "Init", "Uninit", "Update" })
            Assert.True(NativeLibrary.TryGetExport(lib, "sdrplay_api_" + f, out _), f);
    }
}
