// SPDX-License-Identifier: GPL-2.0-or-later

namespace SimpleHPSDR.Contracts;

/// <summary>
/// The operator's CW pitch: the audio tone a signal on the dial comes out at.
/// One value drives the receive offset (CwOffset), the CW filter tables, the
/// tune tone and the sidetone, so a station zero-beat against the sidetone is
/// on frequency.
///
/// It is process-wide because one engine serves one radio. RadioService is the
/// only writer (from the CW settings' sidetone pitch, at start and on a
/// change, under its state lock); everything else reads. StateDto.CwPitchHz
/// carries the same value to clients.
/// </summary>
public static class CwPitch
{
    public const int MinHz = 200;
    public const int MaxHz = 1200;

    private static volatile int _hz = CwDefaults.PitchHz;

    public static int Hz => _hz;

    public static int Clamp(int hz) => Math.Clamp(hz, MinHz, MaxHz);

    public static void Set(int hz) => _hz = Clamp(hz);
}
