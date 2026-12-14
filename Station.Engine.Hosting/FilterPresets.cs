// SPDX-License-Identifier: GPL-2.0-or-later
//
// SimpleHPSDR — OpenHPSDR Protocol-1 / Protocol-2 client.
// Copyright (C) 2025-2026 Douglas J. Cerrato (KB2UKA),
//                         Christian Suarez (N9WAR), and contributors.
//
// This program is free software: you can redistribute it and/or modify it
// under the terms of the GNU General Public License as published by the
// Free Software Foundation, either version 2 of the License, or (at your
// option) any later version. See the LICENSE file at the root of this
// repository for the full text, or https://www.gnu.org/licenses/.
//
// SimpleHPSDR is an independent reimplementation in .NET — not a fork.
// Thetis is the authoritative reference; see ATTRIBUTIONS.md.

using SimpleHPSDR.Contracts;

namespace SimpleHPSDR.Server;

// Thetis default filter preset tables from console.cs:5182–5585
// InitFilterPresets. Numbers are signed Hz VFO-relative. CW follows
// the operator's pitch (600 Hz by default). DIGL/DIGU use default offset=0.
// Reference: docs/proposals/research/thetis-filter-ux.md §2.
public static class FilterPresets
{
    private static readonly FilterPresetEntry[] Lsb =
    [
        new("F1",   "5.0k", -5100, -100,  false),
        new("F2",   "4.4k", -4500, -100,  false),
        new("F3",   "3.8k", -3900, -100,  false),
        new("F4",   "3.3k", -3400, -100,  false),
        new("F5",   "2.9k", -3000, -100,  false),
        new("F6",   "2.7k", -2800, -100,  false),
        new("F7",   "2.4k", -2500, -100,  false),
        new("F8",   "2.1k", -2200, -100,  false),
        new("F9",   "1.8k", -1900, -100,  false),
        new("F10",  "1.0k", -1100, -100,  false),
        new("VAR1", "Var 1", -2800, -100, true),
        new("VAR2", "Var 2", -2800, -100, true),
    ];

    private static readonly FilterPresetEntry[] Usb =
    [
        new("F1",   "5.0k",  100, 5100,  false),
        new("F2",   "4.4k",  100, 4500,  false),
        new("F3",   "3.8k",  100, 3900,  false),
        new("F4",   "3.3k",  100, 3400,  false),
        new("F5",   "2.9k",  100, 3000,  false),
        new("F6",   "2.7k",  100, 2800,  false),
        new("F7",   "2.4k",  100, 2500,  false),
        new("F8",   "2.1k",  100, 2200,  false),
        new("F9",   "1.8k",  100, 1900,  false),
        new("F10",  "1.0k",  100, 1100,  false),
        new("VAR1", "Var 1",  100, 2800, true),
        new("VAR2", "Var 2",  100, 2800, true),
    ];

    // CW tables are built around the operator's pitch (CwPitch), so the
    // presets stay centred on the tone a signal on the dial comes out at.
    // Widths are Thetis's (console.cs InitFilterPresets); at its default
    // 600 Hz pitch the edges are the same numbers. A low edge stops at 0: a
    // wide filter at a low pitch is cut off there instead of wrapping.
    private static readonly (string Slot, string Label, int Half, bool IsVar)[] CwWidths =
    [
        ("F1",   "1.0k", 500, false),
        ("F2",   "800",  400, false),
        ("F3",   "600",  300, false),
        ("F4",   "500",  250, false),
        ("F5",   "400",  200, false),
        ("F6",   "250",  125, false),
        ("F7",   "150",   75, false),
        ("F8",   "100",   50, false),
        ("F9",   "50",    25, false),
        ("F10",  "25",    13, false),
        ("VAR1", "Var 1", 250, true),
        ("VAR2", "Var 2", 250, true),
    ];

    private sealed record CwTables(int PitchHz, FilterPresetEntry[] Cwu, FilterPresetEntry[] Cwl);
    private static volatile CwTables _cwTables = BuildCwTables(CwDefaults.PitchHz);

    private static CwTables BuildCwTables(int pitchHz)
    {
        var cwu = new FilterPresetEntry[CwWidths.Length];
        var cwl = new FilterPresetEntry[CwWidths.Length];
        for (int i = 0; i < CwWidths.Length; i++)
        {
            var (slot, label, half, isVar) = CwWidths[i];
            int lo = Math.Max(0, pitchHz - half);
            int hi = pitchHz + half;
            cwu[i] = new(slot, label, lo, hi, isVar);
            cwl[i] = new(slot, label, -hi, -lo, isVar);
        }
        return new(pitchHz, cwu, cwl);
    }

    private static CwTables CwTablesNow()
    {
        int pitch = CwPitch.Hz;
        var t = _cwTables;
        if (t.PitchHz != pitch) _cwTables = t = BuildCwTables(pitch);
        return t;
    }

