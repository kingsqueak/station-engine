// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SimpleHPSDR.Server.Tests;

/// <summary>
/// A TS-590SG as far as the rig link can tell, on the master side of a pseudo-terminal pair: the
/// link opens the other side (<see cref="PortName"/>) as the serial port it is, through the same
/// code as a real one. It answers the PC control commands the link uses, the way 590Ctrl's
/// simulator and the command reference say the rig does: sets are not echoed, front-panel
/// changes are reported only under auto-information, a rig that is off answers only PS.
/// macOS and Linux only.
/// </summary>
internal sealed class FakeKenwood : IDisposable
{
    public static bool Supported => OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    private readonly FileStream _master;
    private readonly int _slaveHold;        // keeps the pair alive while the link's port is closed
    private readonly Thread _thread;
    private readonly object _sync = new();
    private readonly List<string> _received = [];
    private volatile bool _stopping;

    private long _vfoA = 14_195_000, _vfoB = 7_100_000;
    private char _mode = '2', _function = '0';
    private bool _data, _tx, _split, _powered = true;
    private int _ai;

    /// <summary>The device to open as the rig's serial port.</summary>
    public string PortName { get; }

    /// <summary>Answer nothing at all: the rig's cable pulled, or its speed wrong.</summary>
    public volatile bool Silent;
    /// <summary>Answer "?;" to a frequency set, as a rig does for one out of its range.</summary>
    public volatile bool RefuseFrequency;
    /// <summary>Answer "?;" to AI commands: a rig without auto-information.</summary>
    public volatile bool NoAutoInformation;
    /// <summary>Answer "?;" to DA commands: a rig with no DATA modes.</summary>
    public volatile bool NoDataModes;
    /// <summary>Answer "?;" to TX1: a rig whose TX command takes no parameter.</summary>
    public volatile bool NoDataKey;
    /// <summary>Answer "?;" to every TX command.</summary>
    public volatile bool RefuseKey;
    /// <summary>Take a TX command without a word and stay in receive (transmit inhibited at the rig).</summary>
    public volatile bool DeafKey;

    public FakeKenwood()
    {
        int master = posix_openpt(O_RDWR | (OperatingSystem.IsMacOS() ? 0x20000 : 0x100));
        if (master < 0 || grantpt(master) != 0 || unlockpt(master) != 0)
            throw new IOException("no pseudo-terminal: errno " + Marshal.GetLastPInvokeError());
        PortName = Marshal.PtrToStringAnsi(ptsname(master)) ?? throw new IOException("no pseudo-terminal name");
        _slaveHold = open(PortName, O_RDWR | (OperatingSystem.IsMacOS() ? 0x20000 : 0x100));
        _master = new FileStream(new SafeFileHandle(master, ownsHandle: true), FileAccess.ReadWrite, 1, isAsync: false);
        _thread = new Thread(Run) { IsBackground = true, Name = "fake-kenwood" };
        _thread.Start();
    }

    // ---- what a test does at the rig's front panel ----

    public long VfoA { get { lock (_sync) return _vfoA; } }
    public long VfoB { get { lock (_sync) return _vfoB; } }
    public char Mode { get { lock (_sync) return _mode; } }
    public bool Data { get { lock (_sync) return _data; } }
    public int AutoInformation { get { lock (_sync) return _ai; } }
    public bool Transmitting { get { lock (_sync) return _tx; } }
    /// <summary>Transmitting because a TX command said so, and no RX has come since.</summary>
    public bool KeyedByCommand { get { lock (_sync) return _tx && _txByCommand; } }
    private bool _txByCommand;

    /// <summary>Put the rig somewhere before the link sees it (nothing is reported).</summary>
    public void Preset(long vfoA, char mode, bool data = false, long? vfoB = null, bool split = false)
    {
        lock (_sync)
        {
            _vfoA = vfoA;
            _mode = mode;
            _data = data;
            _vfoB = vfoB ?? _vfoB;
            _split = split;
        }
    }

