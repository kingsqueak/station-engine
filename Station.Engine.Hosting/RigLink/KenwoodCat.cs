// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Globalization;

namespace SimpleHPSDR.Server;

/// <summary>
/// The Kenwood PC control commands the rig link uses, as text: what to send and how to read the
/// answers. Written against the TS-590S/SG PC Control Command Reference (B5A-0316-20) and what
/// 590Ctrl learned on a TS-590SG. No port, no state. Frames are given without their ';'.
/// </summary>
internal static class KenwoodCat
{
    /// <summary>The answer to <c>IF;</c>: 37 characters with the "IF".</summary>
    public const int IfFrameLength = 37;

    /// <summary>What an <c>IF</c> answer says.</summary>
    public readonly record struct IfInfo(long FrequencyHz, bool Transmitting, char ModeDigit, char Function, bool Split);

    /// <summary>
    /// Read an <c>IF</c> answer: the displayed frequency (characters 2 to 12), receive or transmit (28),
    /// the mode digit (29), VFO A, B or memory (30: '0', '1', '2') and split (32). Anything of another
    /// length or shape is refused whole: a reply cut short must not be taken for "transmitting".
    /// </summary>
    public static bool TryParseIf(string frame, out IfInfo info)
    {
        info = default;
        if (frame.Length != IfFrameLength || !frame.StartsWith("IF", StringComparison.Ordinal)) return false;
        if (!TryParseFrequency(frame.AsSpan(2, 11), out long hz)) return false;
        char tx = frame[28];
        if (tx is not ('0' or '1')) return false;
        char mode = frame[29];
        if (!char.IsAsciiDigit(mode)) return false;
        info = new IfInfo(hz, tx == '1', mode, frame[30], frame[32] == '1');
        return true;
    }

    /// <summary>Read an <c>FA</c> or <c>FB</c> answer: 11 digits of Hz.</summary>
    public static bool TryParseVfo(string frame, out long hz)
    {
        hz = 0;
        return frame.Length == 13 && TryParseFrequency(frame.AsSpan(2, 11), out hz);
    }

    private static bool TryParseFrequency(ReadOnlySpan<char> digits, out long hz) =>
        long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out hz);

    /// <summary>Set VFO A ('A') or B ('B'): <c>FA00014195000;</c>.</summary>
    public static string SetVfo(char vfo, long hz) =>
        "F" + vfo + Math.Clamp(hz, 0, 99_999_999_999).ToString("D11", CultureInfo.InvariantCulture) + ";";

    /// <summary>The modes that have a DATA variant (the <c>DA</c> command is an error in the others).</summary>
    public static bool HasData(char modeDigit) => modeDigit is '1' or '2' or '4' or '5';

    /// <summary>The rig's mode from its <c>MD</c> digit and <c>DA</c> flag. '0' and '8' are the rig's own
    /// "setting failure" values.</summary>
    public static RigMode Mode(char modeDigit, bool data) => modeDigit switch
    {
        '1' => data ? RigMode.DataLsb : RigMode.Lsb,
        '2' => data ? RigMode.DataUsb : RigMode.Usb,
        '3' => RigMode.Cw,
        '4' => data ? RigMode.DataFm : RigMode.Fm,
        '5' => data ? RigMode.DataAm : RigMode.Am,
        '6' => RigMode.Fsk,
        '7' => RigMode.CwR,
        '9' => RigMode.FskR,
        _ => RigMode.Unknown,
    };

    /// <summary>
    /// The frames that put the rig in <paramref name="mode"/>: <c>MD</c> first, then <c>DA</c> for the modes
    /// that have it (it is an error in CW and FSK, and on rigs without a DATA mode). Empty for a mode the
    /// rig has no command for.
    /// </summary>
    public static IReadOnlyList<string> SetMode(RigMode mode, bool dataSupported)
    {
        (char digit, bool? data) = mode switch
        {
            RigMode.Lsb => ('1', (bool?)false),
            RigMode.Usb => ('2', false),
            RigMode.Cw => ('3', null),
            RigMode.Fm => ('4', false),
            RigMode.Am => ('5', false),
            RigMode.Fsk => ('6', null),
            RigMode.CwR => ('7', null),
            RigMode.FskR => ('9', null),
            RigMode.DataLsb => ('1', true),
            RigMode.DataUsb => ('2', true),
            RigMode.DataFm => ('4', true),
            RigMode.DataAm => ('5', true),
            _ => ('\0', null),
        };
        if (digit == '\0') return [];
        return data is bool on && dataSupported
            ? [$"MD{digit};", on ? "DA1;" : "DA0;"]
            : [$"MD{digit};"];
    }

    /// <summary>The model for an <c>ID</c> answer's three digits.</summary>
    public static string ModelName(string id) => id switch
    {
        "019" => "TS-2000",
        "020" => "TS-480",
        "021" => "TS-590S",
        "022" => "TS-990S",
        "023" => "TS-590SG",
        "024" => "TS-890S",
        _ => $"Kenwood (ID {id})",
    };
}
