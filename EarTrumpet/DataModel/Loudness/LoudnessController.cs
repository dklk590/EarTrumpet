using System;
using System.Collections.Generic;

namespace EarTrumpet.DataModel.Loudness
{
    /// <summary>
    /// Slow loudness AGC controller. Pure logic (no Windows dependencies, no clock):
    /// the caller feeds 100 ms measurement snapshots plus the gain that was actually
    /// applied while they were measured, and reads back the gain to apply next.
    ///
    /// The correction is always derived from the measured real loudness of whatever
    /// is playing right now (source estimate = measured programme loudness minus the
    /// applied gain). There are no per-platform or per-application offsets and no
    /// exemptions: content already normalized to the target measures at the target
    /// and is left alone, and a track/video/ad change inside one application is
    /// picked up by the continuous measurement like any other change.
    /// </summary>
    public class LoudnessController
    {
        public double TargetLufs { get; set; }
        public double Strength { get; set; }
        public double MinGainDb { get; set; }
        public double MaxGainDb { get; set; }
        public double DeadbandLu { get; set; }
        public double MaxCutRateDbPerSecond { get; set; }
        public double MaxBoostRateDbPerSecond { get; set; }
        public double PeakCeilingDb { get; set; }
        public double PeakCutRateDbPerSecond { get; set; }
        public double SilenceEnterLufs { get; set; }
        public double SilenceExitLufs { get; set; }

        /// <summary>Current AGC gain in dB (before reserve headroom is subtracted).</summary>
        public double GainDb { get; private set; }
        /// <summary>True while short-term loudness is under the silence gate.</summary>
        public bool IsSilent { get; private set; }
        /// <summary>Last estimated source programme loudness (LUFS), NaN if unknown.</summary>
        public double SourceProgrammeLufs { get; private set; }
        /// <summary>
        /// Set for one update when the programme appears to have changed (new content
        /// after a silence gap, or a sustained large loudness shift). The caller
        /// should reset the meter's programme history so the estimate re-acquires
        /// quickly instead of averaging the old and new programmes together.
        /// </summary>
        public bool ReacquireRequested { get; private set; }

        // Gated programme history in the source domain: each 400 ms momentary
        // block is corrected by the gain that was applied while it was measured,
        // so a rising/falling AGC gain does not bias the programme estimate
        // (the relative gate would otherwise prefer blocks measured at higher
        // gain). 120 blocks = 12 s sliding window, as in the meter.
        private readonly Queue<double> _sourceGatingBlocks = new Queue<double>();
        private const int ProgrammeBlocks = 120;
        private const int MinProgrammeBlocks = 10;

        private double _freezeSecondsRemaining;
        private double _silenceSeconds;
        private bool _hadProgramme;
        private double _shiftSeconds;

        public LoudnessController()
        {
            TargetLufs = LoudnessSettings.DefaultTargetLufs;
            Strength = LoudnessSettings.DefaultStrength;
            MinGainDb = -18.0;
            MaxGainDb = 12.0;
            DeadbandLu = 1.0;
            MaxCutRateDbPerSecond = 6.0;
            MaxBoostRateDbPerSecond = 1.5;
            PeakCeilingDb = -1.0;
            PeakCutRateDbPerSecond = 30.0;
            SilenceEnterLufs = -50.0;
            SilenceExitLufs = -47.0;
            GainDb = 0.0;
            SourceProgrammeLufs = double.NaN;
        }

        public void Reset()
        {
            GainDb = 0.0;
            IsSilent = false;
            SourceProgrammeLufs = double.NaN;
            ReacquireRequested = false;
            _sourceGatingBlocks.Clear();
            _freezeSecondsRemaining = 0.0;
            _silenceSeconds = 0.0;
            _hadProgramme = false;
            _shiftSeconds = 0.0;
        }

        /// <summary>Hold the gain for a while (e.g. the user just changed a volume).</summary>
        public void Freeze(double seconds)
        {
            _freezeSecondsRemaining = Math.Max(_freezeSecondsRemaining, seconds);
        }