    public void TurnKnob(long hz)
    {
        lock (_sync)
        {
            _vfoA = hz;
            if (Reporting) Emit($"FA{hz:D11};");
        }
    }

    public void PressMode(char digit, bool data = false)
    {
        lock (_sync)
        {
            _mode = digit;
            _data = data;
            if (!Reporting) return;
            Emit($"MD{digit};");        // the DATA flag is not reported: the link has to ask
        }
    }

    /// <summary>Key or unkey the rig by hand. <paramref name="report"/> false: no TX/RX frame, so only a
    /// poll finds out.</summary>
    public void Key(bool on, bool report = true)
    {
        lock (_sync)
        {
            if (on && !_tx) _keyedAt = Environment.TickCount64;
            _tx = on;
            _txByCommand = false;
            if (Reporting && report) Emit(on ? "TX0;" : "RX;");
        }
    }

    public void PowerOff()
    {
        lock (_sync)
        {
            if (Reporting) Emit("PS0;");
            _powered = false;
            _tx = false;
            _ai = 0;        // auto-information level 2 ends with the power
        }
    }

    public void PowerOn() { lock (_sync) _powered = true; }

    private bool Reporting => _ai != 0 && _powered && !Silent;

    // ---- what the link sent ----

    /// <summary>Every command received so far, without its ';'.</summary>
    public IReadOnlyList<string> Received { get { lock (_sync) return _received.ToArray(); } }

    /// <summary>The commands that set something: a frequency, a mode, the DATA flag.</summary>
    public IReadOnlyList<string> Sets => Received
        .Where(c => (c.Length == 13 && (c.StartsWith("FA") || c.StartsWith("FB")))
            || (c.Length == 3 && (c.StartsWith("MD") || c.StartsWith("DA"))))
        .ToArray();

    /// <summary>Commands that would key the rig. The link sends one only when keying was switched on and asked for.</summary>
    public IReadOnlyList<string> KeyingCommands => Received.Where(c => c.StartsWith("TX")).ToArray();

    /// <summary>Keying commands other than TX and TX1 (TX2 is the rig's tune carrier). The link must never send one.</summary>
    public IReadOnlyList<string> ForbiddenKeyingCommands => KeyingCommands.Where(c => c is not ("TX" or "TX1")).ToArray();

    /// <summary>Sets that arrived while the rig was transmitting, more than <see cref="InFlightMs"/> into the
    /// over. The link must never send one. (A set already on its way as the operator keys cannot be
    /// stopped by anyone: the link asks "are you receiving?" and sets on the answer, and the key can go
    /// down in between.)</summary>
    public IReadOnlyList<string> SetsWhileTransmitting { get { lock (_sync) return _setsInTransmit.ToArray(); } }

    public void ClearReceived() { lock (_sync) _received.Clear(); }

    // ---- the rig ----

    private void Run()
    {
        var buf = new byte[256];
        var acc = new StringBuilder();
        while (!_stopping)
        {
            int n;
            try { n = _master.Read(buf, 0, buf.Length); }
            catch { if (_stopping) return; Thread.Sleep(20); continue; }
            if (n <= 0) { Thread.Sleep(20); continue; }
            for (int i = 0; i < n; i++)
            {
                char c = (char)buf[i];
                if (c != ';') { acc.Append(c); continue; }
                string cmd = acc.ToString();
                acc.Clear();
                lock (_sync) Answer(cmd);
            }
        }
    }

