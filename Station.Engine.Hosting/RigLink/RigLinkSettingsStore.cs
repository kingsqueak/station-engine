// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using LiteDB;

namespace SimpleHPSDR.Server;

/// <summary>The operator's rig link: which rig is controlled beside a USB receiver, and how.</summary>
public sealed record RigLinkSettings
{
    public static readonly int[] BaudRates = [4800, 9600, 19200, 38400, 57600, 115200];
    public const int MaxCwOffsetHz = 2000;

    /// <summary>The link runs while a USB receiver is the connected radio.</summary>
    public bool Enabled { get; init; }
    /// <summary>The kind of link: "kenwood" (serial CAT) or "tci" (a client of 590Ctrl's or another TCI server).</summary>
    public string Kind { get; init; } = KenwoodRigLink.KindName;
    /// <summary>The serial port (kind "kenwood").</summary>
    public string Port { get; init; } = "";
    /// <summary>The TCI server's host name or address (kind "tci").</summary>
    public string Host { get; init; } = "";
    /// <summary>The TCI server's port (kind "tci"). 40001 is 590Ctrl's and ExpertSDR's.</summary>
    public int TciPort { get; init; } = TciRigLink.DefaultPort;
    /// <summary>The port's speed. A TS-590's USB port is 115200 as delivered (menu 68 on the SG, 62 on the S).</summary>
    public int Baud { get; init; } = 115200;
    /// <summary>Assert RTS. A TS-590 answers only while it is asserted. (DTR is always held low and is not
    /// a setting: on a TS-590 it can be the CW or FSK key line.)</summary>
    public bool Rts { get; init; } = true;
    /// <summary>The app follows the rig: its knob, band and mode keys move the app.</summary>
    public bool FollowRig { get; init; } = true;
    /// <summary>The rig follows the app: tuning, band and mode changes here are sent to it.</summary>
    public bool DriveRig { get; init; } = true;
    /// <summary>In CW, how far the rig's dial is above the app's frequency for the same signal, in Hz.
    /// 0 for a rig that shows its carrier in CW, as a Kenwood does and the app does.</summary>
    public int CwOffsetHz { get; init; }
    /// <summary>Silence the receiver while the rig transmits.</summary>
    public bool MuteOnTransmit { get; init; } = true;
    /// <summary>MOX in the app, and a transmit request at the engine's CAT or TCI server, key the rig over
    /// the link. Off unless the operator switches it on: until then the link sends no transmit command.</summary>
    public bool KeyRig { get; init; }
    /// <summary>The longest over keyed over the link, in seconds: the link unkeys the rig after it.</summary>
    public int KeyTimeoutSec { get; init; } = DefaultKeyTimeoutSec;

    public const int DefaultKeyTimeoutSec = 180;
    public const int MinKeyTimeoutSec = 10;
    public const int MaxKeyTimeoutSec = 600;

    /// <summary>The time-out as the links use it.</summary>
    internal int KeyTimeoutMs =>
        KeyTimeoutMsForTest ?? Math.Clamp(KeyTimeoutSec, MinKeyTimeoutSec, MaxKeyTimeoutSec) * 1000;

    /// <summary>Test seam: a time-out shorter than the shortest that can be set.</summary>
    internal static int? KeyTimeoutMsForTest;

    public bool IsTci => Kind == TciRigLink.KindName;

    /// <summary>A link is set up: enabled, with a port or a TCI server. Bias T stays off while this is true.</summary>
    public bool IsSetUp => Enabled && (IsTci ? Host.Length > 0 : Port.Length > 0);

    /// <summary>Where the link goes, for the log: the serial port or the TCI server.</summary>
    public string Endpoint => IsTci ? $"{Host}:{TciPort}" : Port;

    /// <summary>The kinds of link there are.</summary>
    public static readonly string[] Kinds = [KenwoodRigLink.KindName, TciRigLink.KindName];

    /// <summary>These settings with the values <paramref name="change"/> gives put over them.</summary>
    public RigLinkSettings With(RigLinkSettingsChange change) => Sanitize(this with
    {
        Enabled = change.Enabled ?? Enabled,
        Kind = change.Kind ?? Kind,
        Port = change.Port ?? Port,
        Host = change.Host ?? Host,
        TciPort = change.TciPort ?? TciPort,
        Baud = change.Baud ?? Baud,
        Rts = change.Rts ?? Rts,
        FollowRig = change.FollowRig ?? FollowRig,
        DriveRig = change.DriveRig ?? DriveRig,
        CwOffsetHz = change.CwOffsetHz ?? CwOffsetHz,
        MuteOnTransmit = change.MuteOnTransmit ?? MuteOnTransmit,
        KeyRig = change.KeyRig ?? KeyRig,
        KeyTimeoutSec = change.KeyTimeoutSec ?? KeyTimeoutSec,
    });

    /// <summary>What a hand-edited or older row is brought to before it is used.</summary>
    public static RigLinkSettings Sanitize(RigLinkSettings s)
    {
        // "ws://host:40002/" or "host:40002" typed into the host field: the port goes where it belongs.
        string host = (s.Host ?? "").Trim();
        int tciPort = s.TciPort;
        if (host.StartsWith("ws://", StringComparison.OrdinalIgnoreCase)) host = host[5..];
        host = host.TrimEnd('/');
        int colon = host.LastIndexOf(':');
        if (colon > 0 && host.IndexOf(':') == colon && int.TryParse(host[(colon + 1)..], out int typed))
        {
            tciPort = typed;
            host = host[..colon];
        }
        return SanitizeRest(s with { Host = host, TciPort = tciPort });
    }

