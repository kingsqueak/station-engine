// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using LiteDB;

namespace SimpleHPSDR.Server;

/// <summary>The operator's rig link: which rig is controlled beside a USB receiver, and how.</summary>
public sealed record RigLinkSettings
{
    public static readonly int[] BaudRates = [1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200];
    public const int MaxCwOffsetHz = 2000;

    /// <summary>The link runs while a USB receiver is the connected radio.</summary>
    public bool Enabled { get; init; }
    /// <summary>The kind of link: "kenwood" (serial CAT), "tci" (a client of 590Ctrl's or another TCI server),
    /// "hamlib" (rigctld started here), "rigctld" (one running elsewhere) or "flrig".</summary>
    public string Kind { get; init; } = KenwoodRigLink.KindName;
    /// <summary>The serial port (kinds "kenwood" and "hamlib").</summary>
    public string Port { get; init; } = "";
    /// <summary>The host name or address of the TCI server, rigctld or flrig (kinds "tci", "rigctld", "flrig").</summary>
    public string Host { get; init; } = "";
    /// <summary>The TCI server's port (kind "tci"). 40001 is 590Ctrl's and ExpertSDR's.</summary>
    public int TciPort { get; init; } = TciRigLink.DefaultPort;
    /// <summary>rigctld's port (kind "rigctld"). 4532 is its own default.</summary>
    public int RigctldPort { get; init; } = HamlibRigLink.DefaultPort;
    /// <summary>flrig's XML-RPC port (kind "flrig"). 12345 as delivered.</summary>
    public int FlrigPort { get; init; } = FlrigRigLink.DefaultPort;
    /// <summary>Hamlib's number for the rig model (kind "hamlib"; <c>rigctld -l</c>). 0: not chosen.</summary>
    public int HamlibModel { get; init; }
    /// <summary>More of rigctld's -C options (kind "hamlib"), as "name=value,name=value": civaddr=0x94 and the like.</summary>
    public string HamlibConf { get; init; } = "";
    /// <summary>rigctld's path (kind "hamlib"). Empty: looked for in the usual places.</summary>
    public string RigctldPath { get; init; } = "";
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

    /// <summary>The link goes to a program over the network (a host and port), not to a serial port.</summary>
    public bool IsNetwork => Kind is TciRigLink.KindName or HamlibRigLink.NetKindName or FlrigRigLink.KindName;

    /// <summary>A link is set up: enabled, with what its kind needs. Bias T stays off while this is true.</summary>
    public bool IsSetUp => Enabled && Kind switch
    {
        HamlibRigLink.KindName => HamlibModel > 0 && (Port.Length > 0 || HamlibModel == RigctldRunner.DummyModel),
        _ when IsNetwork => Host.Length > 0,
        _ => Port.Length > 0,
    };

    /// <summary>The network port of the kind in use (TCI, rigctld or flrig).</summary>
    public int NetPort => Kind switch
    {
        HamlibRigLink.NetKindName => RigctldPort,
        FlrigRigLink.KindName => FlrigPort,
        _ => TciPort,
    };

    /// <summary>Where the link goes, for the log.</summary>
    public string Endpoint => Kind switch
    {
        HamlibRigLink.KindName => $"rigctld -m {HamlibModel} {Port}".TrimEnd(),
        _ when IsNetwork => $"{Host}:{NetPort}",
        _ => Port,
    };

    /// <summary>The kinds of link there are.</summary>
    public static readonly string[] Kinds =
        [KenwoodRigLink.KindName, TciRigLink.KindName, HamlibRigLink.KindName, HamlibRigLink.NetKindName, FlrigRigLink.KindName];

    /// <summary>rigctld's -C options as the operator may give them: name=value pairs, nothing a shell would read,
    /// and nothing about the port's lines or PTT (DTR and RTS can key a rig; PTT is keyed only by command).</summary>
    public static bool IsValidHamlibConf(string? conf)
    {
        if (string.IsNullOrEmpty(conf)) return true;
        if (conf.Length > 200 || !System.Text.RegularExpressions.Regex.IsMatch(conf.Trim(),
                @"^[A-Za-z_][A-Za-z0-9_]*=[A-Za-z0-9_.:/\-]+(,[A-Za-z_][A-Za-z0-9_]*=[A-Za-z0-9_.:/\-]+)*$"))
            return false;
        foreach (string pair in conf.Trim().Split(','))
        {
            string name = pair[..pair.IndexOf('=')].ToLowerInvariant();
            if (name.StartsWith("dtr") || name.StartsWith("rts") || name.StartsWith("ptt") || name.StartsWith("dcd"))
                return false;
        }
        return true;
    }