    private static readonly FilterPresetEntry[] Am =
    [
        new("F1",   "20k",  -10000, 10000, false),
        new("F2",   "18k",  -9000,   9000, false),
        new("F3",   "16k",  -8000,   8000, false),
        new("F4",   "12k",  -6000,   6000, false),
        new("F5",   "10k",  -5000,   5000, false),
        new("F6",   "9.0k", -4500,   4500, false),
        new("F7",   "8.0k", -4000,   4000, false),
        new("F8",   "7.0k", -3500,   3500, false),
        new("F9",   "6.0k", -3000,   3000, false),
        new("F10",  "5.0k", -2500,   2500, false),
        new("VAR1", "Var 1", -3000,  3000, true),
        new("VAR2", "Var 2", -3000,  3000, true),
    ];

    // SAM table is identical to AM in Thetis (console.cs:5493–5534)
    private static readonly FilterPresetEntry[] Sam = Am
        .Select(e => e with { SlotName = e.SlotName, Label = e.Label })
        .ToArray();

    private static readonly FilterPresetEntry[] Dsb =
    [
        new("F1",   "16k",  -8000,  8000, false),
        new("F2",   "12k",  -6000,  6000, false),
        new("F3",   "10k",  -5000,  5000, false),
        new("F4",   "8.0k", -4000,  4000, false),
        new("F5",   "6.6k", -3300,  3300, false),
        new("F6",   "5.2k", -2600,  2600, false),
        new("F7",   "4.0k", -2000,  2000, false),
        new("F8",   "3.1k", -1550,  1550, false),
        new("F9",   "2.9k", -1450,  1450, false),
        new("F10",  "2.4k", -1200,  1200, false),
        new("VAR1", "Var 1", -3300, 3300, true),
        new("VAR2", "Var 2", -3300, 3300, true),
    ];

    // DIGU/DIGL passbands are one-sided in SimpleHPSDR (see SignedFilterForMode /
    // WdspDspEngine.ApplyBandpassForMode: DIGU sits in the positive baseband
    // (0..+N), DIGL in the negative (-N..0)). Thetis presets the pair symmetric
    // around 0 because Thetis re-maps by mode inside the WDSP RXA setter; SimpleHPSDR
    // does not, so a symmetric ±N pair here would abs-fold to (N, N) — a
    // zero-width DIGU passband floored to a 10 Hz slot at ±N Hz (issue #159:
    // audio disappears when picking any DIGU/DIGL preset).
    private static readonly FilterPresetEntry[] Digl =
    [
        new("F1",   "3.0k", -3000,   0, false),
        new("F2",   "2.5k", -2500,   0, false),
        new("F3",   "2.0k", -2000,   0, false),
        new("F4",   "1.5k", -1500,   0, false),
        new("F5",   "1.0k", -1000,   0, false),
        new("F6",   "800",   -800,   0, false),
        new("F7",   "600",   -600,   0, false),
        new("F8",   "300",   -300,   0, false),
        new("F9",   "150",   -150,   0, false),
        new("F10",  "75",     -75,   0, false),
        new("VAR1", "Var 1",  -800,  0, true),
        new("VAR2", "Var 2",  -800,  0, true),
    ];

    private static readonly FilterPresetEntry[] Digu =
    [
        new("F1",   "3.0k",     0, 3000, false),
        new("F2",   "2.5k",     0, 2500, false),
        new("F3",   "2.0k",     0, 2000, false),
        new("F4",   "1.5k",     0, 1500, false),
        new("F5",   "1.0k",     0, 1000, false),
        new("F6",   "800",      0,  800, false),
        new("F7",   "600",      0,  600, false),
        new("F8",   "300",      0,  300, false),
        new("F9",   "150",      0,  150, false),
        new("F10",  "75",       0,   75, false),
        new("VAR1", "Var 1",    0,  800, true),
        new("VAR2", "Var 2",    0,  800, true),
    ];

    // FM has no operator-editable presets in Thetis; return empty.
    private static readonly FilterPresetEntry[] Fm = [];

    public static IReadOnlyList<FilterPresetEntry> DefaultsForMode(RxMode mode) => mode switch
    {
        RxMode.LSB  => Lsb,
        RxMode.USB  => Usb,
        RxMode.CWL  => CwTablesNow().Cwl,
        RxMode.CWU  => CwTablesNow().Cwu,
        RxMode.AM   => Am,
        RxMode.SAM  => Sam,
        RxMode.DSB  => Dsb,
        RxMode.DIGL => Digl,
        RxMode.DIGU => Digu,
        RxMode.FM   => Fm,
        _           => Usb,
    };
}

public sealed record FilterPresetEntry(
    string SlotName,
    string Label,
    int LowHz,
    int HighHz,
    bool IsVar);
