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
    /// <summary>The kind of link. Only "kenwood" (serial CAT) so far.</summary>
    public string Kind { get; init; } = KenwoodRigLink.KindName;
    /// <summary>The serial port.</summary>
    public string Port { get; init; } = "";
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

    /// <summary>A link is set up: enabled, with a port. Bias T stays off while this is true.</summary>
    public bool IsSetUp => Enabled && Port.Length > 0;

    /// <summary>These settings with the values <paramref name="change"/> gives put over them.</summary>
    public RigLinkSettings With(RigLinkSettingsChange change) => Sanitize(this with
    {
        Enabled = change.Enabled ?? Enabled,
        Kind = change.Kind ?? Kind,
        Port = change.Port ?? Port,
        Baud = change.Baud ?? Baud,
        Rts = change.Rts ?? Rts,
        FollowRig = change.FollowRig ?? FollowRig,
        DriveRig = change.DriveRig ?? DriveRig,
        CwOffsetHz = change.CwOffsetHz ?? CwOffsetHz,
        MuteOnTransmit = change.MuteOnTransmit ?? MuteOnTransmit,
    });

    /// <summary>What a hand-edited or older row is brought to before it is used.</summary>
    public static RigLinkSettings Sanitize(RigLinkSettings s) => s with
    {
        Kind = KenwoodRigLink.KindName,
        Port = (s.Port ?? "").Trim(),
        Baud = BaudRates.Contains(s.Baud) ? s.Baud : 115200,
        CwOffsetHz = Math.Clamp(s.CwOffsetHz, -MaxCwOffsetHz, MaxCwOffsetHz),
    };
}

/// <summary>A change to the rig link's settings: only the values given.</summary>
public sealed record RigLinkSettingsChange
{
    public bool? Enabled { get; init; }
    public string? Kind { get; init; }
    public string? Port { get; init; }
    public int? Baud { get; init; }
    public bool? Rts { get; init; }
    public bool? FollowRig { get; init; }
    public bool? DriveRig { get; init; }
    public int? CwOffsetHz { get; init; }
    public bool? MuteOnTransmit { get; init; }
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
                Baud = e.Baud,
                Rts = e.Rts,
                FollowRig = e.FollowRig,
                DriveRig = e.DriveRig,
                CwOffsetHz = e.CwOffsetHz,
                MuteOnTransmit = e.MuteOnTransmit,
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
            e.Baud = settings.Baud;
            e.Rts = settings.Rts;
            e.FollowRig = settings.FollowRig;
            e.DriveRig = settings.DriveRig;
            e.CwOffsetHz = settings.CwOffsetHz;
            e.MuteOnTransmit = settings.MuteOnTransmit;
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
        public int Baud { get; set; } = 115200;
        public bool Rts { get; set; } = true;
        public bool FollowRig { get; set; } = true;
        public bool DriveRig { get; set; } = true;
        public int CwOffsetHz { get; set; }
        public bool MuteOnTransmit { get; set; } = true;
        public DateTime UpdatedUtc { get; set; }
    }
}