    /// <summary>These settings with the values <paramref name="change"/> gives put over them.</summary>
    public RigLinkSettings With(RigLinkSettingsChange change) => Sanitize(this with
    {
        Enabled = change.Enabled ?? Enabled,
        Kind = change.Kind ?? Kind,
        Port = change.Port ?? Port,
        Host = change.Host ?? Host,
        TciPort = change.TciPort ?? TciPort,
        RigctldPort = change.RigctldPort ?? RigctldPort,
        FlrigPort = change.FlrigPort ?? FlrigPort,
        HamlibModel = change.HamlibModel ?? HamlibModel,
        HamlibConf = change.HamlibConf ?? HamlibConf,
        RigctldPath = change.RigctldPath ?? RigctldPath,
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
        // "ws://host:40002/", "http://host:12345/RPC2" or "host:4532" typed into the host field: the port goes
        // where the kind's belongs.
        string kind = Kinds.FirstOrDefault(k => string.Equals(k, s.Kind?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? KenwoodRigLink.KindName;
        string host = (s.Host ?? "").Trim();
        foreach (string scheme in new[] { "ws://", "http://" })
            if (host.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) host = host[scheme.Length..];
        int slash = host.IndexOf('/');
        if (slash >= 0) host = host[..slash];
        int colon = host.LastIndexOf(':');
        // "host:port", or "[::1]:port" for an IPv6 address (a bare IPv6 address has more than one colon).
        bool bracketed = host.StartsWith('[') && colon > 0 && host[colon - 1] == ']';
        if (colon > 0 && (host.IndexOf(':') == colon || bracketed) && int.TryParse(host[(colon + 1)..], out int typed))
        {
            host = bracketed ? host[1..(colon - 1)] : host[..colon];
            s = kind switch
            {
                HamlibRigLink.NetKindName => s with { RigctldPort = typed },
                FlrigRigLink.KindName => s with { FlrigPort = typed },
                _ => s with { TciPort = typed },
            };
        }
        return SanitizeRest(s with { Kind = kind, Host = host });
    }

    private static RigLinkSettings SanitizeRest(RigLinkSettings s) => s with
    {
        Kind = Kinds.FirstOrDefault(k => string.Equals(k, s.Kind?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? KenwoodRigLink.KindName,
        Port = (s.Port ?? "").Trim(),
        TciPort = s.TciPort is > 0 and <= 65535 ? s.TciPort : TciRigLink.DefaultPort,
        RigctldPort = s.RigctldPort is > 0 and <= 65535 ? s.RigctldPort : HamlibRigLink.DefaultPort,
        FlrigPort = s.FlrigPort is > 0 and <= 65535 ? s.FlrigPort : FlrigRigLink.DefaultPort,
        HamlibModel = Math.Max(0, s.HamlibModel),
        HamlibConf = IsValidHamlibConf(s.HamlibConf) ? (s.HamlibConf ?? "").Trim() : "",
        RigctldPath = (s.RigctldPath ?? "").Trim(),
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
    public int? RigctldPort { get; init; }
    public int? FlrigPort { get; init; }
    public int? HamlibModel { get; init; }
    public string? HamlibConf { get; init; }
    public string? RigctldPath { get; init; }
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
                RigctldPort = e.RigctldPort,
                FlrigPort = e.FlrigPort,
                HamlibModel = e.HamlibModel,
                HamlibConf = e.HamlibConf ?? "",
                RigctldPath = e.RigctldPath ?? "",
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
            e.RigctldPort = settings.RigctldPort;
            e.FlrigPort = settings.FlrigPort;
            e.HamlibModel = settings.HamlibModel;
            e.HamlibConf = settings.HamlibConf;
            e.RigctldPath = settings.RigctldPath;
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
        public int RigctldPort { get; set; } = HamlibRigLink.DefaultPort;
        public int FlrigPort { get; set; } = FlrigRigLink.DefaultPort;
        public int HamlibModel { get; set; }
        public string? HamlibConf { get; set; }
        public string? RigctldPath { get; set; }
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
