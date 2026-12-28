// SPDX-License-Identifier: GPL-2.0-or-later
namespace SimpleHPSDR.Dsp.Wdsp;

/// <summary>SimpleHPSDR: how long PureSignal stays off after a reset, so a
/// two-tone test can measure the transmitter without correction first (a fast
/// radio corrects within half a second of keying). It always ends by itself:
/// the asked time after key-down, on unkey, or when nothing is keyed soon
/// after. Not thread-safe: the engine calls it under its PureSignal lock.</summary>
internal sealed class PsTestHold
{
    internal const int MaxHoldMs = 5000;
    internal const int KeyWithinMs = 3000;

    private int _holdMs;
    private long _askedAt;
    private long? _keyedAt;

    internal bool Active => _holdMs > 0;

    internal void Start(int holdMs, long nowMs)
    {
        _holdMs = Math.Clamp(holdMs, 0, MaxHoldMs);
        _askedAt = nowMs;
        _keyedAt = null;
    }

    internal void Cancel() => _holdMs = 0;

    /// <summary>True once, when it is time to let PureSignal adapt again.</summary>
    internal bool ShouldRelease(bool keyed, long nowMs)
    {
        if (!Active) return false;
        if (keyed) _keyedAt ??= nowMs;
        bool release = _keyedAt is { } at
            ? !keyed || nowMs - at >= _holdMs
            : nowMs - _askedAt >= KeyWithinMs;
        if (release) Cancel();
        return release;
    }
}
