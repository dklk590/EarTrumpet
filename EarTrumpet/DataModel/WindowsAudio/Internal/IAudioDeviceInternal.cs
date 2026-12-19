using EarTrumpet.Interop.MMDeviceAPI;

namespace EarTrumpet.DataModel.WindowsAudio.Internal
{
    interface IAudioDeviceInternal
    {
        // Underlying endpoint, for WASAPI loopback loudness measurement.
        IMMDevice RawDevice { get; }
        // Raw master volume (0..1) without the logarithmic display curve.
        float RawVolume { get; }
        void UpdatePeakValue();
        void MoveHiddenAppsToDevice(string appId, string id);
        void UnhideSessionsForProcessId(int processId);
    }
}
