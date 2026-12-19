using System;
using System.Collections.Generic;

namespace EarTrumpet.DataModel.Loudness
{
    /// <summary>One 100 ms measurement step produced by <see cref="LoudnessMeter"/>.</summary>
    public struct LoudnessSnapshot
    {
        /// <summary>BS.1770 momentary loudness (400 ms window), LUFS. NegativeInfinity when silent.</summary>
        public double MomentaryLufs;
        /// <summary>BS.1770 short-term loudness (3 s window), LUFS. NegativeInfinity when silent.</summary>
        public double ShortTermLufs;
        /// <summary>
        /// Gated programme loudness over a sliding window (absolute gate -70 LUFS,
        /// relative gate -10 LU), LUFS. NaN until enough programme has been heard.
        /// </summary>
        public double ProgrammeLufs;
        /// <summary>Largest absolute sample in this 100 ms step, dBFS. NegativeInfinity when silent.</summary>
        public double PeakDb;
    }

    /// <summary>
    /// ITU-R BS.1770 loudness meter: K-weighting (two biquad stages designed for the
    /// actual sample rate), channel weighting, 100 ms sub-blocks, momentary (400 ms),
    /// short-term (3 s) and a gated sliding-window programme estimate.
    ///
    /// This class is pure signal processing with no Windows dependencies so the
    /// measurement logic can be exercised independently. Thread-safe: Process and
    /// ResetProgramme may be called from different threads.
    /// </summary>
    public class LoudnessMeter
    {
        // BS.1770 loudness offset; aligns a 1 kHz sine reading with dBFS.
        private const double LoudnessOffset = -0.691;
        private const double AbsoluteGateLufs = -70.0;
        private const double RelativeGateLu = -10.0;

        // 100 ms sub-blocks. Momentary = 4, short-term = 30, programme window = 12 s
        // of 400 ms gating blocks (one per sub-block step, 75% overlap as in BS.1770).
        private const int MomentarySubBlocks = 4;
        private const int ShortTermSubBlocks = 30;
        private const int ProgrammeBlocks = 120;
        private const int MinProgrammeBlocks = 10;

        private struct Biquad
        {
            public double B0, B1, B2, A1, A2;
            public double X1, X2, Y1, Y2;

            public double Process(double x)
            {
                double y = B0 * x + B1 * X1 + B2 * X2 - A1 * Y1 - A2 * Y2;
                X2 = X1; X1 = x;
                Y2 = Y1; Y1 = y;
                return y;
            }

        }

        private readonly object _lock = new object();
        private readonly int _sampleRate;
        private readonly double[] _channelWeights;
        private readonly Biquad[] _shelf;
        private readonly Biquad[] _highPass;
        private readonly int _subBlockFrames;

        private double _subBlockEnergy;
        private int _subBlockFrameCount;
        private double _subBlockPeak;

        // Mean-square (weighted, summed over channels) of recent 100 ms sub-blocks.
        private readonly Queue<double> _subBlocks = new Queue<double>();
        // Mean-square of recent 400 ms gating blocks.
        private readonly Queue<double> _gatingBlocks = new Queue<double>();

        public LoudnessMeter(int sampleRate, double[] channelWeights)
        {
            if (sampleRate <= 0)
            {
                throw new ArgumentOutOfRangeException("sampleRate");
            }
            if (channelWeights == null || channelWeights.Length == 0)
            {
                throw new ArgumentException("channelWeights must not be empty", "channelWeights");
            }

            _sampleRate = sampleRate;
            _channelWeights = (double[])channelWeights.Clone();
            _subBlockFrames = Math.Max(1, sampleRate / 10);

            _shelf = new Biquad[channelWeights.Length];
            _highPass = new Biquad[channelWeights.Length];
            for (int i = 0; i < channelWeights.Length; i++)
            {
                _shelf[i] = DesignShelf(sampleRate);
                _highPass[i] = DesignHighPass(sampleRate);
            }
        }

        public int SampleRate => _sampleRate;
        public int ChannelCount => _channelWeights.Length;

