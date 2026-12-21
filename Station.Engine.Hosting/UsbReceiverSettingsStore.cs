// SPDX-License-Identifier: GPL-2.0-or-later
// SPDX-FileCopyrightText: 2026 KC2RGW Chris

using LiteDB;

namespace SimpleHPSDR.Server;

/// <summary>
/// The operator's settings for one USB receiver, as saved by serial number. Null means "not
/// chosen": the receiver's own default is kept. The automatic gain loops move the gain on
/// their own; what is saved is what the operator chose, not where the loops left it.
/// </summary>
public sealed record UsbReceiverSettings
{
    /// <summary>The antenna socket ("Antenna C").</summary>
    public string? Antenna { get; init; }
    /// <summary>The automatic LNA. <see cref="GainStep"/> is then the most gain it may use.</summary>
    public bool? AutoGain { get; init; }
    /// <summary>LNA attenuation step: 0 is the most gain.</summary>
    public int? GainStep { get; init; }
    /// <summary>The IF gain follows the level of the samples (SDRplay).</summary>
    public bool? IfAuto { get; init; }
    /// <summary>IF gain reduction in dB, 20 to 59, used while <see cref="IfAuto"/> is off (SDRplay).</summary>
    public int? IfGainReductionDb { get; init; }
    /// <summary>The MW/FM broadcast notch.</summary>
    public bool? FmNotch { get; init; }
    /// <summary>DC on the socket that has the bias T.</summary>
    public bool? BiasT { get; init; }
    /// <summary>Reference oscillator correction, parts per million.</summary>
    public double? Ppm { get; init; }
    /// <summary>Zero IF instead of low IF (SDRplay): read when the receiver starts.</summary>
    public bool? ZeroIf { get; init; }
    /// <summary>HDR mode below 2 MHz (an RSPdx or RSPdx-R2 through simplersp). On unless switched off.</summary>
    public bool? Hdr { get; init; }
    /// <summary>What HDR mode passes around the frequency, in kHz (200, 500, 1200 or 1700); 0: it follows the sample rate.</summary>
    public int? HdrBandwidthKhz { get; init; }

    /// <summary>These settings with every value <paramref name="change"/> gives put over them.</summary>
    public UsbReceiverSettings With(UsbReceiverSettings? change) => change is null ? this : new()
    {
        Antenna = change.Antenna ?? Antenna,
        AutoGain = change.AutoGain ?? AutoGain,
        GainStep = change.GainStep ?? GainStep,
        IfAuto = change.IfAuto ?? IfAuto,
        IfGainReductionDb = change.IfGainReductionDb ?? IfGainReductionDb,
        FmNotch = change.FmNotch ?? FmNotch,
        BiasT = change.BiasT ?? BiasT,
        Ppm = change.Ppm ?? Ppm,
        ZeroIf = change.ZeroIf ?? ZeroIf,
        Hdr = change.Hdr ?? Hdr,
        HdrBandwidthKhz = change.HdrBandwidthKhz ?? HdrBandwidthKhz,
    };
}

/// <summary>Saves <see cref="UsbReceiverSettings"/> by serial number in the engine's database.</summary>
public sealed class UsbReceiverSettingsStore : IDisposable
{
    private readonly SimpleHPSDR.Data.SharedLiteDatabase.Lease _dbLease;
    private readonly ILiteCollection<Entry> _entries;
    private readonly ILiteCollection<Choices> _choices;
    private readonly object _sync = new();

    public UsbReceiverSettingsStore(ILogger<UsbReceiverSettingsStore> log, string? dbPathOverride = null)
    {
        string dbPath = dbPathOverride ?? PrefsDbPath.EngineGet();
        string? directory = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            Directory.CreateDirectory(directory);
        _dbLease = SimpleHPSDR.Data.SharedLiteDatabase.Acquire(dbPath);
        _entries = _dbLease.Database.GetCollection<Entry>("usb_receivers");
        _entries.EnsureIndex(x => x.Serial, unique: true);
        _choices = _dbLease.Database.GetCollection<Choices>("usb_receiver_choices");
        log.LogInformation("UsbReceiverSettingsStore initialized at {Path}", dbPath);
    }

