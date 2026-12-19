using EarTrumpet.Interop.MMDeviceAPI;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace EarTrumpet.DataModel.Loudness
{
    /// <summary>
    /// WASAPI loopback capture of one render endpoint's mix (shared mode), feeding
    /// a <see cref="LoudnessMeter"/> on a dedicated background thread. This only
    /// observes the mix; it cannot and does not modify the audio stream.
    /// </summary>
    public class LoopbackCapture : IDisposable
    {
        private readonly IMMDevice _device;
        private readonly Action<LoudnessSnapshot> _onSnapshot;
        private readonly Action<Exception> _onError;
        private Thread _thread;
        private volatile bool _stopRequested;
        private LoudnessMeter _meter;

        public LoopbackCapture(IMMDevice device, Action<LoudnessSnapshot> onSnapshot, Action<Exception> onError)
        {
            _device = device;
            _onSnapshot = onSnapshot;
            _onError = onError;
        }

        public LoudnessMeter Meter => _meter;

        public void Start()
        {
            if (_thread != null)
            {
                return;
            }
            _stopRequested = false;
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "EarTrumpet Loudness Loopback",
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }

        public void Stop()
        {
            _stopRequested = true;
            Thread thread = _thread;
            if (thread != null && thread.IsAlive && Thread.CurrentThread != thread)
            {
                // Best effort: the capture loop polls at 10 ms, so this is quick.
                // Only clear the reference once the thread is really done, so a
                // following Start cannot run two capture threads at once.
                if (thread.Join(2000))
                {
                    _thread = null;
                }
            }
            else
            {
                _thread = null;
            }
        }

        public void Dispose()
        {
            Stop();
        }

        private void Run()
        {
            IAudioClient client = null;
            IAudioCaptureClient capture = null;
            IntPtr formatPtr = IntPtr.Zero;
            try
            {
                client = _device.Activate<IAudioClient>();
                client.GetMixFormat(out formatPtr);
                var format = Marshal.PtrToStructure<WAVEFORMATEX>(formatPtr);

                int channels = format.nChannels;
                int sampleRate = (int)format.nSamplesPerSec;
                int bitsPerSample = format.wBitsPerSample;
                int blockAlign = format.nBlockAlign;
                bool isFloat;
                uint channelMask = 0;
                ParseFormat(formatPtr, format, out isFloat, out channelMask);

                if (channels <= 0 || sampleRate <= 0 || blockAlign <= 0)
                {
                    throw new InvalidOperationException("Unsupported loopback mix format.");
                }

                _meter = new LoudnessMeter(sampleRate,
                    LoudnessMeter.ChannelWeightsForMask(channelMask, channels));

                // 1 s shared-mode buffer, loopback tap of the render endpoint.
                client.Initialize(AudioClientFlags.AUDCLNT_SHAREMODE_SHARED,
                                  AudioClientFlags.AUDCLNT_STREAMFLAGS_LOOPBACK,
                                  10000000, 0, formatPtr, IntPtr.Zero);

                Guid captureIid = typeof(IAudioCaptureClient).GUID;
                object captureObject;
                client.GetService(ref captureIid, out captureObject);
                capture = (IAudioCaptureClient)captureObject;

                client.Start();
                try
                {
                    CaptureLoop(capture, channels, bitsPerSample, blockAlign, isFloat, sampleRate);
                }
                finally
                {
                    try { client.Stop(); } catch (Exception) { }
                }
            }
            catch (Exception ex)
            {
                if (!_stopRequested)
                {
                    Trace.WriteLine($"LoopbackCapture failed: {ex}");
                    try { _onError?.Invoke(ex); } catch (Exception) { }
                }
            }
            finally
            {
                if (formatPtr != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(formatPtr);
                }
                ReleaseCom(capture);
                ReleaseCom(client);
            }
        }

        private static void ParseFormat(IntPtr formatPtr, WAVEFORMATEX format, out bool isFloat, out uint channelMask)
        {
            channelMask = 0;
            if (format.wFormatTag == WaveFormatTags.WAVE_FORMAT_IEEE_FLOAT)
            {
                isFloat = true;
                return;
            }
            if (format.wFormatTag == WaveFormatTags.WAVE_FORMAT_PCM)
            {
                isFloat = false;
                return;
            }
            if (format.wFormatTag == WaveFormatTags.WAVE_FORMAT_EXTENSIBLE && format.cbSize >= 22)
            {
                var extensible = Marshal.PtrToStructure<WAVEFORMATEXTENSIBLE>(formatPtr);
                channelMask = extensible.dwChannelMask;
                if (extensible.SubFormat == WaveFormatTags.SubTypeIeeeFloat)
                {
                    isFloat = true;
                    return;
                }
                if (extensible.SubFormat == WaveFormatTags.SubTypePcm)
                {
                    isFloat = false;
                    return;
                }
            }
            throw new InvalidOperationException(
                $"Unsupported loopback mix format tag 0x{format.wFormatTag:X4}.");
        }

        private void CaptureLoop(IAudioCaptureClient capture, int channels, int bitsPerSample,
                                 int blockAlign, bool isFloat, int sampleRate)
        {
            int chunkFrames = Math.Max(1, sampleRate / 10); // feed meter in <=100 ms pieces
            float[] floatBuffer = new float[chunkFrames * channels];
            byte[] byteBuffer = new byte[chunkFrames * blockAlign];

            while (!_stopRequested)
            {
                uint packetFrames;
                capture.GetNextPacketSize(out packetFrames);
                if (packetFrames == 0)
                {
                    Thread.Sleep(10);
                    continue;
                }

                while (packetFrames > 0 && !_stopRequested)
                {
                    IntPtr data;
                    uint frames;
                    uint flags;
                    ulong devicePosition;
                    ulong qpcPosition;
                    capture.GetBuffer(out data, out frames, out flags, out devicePosition, out qpcPosition);
                    try
                    {
                        if (frames > 0)
                        {
                            if ((flags & AudioClientFlags.AUDCLNT_BUFFERFLAGS_SILENT) != 0)
                            {
                                FeedSilence((int)frames, chunkFrames);
                            }
                            else
                            {
                                Feed(data, (int)frames, channels, bitsPerSample, blockAlign,
                                     isFloat, chunkFrames, ref floatBuffer, ref byteBuffer);
                            }
                        }
                    }
                    finally
                    {
                        capture.ReleaseBuffer(frames);
                    }
                    capture.GetNextPacketSize(out packetFrames);
                }
            }
        }

        private void FeedSilence(int frames, int chunkFrames)
        {
            int remaining = frames;
            while (remaining > 0)
            {
                int take = Math.Min(remaining, chunkFrames);
                LoudnessSnapshot? snapshot = _meter.ProcessSilence(take);
                if (snapshot.HasValue)
                {
                    _onSnapshot(snapshot.Value);
                }
                remaining -= take;
            }
        }

        private void Feed(IntPtr data, int frames, int channels, int bitsPerSample, int blockAlign,
                          bool isFloat, int chunkFrames, ref float[] floatBuffer, ref byte[] byteBuffer)
        {
            int offsetFrames = 0;
            while (offsetFrames < frames)
            {
                int take = Math.Min(frames - offsetFrames, chunkFrames);
                if (floatBuffer.Length < take * channels)
                {
                    floatBuffer = new float[take * channels];
                }

                IntPtr chunkPtr = IntPtr.Add(data, offsetFrames * blockAlign);
                if (isFloat && bitsPerSample == 32 && blockAlign == channels * 4)
                {
                    Marshal.Copy(chunkPtr, floatBuffer, 0, take * channels);
                }
                else
                {
                    int byteCount = take * blockAlign;
                    if (byteBuffer.Length < byteCount)
                    {
                        byteBuffer = new byte[byteCount];
                    }
                    Marshal.Copy(chunkPtr, byteBuffer, 0, byteCount);
                    Decode(byteBuffer, take, channels, bitsPerSample, blockAlign, isFloat, floatBuffer);
                }

                LoudnessSnapshot? snapshot = _meter.Process(floatBuffer, take);
                if (snapshot.HasValue)
                {
                    _onSnapshot(snapshot.Value);
                }
                offsetFrames += take;
            }
        }

        private static void Decode(byte[] bytes, int frames, int channels, int bitsPerSample,
                                   int blockAlign, bool isFloat, float[] output)
        {
            int bytesPerSample = blockAlign / channels;
            for (int frame = 0; frame < frames; frame++)
            {
                for (int ch = 0; ch < channels; ch++)
                {
                    int offset = frame * blockAlign + ch * bytesPerSample;
                    double value;
                    if (isFloat)
                    {
                        if (bitsPerSample == 32)
                        {
                            value = BitConverter.ToSingle(bytes, offset);
                        }
                        else if (bitsPerSample == 64)
                        {
                            value = BitConverter.ToDouble(bytes, offset);
                        }
                        else
                        {
                            value = 0.0;
                        }
                    }
                    else if (bitsPerSample == 16)
                    {
                        value = BitConverter.ToInt16(bytes, offset) / 32768.0;
                    }
                    else if (bitsPerSample == 24 && bytesPerSample >= 3)
                    {
                        int raw = bytes[offset] | (bytes[offset + 1] << 8) | (bytes[offset + 2] << 16);
                        if ((raw & 0x800000) != 0)
                        {
                            raw |= unchecked((int)0xFF000000);
                        }
                        value = raw / 8388608.0;
                    }
                    else if (bitsPerSample == 32)
                    {
                        value = BitConverter.ToInt32(bytes, offset) / 2147483648.0;
                    }
                    else if (bitsPerSample == 8)
                    {
                        value = (bytes[offset] - 128) / 128.0;
                    }
                    else
                    {
                        value = 0.0;
                    }
                    output[frame * channels + ch] = (float)value;
                }
            }
        }

        private static void ReleaseCom(object comObject)
        {
            if (comObject != null && Marshal.IsComObject(comObject))
            {
                try { Marshal.ReleaseComObject(comObject); } catch (Exception) { }
            }
        }
    }
}