    private static RigLinkSettings SanitizeRest(RigLinkSettings s) => s with
    {
        Kind = Kinds.FirstOrDefault(k => string.Equals(k, s.Kind?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? KenwoodRigLink.KindName,
        Port = (s.Port ?? "").Trim(),
        TciPort = s.TciPort is > 0 and <= 65535 ? s.TciPort : TciRigLink.DefaultPort,
        Baud = BaudRates.Contains(s.Baud) ? s.Baud : 115200,
        CwOffsetHz = Math.Clamp(s.CwOffsetHz, -MaxCwOffsetHz, MaxCwOffsetHz),
        // A row from before keying existed has no time-out: the default, never "none".
        KeyTimeoutSec = s.KeyTimeoutSec <= 0 ? DefaultKeyTimeoutSec : Math.Clamp(s.KeyTimeoutSec, MinKeyTimeoutSec, MaxKeyTimeoutSec),
    };
}

/// <summary>A change to the rig link's settings: only the values given.</summary>
public sealed record RigLinkSettingsChange
{
    public bool? Enabled { get; init; }
    public string? Kind { get; init; }
    public string? Port { get; init; }
    public string? Host { get; init; }
    public int? TciPort { get; init; }
    public int? Baud { get; init; }
    public bool? Rts { get; init; }
    public bool? FollowRig { get; init; }
    public bool? DriveRig { get; init; }
    public int? CwOffsetHz { get; init; }
    public bool? MuteOnTransmit { get; init; }
    public bool? KeyRig { get; init; }
    public int? KeyTimeoutSec { get; init; }
}

/// <summary>The rig link's settings in the engine's preferences database (collection <c>rig_link</c>, one row).</summary>
public sealed class RigLinkSettingsStore : IDisposable
{
    private readonly SimpleHPSDR.Data.SharedLiteDatabase.Lease _dbLease;
    private readonly ILiteCollection<Entry> _rows;
    private readonly object _sync = new();

    public RigLinkSettingsStore(ILogger<RigLinkSettingsStore> log, string? dbPathOverride = null)
    {
        string dbPath = dbPathOverride ?? PrefsDbPath.EngineGet();
        string? directory = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            Directory.CreateDirectory(directory);
        _dbLease = SimpleHPSDR.Data.SharedLiteDatabase.Acquire(dbPath);
        _rows = _dbLease.Database.GetCollection<Entry>("rig_link");
        log.LogInformation("RigLinkSettingsStore initialized at {Path}", dbPath);
    }

    public RigLinkSettings Get()
    {
        lock (_sync)
        {
            var e = _rows.FindAll().FirstOrDefault();
            if (e is null) return new RigLinkSettings();
            return RigLinkSettings.Sanitize(new RigLinkSettings
            {
                Enabled = e.Enabled,
                Kind = e.Kind ?? KenwoodRigLink.KindName,
                Port = e.Port ?? "",
                Host = e.Host ?? "",
                TciPort = e.TciPort,
                Baud = e.Baud,
                Rts = e.Rts,
                FollowRig = e.FollowRig,
                DriveRig = e.DriveRig,
                CwOffsetHz = e.CwOffsetHz,
                MuteOnTransmit = e.MuteOnTransmit,
                KeyRig = e.KeyRig,
                KeyTimeoutSec = e.KeyTimeoutSec,
            });
        }
    }

    public RigLinkSettings Set(RigLinkSettings settings)
    {
        settings = RigLinkSettings.Sanitize(settings);
        lock (_sync)
        {
            // One row, inserted once and updated after: as CatSerialConfigStore does.
            var e = _rows.FindAll().FirstOrDefault();
            bool fresh = e is null;
            e ??= new Entry();
            e.Enabled = settings.Enabled;
            e.Kind = settings.Kind;
            e.Port = settings.Port;
            e.Host = settings.Host;
            e.TciPort = settings.TciPort;
            e.Baud = settings.Baud;
            e.Rts = settings.Rts;
            e.FollowRig = settings.FollowRig;
            e.DriveRig = settings.DriveRig;
            e.CwOffsetHz = settings.CwOffsetHz;
            e.MuteOnTransmit = settings.MuteOnTransmit;
            e.KeyRig = settings.KeyRig;
            e.KeyTimeoutSec = settings.KeyTimeoutSec;
            e.UpdatedUtc = DateTime.UtcNow;
            if (fresh) _rows.Insert(e);
            else _rows.Update(e);
        }
        return settings;
    }

    public void Dispose() => _dbLease.Dispose();

    public sealed class Entry
    {
        public int Id { get; set; }
        public bool Enabled { get; set; }
        public string? Kind { get; set; }
        public string? Port { get; set; }
        public string? Host { get; set; }
        public int TciPort { get; set; } = TciRigLink.DefaultPort;
        public int Baud { get; set; } = 115200;
        public bool Rts { get; set; } = true;
        public bool FollowRig { get; set; } = true;
        public bool DriveRig { get; set; } = true;
        public int CwOffsetHz { get; set; }
        public bool MuteOnTransmit { get; set; } = true;
        public bool KeyRig { get; set; }
        public int KeyTimeoutSec { get; set; } = RigLinkSettings.DefaultKeyTimeoutSec;
        public DateTime UpdatedUtc { get; set; }
    }
}
