// SPDX-License-Identifier: GPL-2.0-or-later

using SimpleHPSDR.Contracts;

namespace SimpleHPSDR.Server;

// CW filter edges are audio frequencies around the CW pitch (CWU 475..725 at a
// 600 Hz pitch), so they have to move with the pitch.
//
// In memory (StateDto, the family-filter slots) the edges are always real: the
// values WDSP gets. A pitch change shifts them (Shift / ShiftAbs).
//
// On disk (RadioStateStore, FilterPresetStore) they are kept as they would be
// at the 600 Hz reference pitch, which is what every file written before the
// pitch became a setting already holds. ToReference / FromReference convert at
// the save and load seams, so nothing on disk needs migrating and the stored
// filters can't fall out of step with the stored pitch.
//
// An edge never crosses 0: the engine keeps CW filters as magnitudes on one
// side of the carrier (see RadioService.SignedFilterForMode), so a wide filter
// at a low pitch is cut off at 0 instead of wrapping.
internal static class CwPitchFilters
{
    public const int ReferencePitchHz = CwDefaults.PitchHz;

    public static bool IsCw(RxMode mode) => mode is RxMode.CWU or RxMode.CWL;

    /// <summary>Move a magnitude pair (lo ≤ hi, both ≥ 0) by deltaHz.</summary>
    public static (int loAbs, int hiAbs) ShiftAbs(int loAbs, int hiAbs, int deltaHz)
    {
        if (deltaHz == 0) return (loAbs, hiAbs);
        int width = Math.Max(hiAbs - loAbs, 0);
        int lo = loAbs + deltaHz;
        int hi = hiAbs + deltaHz;
        if (lo < 0) lo = 0;
        // Keep something to listen through when the clamp ate the filter.
        int minWidth = Math.Min(width, RadioService.MinFilterWidthHz);
        if (hi < lo + minWidth) hi = lo + minWidth;
        return (lo, hi);
    }

    /// <summary>Move signed CW edges by a pitch change of deltaHz; other modes
    /// pass through. CWU edges are positive, CWL edges negative.</summary>
    public static (int low, int high) Shift(RxMode mode, int lowHz, int highHz, int deltaHz)
    {
        if (deltaHz == 0 || !IsCw(mode)) return (lowHz, highHz);
        int loAbs = Math.Min(Math.Abs(lowHz), Math.Abs(highHz));
        int hiAbs = Math.Max(Math.Abs(lowHz), Math.Abs(highHz));
        (loAbs, hiAbs) = ShiftAbs(loAbs, hiAbs, deltaHz);
        return mode == RxMode.CWL ? (-hiAbs, -loAbs) : (loAbs, hiAbs);
    }

    public static (int low, int high) ToReference(RxMode mode, int lowHz, int highHz, int pitchHz) =>
        Shift(mode, lowHz, highHz, ReferencePitchHz - pitchHz);

    public static (int low, int high) FromReference(RxMode mode, int lowHz, int highHz, int pitchHz) =>
        Shift(mode, lowHz, highHz, pitchHz - ReferencePitchHz);

    public static (int loAbs, int hiAbs) AbsToReference(int loAbs, int hiAbs, int pitchHz) =>
        ShiftAbs(loAbs, hiAbs, ReferencePitchHz - pitchHz);

    public static (int loAbs, int hiAbs) AbsFromReference(int loAbs, int hiAbs, int pitchHz) =>
        ShiftAbs(loAbs, hiAbs, pitchHz - ReferencePitchHz);
}
