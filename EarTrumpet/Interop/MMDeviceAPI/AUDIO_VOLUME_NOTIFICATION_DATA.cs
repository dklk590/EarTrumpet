using System;
using System.Runtime.InteropServices;

namespace EarTrumpet.Interop.MMDeviceAPI
{
    [StructLayout(LayoutKind.Sequential)]
    struct AUDIO_VOLUME_NOTIFICATION_DATA
    {
        public Guid guidEventContext;
        public int bMuted;
        public float fMasterVolume;
        public uint nChannels;
        // Native layout is float afChannelVolumes[1] inline (offset 28 on both
        // x86 and x64); declaring IntPtr would shift the offset to 32 on x64.
        public float afChannelVolumes;
    }
}