    /// <summary>The RSP driver chosen, for every RSP ("simplersp" or "sdrplay"); null: never chosen.</summary>
    public string? RspDriver
    {
        get { lock (_sync) return _choices.FindById(1)?.RspDriver; }
        set { lock (_sync) _choices.Upsert(new Choices { Id = 1, RspDriver = value }); }
    }

    /// <summary>What was saved for this receiver; all values null when nothing was.</summary>
    public UsbReceiverSettings Get(string serial)
    {
        string key = Key(serial);
        lock (_sync)
        {
            var e = _entries.FindOne(x => x.Serial == key);
            return e is null ? new UsbReceiverSettings() : new UsbReceiverSettings
            {
                Antenna = e.Antenna,
                AutoGain = e.AutoGain,
                GainStep = e.GainStep,
                IfAuto = e.IfAuto,
                IfGainReductionDb = e.IfGainReductionDb,
                FmNotch = e.FmNotch,
                BiasT = e.BiasT,
                Ppm = e.Ppm,
                ZeroIf = e.ZeroIf,
                Hdr = e.Hdr,
                HdrBandwidthKhz = e.HdrBandwidthKhz,
            };
        }
    }

    /// <summary>Put the values <paramref name="change"/> gives over what is saved. Returns the result.
    /// <paramref name="family"/>, when given, records what kind of receiver this is (an rtl_tcp server is
    /// listed for the picker from it).</summary>
    public UsbReceiverSettings Merge(string serial, UsbReceiverSettings change, string? family = null)
    {
        string key = Key(serial);
        lock (_sync)
        {
            var merged = Get(key).With(change);
            var e = _entries.FindOne(x => x.Serial == key) ?? new Entry { Serial = key };
            if (family is not null)
            {
                e.Family = family;
                e.Name = serial.Trim();
            }
            e.Antenna = merged.Antenna;
            e.AutoGain = merged.AutoGain;
            e.GainStep = merged.GainStep;
            e.IfAuto = merged.IfAuto;
            e.IfGainReductionDb = merged.IfGainReductionDb;
            e.FmNotch = merged.FmNotch;
            e.BiasT = merged.BiasT;
            e.Ppm = merged.Ppm;
            e.ZeroIf = merged.ZeroIf;
            e.Hdr = merged.Hdr;
            e.HdrBandwidthKhz = merged.HdrBandwidthKhz;
            e.UpdatedUtc = DateTime.UtcNow;
            _entries.Upsert(e);
            return merged;
        }
    }

    /// <summary>The receivers of one kind that were connected here, as their serial was given, the latest first.</summary>
    public IReadOnlyList<string> Known(string family, int most = 20)
    {
        lock (_sync)
        {
            return _entries.Find(x => x.Family == family)
                .OrderByDescending(x => x.UpdatedUtc).ThenByDescending(x => x.Id)
                .Select(x => x.Name ?? x.Serial)
                .Take(most)
                .ToList();
        }
    }

    /// <summary>Forget a receiver and its settings. True when there was something to forget.</summary>
    public bool Forget(string serial)
    {
        string key = Key(serial);
        lock (_sync) return _entries.DeleteMany(x => x.Serial == key) > 0;
    }

    private static string Key(string serial) => serial.Trim().ToUpperInvariant();

    public void Dispose() => _dbLease.Dispose();

    /// <summary>Choices that are not one receiver's. There is one of these.</summary>
    public sealed class Choices
    {
        public int Id { get; set; }
        public string? RspDriver { get; set; }
    }

    public sealed class Entry
    {
        public ObjectId Id { get; set; } = ObjectId.NewObjectId();
        public string Serial { get; set; } = "";
        public string? Antenna { get; set; }
        public bool? AutoGain { get; set; }
        public int? GainStep { get; set; }
        public bool? IfAuto { get; set; }
        public int? IfGainReductionDb { get; set; }
        public bool? FmNotch { get; set; }
        public bool? BiasT { get; set; }
        public double? Ppm { get; set; }
        public bool? ZeroIf { get; set; }
        public bool? Hdr { get; set; }
        public int? HdrBandwidthKhz { get; set; }
        /// <summary>The kind of receiver ("SDRplay", "RTL-SDR", "rtl_tcp"); null in entries saved before it was kept.</summary>
        public string? Family { get; set; }
        /// <summary>The serial as given (the key is in capitals): an rtl_tcp server's address.</summary>
        public string? Name { get; set; }
        public DateTime UpdatedUtc { get; set; }
    }
}
