using EarTrumpet.DataModel.Audio;
using System;

namespace EarTrumpet.DataModel.WindowsAudio.Internal
{
    interface IAudioDeviceSessionInternal : IAudioDeviceSession
    {
        Guid GroupingParam { get; }
        // Raw session volume (0..1) without the logarithmic display curve.
        // Used by loudness balance, which works in the dB domain.
        float RawVolume { get; }
        void SetRawVolume(float value);
        void Hide();
        void UnHide();
        void MoveToDevice(string id, bool hide);
        void UpdatePeakValueBackground();
    }
}