        /// <summary>
        /// BS.1770 channel weights for a WAVEFORMATEXTENSIBLE channel mask.
        /// Front left/right/center = 1.0, surround = 1.41, LFE excluded (0).
        /// Unknown or missing masks degrade gracefully: first two channels are
        /// treated as front left/right, a single channel as center, and any
        /// additional channels get the surround weight except a 4th channel in
        /// layouts of 4+ channels, which is assumed to be LFE (e.g. 5.1 order
        /// FL FR FC LFE BL BR) when no mask is available.
        /// </summary>
        public static double[] ChannelWeightsForMask(uint channelMask, int channels)
        {
            const uint SPEAKER_FRONT_LEFT = 0x1;
            const uint SPEAKER_FRONT_RIGHT = 0x2;
            const uint SPEAKER_FRONT_CENTER = 0x4;
            const uint SPEAKER_LOW_FREQUENCY = 0x8;

            var weights = new double[channels];
            if (channelMask == 0)
            {
                for (int i = 0; i < channels; i++)
                {
                    if (i < 3)
                    {
                        weights[i] = 1.0;
                    }
                    else if (i == 3 && channels >= 4)
                    {
                        // Assume LFE position in 5.1-style ordering.
                        weights[i] = 0.0;
                    }
                    else
                    {
                        weights[i] = 1.41;
                    }
                }
                return weights;
            }

            int index = 0;
            for (int bit = 0; bit < 32 && index < channels; bit++)
            {
                uint flag = 1u << bit;
                if ((channelMask & flag) == 0)
                {
                    continue;
                }
                if (flag == SPEAKER_LOW_FREQUENCY)
                {
                    weights[index] = 0.0;
                }
                else if (flag == SPEAKER_FRONT_LEFT || flag == SPEAKER_FRONT_RIGHT || flag == SPEAKER_FRONT_CENTER)
                {
                    weights[index] = 1.0;
                }
                else
                {
                    weights[index] = 1.41;
                }
                index++;
            }
            // Mask described fewer channels than the stream has: weight the rest
            // as surround so they are not silently ignored.
            for (; index < channels; index++)
            {
                weights[index] = 1.41;
            }
            return weights;
        }

        /// <summary>
        /// Feed interleaved float samples. Returns a snapshot each time a 100 ms
        /// sub-block completes (at most one per call is returned; callers feeding
        /// larger buffers should chunk to 100 ms or less). Returns null when no
        /// sub-block completed during this call.
        /// </summary>
        public LoudnessSnapshot? Process(float[] interleaved, int frameCount)
        {
            LoudnessSnapshot? result = null;
            int channels = _channelWeights.Length;

            lock (_lock)
            {
                for (int frame = 0; frame < frameCount; frame++)
                {
                    double frameEnergy = 0.0;
                    int baseIndex = frame * channels;
                    for (int ch = 0; ch < channels; ch++)
                    {
                        double sample = interleaved[baseIndex + ch];
                        if (double.IsNaN(sample) || double.IsInfinity(sample))
                        {
                            sample = 0.0;
                        }
                        double abs = Math.Abs(sample);
                        if (abs > _subBlockPeak)
                        {
                            _subBlockPeak = abs;
                        }
                        if (_channelWeights[ch] == 0.0)
                        {
                            continue;
                        }
                        double weighted = _highPass[ch].Process(_shelf[ch].Process(sample));
                        frameEnergy += _channelWeights[ch] * weighted * weighted;
                    }
                    _subBlockEnergy += frameEnergy;
                    _subBlockFrameCount++;

                    if (_subBlockFrameCount >= _subBlockFrames)
                    {
                        result = CompleteSubBlock();
                    }
                }
            }
            return result;
        }

