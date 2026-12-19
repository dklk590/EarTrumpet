using System;

namespace EarTrumpet.DataModel.Loudness
{
    /// <summary>
    /// Per-playback-device loudness balance settings. Persisted through the
    /// existing ISettingsBag mechanism (XML serialized), one entry per device.
    /// </summary>
    public class LoudnessSettings
    {
        // Spotify's published loudness normalization target ("Normal").
        public const double DefaultTargetLufs = -14.0;
        public const double QuietTargetLufs = -19.0;
        public const double LoudTargetLufs = -11.0;
        public const double DefaultStrength = 0.80;
        public const double DefaultReserveDb = 12.0;

        // Endpoint id these settings belong to (for diagnostics; the storage
        // key is a hash of it). Note: this is IMMDevice::GetId, which Windows
        // may change across driver/OS updates; PKEY_AudioEndpoint_StableId
        // (Windows 11 24H2+) would be more durable but its PROPERTYKEY value
        // is not published in the documentation consulted, so it is not used.
        public string DeviceId { get; set; }
        public bool Enabled { get; set; }
        public double TargetLufs { get; set; }
        public double Strength { get; set; }
        public double ReserveDb { get; set; }

        public LoudnessSettings()
        {
            Enabled = false;
            TargetLufs = DefaultTargetLufs;
            Strength = DefaultStrength;
            ReserveDb = DefaultReserveDb;
        }

        public LoudnessSettings Clone()
        {
            return new LoudnessSettings
            {
                DeviceId = DeviceId,
                Enabled = Enabled,
                TargetLufs = TargetLufs,
                Strength = Strength,
                ReserveDb = ReserveDb,
            };
        }

        public void Normalize()
        {
            if (double.IsNaN(TargetLufs) || double.IsInfinity(TargetLufs))
            {
                TargetLufs = DefaultTargetLufs;
            }
            TargetLufs = Math.Max(-30.0, Math.Min(-8.0, TargetLufs));

            if (double.IsNaN(Strength) || double.IsInfinity(Strength))
            {
                Strength = DefaultStrength;
            }
            Strength = Math.Max(0.0, Math.Min(1.0, Strength));

            if (double.IsNaN(ReserveDb) || double.IsInfinity(ReserveDb))
            {
                ReserveDb = DefaultReserveDb;
            }
            ReserveDb = Math.Max(0.0, Math.Min(18.0, ReserveDb));
        }
    }
}