        /// <summary>
        /// Advance the controller by one measurement step.
        /// </summary>
        /// <param name="snapshot">Measured loudness of the device mix.</param>
        /// <param name="appliedGainDb">
        /// Gain actually applied to the audio while this snapshot was measured,
        /// relative to the user's baselines (i.e. GainDb minus any reserve
        /// headroom the caller subtracted). Used for feedback compensation so the
        /// controller estimates the source loudness instead of chasing its own gain.
        /// </param>
        /// <param name="dtSeconds">Step duration, nominally 0.1.</param>
        /// <returns>The gain to apply now, in dB.</returns>
        public double Update(LoudnessSnapshot snapshot, double appliedGainDb, double dtSeconds)
        {
            ReacquireRequested = false;
            if (dtSeconds <= 0.0)
            {
                dtSeconds = 0.1;
            }
            dtSeconds = Math.Min(dtSeconds, 1.0);

            UpdateSilenceState(snapshot, appliedGainDb, dtSeconds);
            if (ReacquireRequested)
            {
                _sourceGatingBlocks.Clear();
            }
            EnqueueSourceBlock(snapshot, appliedGainDb);

            // Peak protection runs even while frozen or silent: it only ever cuts,
            // and only when samples approach full scale. This is not a limiter -
            // without lookahead the first transient has already played; this just
            // pulls the gain down quickly so the following material does not clip.
            bool peakCut = false;
            double peakCapDb = double.PositiveInfinity;
            if (!double.IsNegativeInfinity(snapshot.PeakDb) && snapshot.PeakDb > PeakCeilingDb)
            {
                peakCapDb = GainDb - (snapshot.PeakDb - PeakCeilingDb);
                peakCut = true;
            }

            if (_freezeSecondsRemaining > 0.0)
            {
                _freezeSecondsRemaining -= dtSeconds;
                if (peakCut)
                {
                    MoveGainToward(peakCapDb, PeakCutRateDbPerSecond, MaxBoostRateDbPerSecond, dtSeconds);
                }
                return GainDb;
            }

            if (IsSilent)
            {
                // Freeze: never chase silence or lift the noise floor between items.
                if (peakCut)
                {
                    MoveGainToward(peakCapDb, PeakCutRateDbPerSecond, MaxBoostRateDbPerSecond, dtSeconds);
                }
                return GainDb;
            }

            double sourceProgramme = ComputeSourceProgrammeLufs();
            if (double.IsNaN(sourceProgramme))
            {
                // Not enough gated programme yet (start-up or just after a reset):
                // steer by short-term loudness so a new item is corrected within
                // seconds rather than after the full programme window fills.
                if (double.IsNegativeInfinity(snapshot.ShortTermLufs) ||
                    double.IsNaN(snapshot.ShortTermLufs))
                {
                    return GainDb;
                }
                sourceProgramme = snapshot.ShortTermLufs - appliedGainDb;
            }
            SourceProgrammeLufs = sourceProgramme;
            _hadProgramme = true;

            DetectProgrammeChange(snapshot, appliedGainDb, sourceProgramme, dtSeconds);

            double error = TargetLufs - sourceProgramme;
            double desiredGainDb;
            // Deadband applies to the resulting (output) loudness, not the
            // source error: if new content already measures at the target but
            // a previous item left a large gain applied, the gain must still
            // return toward zero instead of being held by the deadband.
            double outputError = TargetLufs - (sourceProgramme + GainDb);
            if (Math.Abs(outputError) <= DeadbandLu)
            {
                desiredGainDb = GainDb;
            }
            else
            {
                desiredGainDb = Clamp(Strength * error, MinGainDb, MaxGainDb);
            }
            if (peakCut)
            {
                desiredGainDb = Math.Min(desiredGainDb, peakCapDb);
            }

            double cutRate = peakCut ? PeakCutRateDbPerSecond : MaxCutRateDbPerSecond;
            MoveGainToward(desiredGainDb, cutRate, MaxBoostRateDbPerSecond, dtSeconds);
            return GainDb;
        }