        /// <summary>Feed silence (e.g. AUDCLNT_BUFFERFLAGS_SILENT packets).</summary>
        public LoudnessSnapshot? ProcessSilence(int frameCount)
        {
            LoudnessSnapshot? result = null;
            lock (_lock)
            {
                // Decay filter state with zeros so a following signal is not
                // measured against stale filter ringing.
                int channels = _channelWeights.Length;
                for (int frame = 0; frame < frameCount; frame++)
                {
                    for (int ch = 0; ch < channels; ch++)
                    {
                        if (_channelWeights[ch] == 0.0)
                        {
                            continue;
                        }
                        _highPass[ch].Process(_shelf[ch].Process(0.0));
                    }
                    _subBlockFrameCount++;
                    if (_subBlockFrameCount >= _subBlockFrames)
                    {
                        result = CompleteSubBlock();
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// Forget the gated programme history (new programme re-acquisition).
        /// Momentary/short-term windows and filter state are kept.
        /// </summary>
        public void ResetProgramme()
        {
            lock (_lock)
            {
                _gatingBlocks.Clear();
            }
        }

        private LoudnessSnapshot CompleteSubBlock()
        {
            double meanSquare = _subBlockFrameCount > 0 ? _subBlockEnergy / _subBlockFrameCount : 0.0;
            double peak = _subBlockPeak;
            _subBlockEnergy = 0.0;
            _subBlockFrameCount = 0;
            _subBlockPeak = 0.0;

            _subBlocks.Enqueue(meanSquare);
            while (_subBlocks.Count > ShortTermSubBlocks)
            {
                _subBlocks.Dequeue();
            }

            // 400 ms gating block from the last 4 sub-blocks (75% overlap steps).
            if (_subBlocks.Count >= MomentarySubBlocks)
            {
                double gatingMeanSquare = MeanOfLast(_subBlocks, MomentarySubBlocks);
                _gatingBlocks.Enqueue(gatingMeanSquare);
                while (_gatingBlocks.Count > ProgrammeBlocks)
                {
                    _gatingBlocks.Dequeue();
                }
            }

            var snapshot = new LoudnessSnapshot
            {
                MomentaryLufs = EnergyToLufs(MeanOfLast(_subBlocks, MomentarySubBlocks)),
                ShortTermLufs = EnergyToLufs(MeanOfLast(_subBlocks, ShortTermSubBlocks)),
                ProgrammeLufs = ComputeProgrammeLufs(),
                PeakDb = peak > 0.0 ? 20.0 * Math.Log10(peak) : double.NegativeInfinity,
            };
            return snapshot;
        }

        private double ComputeProgrammeLufs()
        {
            if (_gatingBlocks.Count < MinProgrammeBlocks)
            {
                return double.NaN;
            }

            // Absolute gate, then relative gate at (gated mean - 10 LU), per BS.1770.
            double absoluteThreshold = LufsToEnergy(AbsoluteGateLufs);
            double sum = 0.0;
            int count = 0;
            foreach (double block in _gatingBlocks)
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

            double relativeThreshold = (sum / count) * Math.Pow(10.0, RelativeGateLu / 10.0);
            sum = 0.0;
            count = 0;
            foreach (double block in _gatingBlocks)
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
            return EnergyToLufs(sum / count);
        }

        private static double MeanOfLast(Queue<double> queue, int count)
        {
            if (queue.Count == 0)
            {
                return 0.0;
            }
            int skip = Math.Max(0, queue.Count - count);
            double sum = 0.0;
            int taken = 0;
            int index = 0;
            foreach (double value in queue)
            {
                if (index++ < skip)
                {
                    continue;
                }
                sum += value;
                taken++;
            }
            return taken > 0 ? sum / taken : 0.0;
        }

        private static double EnergyToLufs(double meanSquare)
        {
            if (meanSquare <= 0.0)
            {
                return double.NegativeInfinity;
            }
            return LoudnessOffset + 10.0 * Math.Log10(meanSquare);
        }

        private static double LufsToEnergy(double lufs)
        {
            return Math.Pow(10.0, (lufs - LoudnessOffset) / 10.0);
        }

        // K-weighting stage 1: high-frequency shelf simulating head diffraction.
        // Analog prototype constants from ITU-R BS.1770; coefficients are designed
        // per sample rate via the bilinear transform and reproduce the published
        // 48 kHz table (b = 1.53512485958697, -2.69169618940638, 1.19839281085285;
        // a = 1, -1.69065929318241, 0.73248077421585).
        private static Biquad DesignShelf(int sampleRate)
        {
            const double f0 = 1681.974450955533;
            const double gainDb = 3.999843853973347;
            const double q = 0.7071752369554196;

            double k = Math.Tan(Math.PI * f0 / sampleRate);
            double vh = Math.Pow(10.0, gainDb / 20.0);
            double vb = Math.Pow(vh, 0.4996667741545416);
            double a0 = 1.0 + k / q + k * k;
            return new Biquad
            {
                B0 = (vh + vb * k / q + k * k) / a0,
                B1 = 2.0 * (k * k - vh) / a0,
                B2 = (vh - vb * k / q + k * k) / a0,
                A1 = 2.0 * (k * k - 1.0) / a0,
                A2 = (1.0 - k / q + k * k) / a0,
            };
        }

        // K-weighting stage 2: RLB high-pass. Reproduces the published 48 kHz
        // table (b = 1, -2, 1; a = 1, -1.99004745483398, 0.99007225036621).
        private static Biquad DesignHighPass(int sampleRate)
        {
            const double f0 = 38.13547087602444;
            const double q = 0.5003270373238773;

            double k = Math.Tan(Math.PI * f0 / sampleRate);
            double a0 = 1.0 + k / q + k * k;
            return new Biquad
            {
                B0 = 1.0,
                B1 = -2.0,
                B2 = 1.0,
                A1 = 2.0 * (k * k - 1.0) / a0,
                A2 = (1.0 - k / q + k * k) / a0,
            };
        }
    }
}