    // Under _sync.
    private void Answer(string cmd)
    {
        if (_stopping) return;
        _received.Add(cmd);
        if (_tx && Environment.TickCount64 - _keyedAt > InFlightMs && ((cmd.Length == 13 && (cmd.StartsWith("FA") || cmd.StartsWith("FB")))
            || (cmd.Length == 3 && (cmd.StartsWith("MD") || cmd.StartsWith("DA")))))
            _setsInTransmit.Add(cmd);
        if (cmd == "RX" && _powered) { _tx = false; return; }      // heard even by a rig whose answers are lost
        if (Silent) return;
        if (cmd == "PS") { Emit(_powered ? "PS1;" : "PS0;"); return; }
        if (!_powered) return;          // switched off: only PS works
        switch (cmd)
        {
            case "": Emit("?;"); return;
            case "ID": Emit("ID023;"); return;
            case "AI": Emit(NoAutoInformation ? "?;" : $"AI{_ai};"); return;
            case "IF": Emit(IfAnswer()); return;
            case "FA": Emit($"FA{_vfoA:D11};"); return;
            case "FB": Emit($"FB{_vfoB:D11};"); return;
            case "MD": Emit($"MD{_mode};"); return;
            case "DA": Emit(HasData ? $"DA{(_data ? 1 : 0)};" : "?;"); return;
        }
        if (cmd.Length == 3 && cmd.StartsWith("AI") && cmd[2] is '0' or '2' or '4')
        {
            if (NoAutoInformation) Emit("?;"); else _ai = cmd[2] - '0';
            return;
        }
        if (cmd.Length == 13 && (cmd.StartsWith("FA") || cmd.StartsWith("FB"))
            && long.TryParse(cmd.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out long hz))
        {
            if (RefuseFrequency) { Emit("?;"); return; }
            if (cmd[1] == 'A') _vfoA = hz; else _vfoB = hz;
            return;                     // a set is not echoed, even under auto-information
        }
        if (cmd.Length == 3 && cmd.StartsWith("MD") && cmd[2] is '1' or '2' or '3' or '4' or '5' or '6' or '7' or '9')
        {
            if (_mode != cmd[2]) _data = false;
            _mode = cmd[2];
            return;
        }
        if (cmd.Length == 3 && cmd.StartsWith("DA") && cmd[2] is '0' or '1')
        {
            if (HasData) _data = cmd[2] == '1'; else Emit("?;");
            return;
        }
        if (cmd.StartsWith("TX"))
        {
            if (RefuseKey || (NoDataKey && cmd != "TX") || cmd is not ("TX" or "TX0" or "TX1" or "TX2")) { Emit("?;"); return; }
            if (DeafKey) return;
            if (!_tx) _keyedAt = Environment.TickCount64;
            _tx = true;
            _txByCommand = true;
            return;                     // not reported: it came over this port
        }
        Emit("?;");
    }

    private bool HasData => !NoDataModes && _mode is '1' or '2' or '4' or '5';
    private readonly List<string> _setsInTransmit = [];
    public const int InFlightMs = 100;
    private long _keyedAt;

    // IF: frequency 11, 5 spaces, RIT/XIT offset 5, RIT, XIT, memory channel 3, TX, mode, function, scan,
    // split, tone, tone number 2, 0. In split a transmitting rig shows its transmit VFO.
    private string IfAnswer()
    {
        bool onB = _function == '1';
        long hz = _tx && _split ? (onB ? _vfoA : _vfoB) : (onB ? _vfoB : _vfoA);
        return $"IF{hz:D11}     +000000000{(_tx ? 1 : 0)}{_mode}{_function}0{(_split ? 1 : 0)}0000;";
    }

    private void Emit(string frame)
    {
        try
        {
            _master.Write(Encoding.ASCII.GetBytes(frame));
            _master.Flush();
        }
        catch { /* torn down */ }
    }

    public void Dispose()
    {
        _stopping = true;
        // Wake the reader: something for it to read, from the side we hold.
        try { _ = write(_slaveHold, [(byte)';'], 1); } catch { }
        _thread.Join(500);
        try { _master.Dispose(); } catch { }
        if (_slaveHold >= 0) _ = close(_slaveHold);
    }

    private const int O_RDWR = 2;
    [DllImport("libc", SetLastError = true)] private static extern int posix_openpt(int flags);
    [DllImport("libc", SetLastError = true)] private static extern int grantpt(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int unlockpt(int fd);
    [DllImport("libc", SetLastError = true)] private static extern IntPtr ptsname(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int open([MarshalAs(UnmanagedType.LPStr)] string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, byte[] buf, nint count);
}