        private void UpdateSilenceState(LoudnessSnapshot snapshot, double appliedGainDb, double dtSeconds)
        {
            // Silence gate in the source domain: the measured mix includes the
            // applied gain minus reserve (e.g. -12 dB at start-up), so gating
            // on the raw measurement would treat quiet-but-real programme as
            // silence and never boost it.
            double shortTerm = double.IsNegativeInfinity(snapshot.ShortTermLufs)
                ? snapshot.ShortTermLufs
                : snapshot.ShortTermLufs - appliedGainDb;
            if (!IsSilent)
            {
                if (double.IsNegativeInfinity(shortTerm) || shortTerm < SilenceEnterLufs)
                {
                    IsSilent = true;
                    _silenceSeconds = 0.0;
                }
            }
            else
            {
                _silenceSeconds += dtSeconds;
                if (!double.IsNegativeInfinity(shortTerm) && shortTerm > SilenceExitLufs)
                {
                    IsSilent = false;
                    // New item after a real gap: re-acquire the programme estimate
                    // instead of averaging across the track/video change.
                    if (_hadProgramme && _silenceSeconds >= 1.5)
                    {
                        ReacquireRequested = true;
                        _hadProgramme = false;
                    }
                    _silenceSeconds = 0.0;
                }
            }
        }

        private void DetectProgrammeChange(LoudnessSnapshot snapshot, double appliedGainDb,
                                           double sourceProgramme, double dtSeconds)
        {
            // A sustained large gap between short-term and programme loudness means
            // the content changed without a silence gap (e.g. an ad break or the
            // next video auto-playing). Re-acquire so correction is based on the
            // new item's real loudness, not a blend with the previous one.
            if (double.IsNegativeInfinity(snapshot.ShortTermLufs) ||
                _sourceGatingBlocks.Count < MinProgrammeBlocks)
            {
                _shiftSeconds = 0.0;
                return;
            }

            double sourceShortTerm = snapshot.ShortTermLufs - appliedGainDb;
            if (Math.Abs(sourceShortTerm - sourceProgramme) > 6.0)
            {
                _shiftSeconds += dtSeconds;
                if (_shiftSeconds >= 1.0)
                {
                    ReacquireRequested = true;
                    _sourceGatingBlocks.Clear();
                    _shiftSeconds = 0.0;
                }
            }
            else
            {
                _shiftSeconds = 0.0;
            }
        }

        private void EnqueueSourceBlock(LoudnessSnapshot snapshot, double appliedGainDb)
        {
            double energy = 0.0;
            if (!double.IsNegativeInfinity(snapshot.MomentaryLufs) &&
                !double.IsNaN(snapshot.MomentaryLufs))
            {
                // Undo the BS.1770 offset and the applied gain to get the
                // source-domain mean-square energy of this 400 ms block.
                energy = Math.Pow(10.0, (snapshot.MomentaryLufs - appliedGainDb + 0.691) / 10.0);
            }
            _sourceGatingBlocks.Enqueue(energy);
            while (_sourceGatingBlocks.Count > ProgrammeBlocks)
            {
                _sourceGatingBlocks.Dequeue();
            }
        }

        private double ComputeSourceProgrammeLufs()
        {
            if (_sourceGatingBlocks.Count < MinProgrammeBlocks)
            {
                return double.NaN;
            }
            double absoluteThreshold = Math.Pow(10.0, (-70.0 + 0.691) / 10.0);
            double sum = 0.0;
            int count = 0;
            foreach (double block in _sourceGatingBlocks)
            {
                if (block > absoluteThreshold)
                {
                    sum += block;
                    count++;
                }
            }
            if (count == 0)
            {
                return double.NaN;
            }
            double relativeThreshold = (sum / count) * Math.Pow(10.0, -10.0 / 10.0);
            sum = 0.0;
            count = 0;
            foreach (double block in _sourceGatingBlocks)
            {
                if (block > absoluteThreshold && block > relativeThreshold)
                {
                    sum += block;
                    count++;
                }
            }
            if (count == 0)
            {
                return double.NaN;
            }
            return -0.691 + 10.0 * Math.Log10(sum / count);
        }

        private void MoveGainToward(double desiredGainDb, double cutRate, double boostRate, double dtSeconds)
        {
            desiredGainDb = Clamp(desiredGainDb, MinGainDb, MaxGainDb);
            double delta = desiredGainDb - GainDb;
            double maxStep = (delta < 0.0 ? cutRate : boostRate) * dtSeconds;
            if (delta > maxStep)
            {
                delta = maxStep;
            }
            else if (delta < -maxStep)
            {
                delta = -maxStep;
            }
            // dB-domain ramp: small steps at 10 Hz avoid zipper noise.
            GainDb = Clamp(GainDb + delta, MinGainDb, MaxGainDb);
        }

        private static double Clamp(double value, double min, double max)
        {
            if (value < min)
            {
                return min;
            }
            if (value > max)
            {
                return max;
            }
            return value;
        }
    }
}
