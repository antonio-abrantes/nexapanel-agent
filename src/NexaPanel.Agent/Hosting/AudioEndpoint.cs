using System.Runtime.InteropServices;

namespace NexaPanel.Agent.Hosting;

internal static class AudioEndpoint
{
    private static readonly Guid EnumeratorId = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid VolumeId = typeof(EndpointVolume).GUID;

    public static (int Volume, bool Muted) Read() => WithVolume(volume =>
    {
        volume.GetMasterVolumeLevelScalar(out float level);
        volume.GetMute(out bool muted);
        return (Math.Clamp((int)Math.Round(level * 100), 0, 100), muted);
    });

    public static bool Apply(string command, double percent, bool mute, Func<bool> allowed, Action dispatch) =>
        WithVolume(volume =>
        {
            if (!allowed()) return false;
            dispatch();
            if (command == "audio.setVolume") volume.SetMasterVolumeLevelScalar((float)(percent / 100), IntPtr.Zero);
            else volume.SetMute(mute, IntPtr.Zero);
            return true;
        });

    private static T WithVolume<T>(Func<EndpointVolume, T> run)
    {
        var enumerator = (DeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(EnumeratorId, true)!)!;
        Device? device = null;
        object? endpoint = null;
        try
        {
            enumerator.GetDefaultAudioEndpoint(0, 1, out device);
            device.Activate(VolumeId, 23, IntPtr.Zero, out endpoint);
            return run((EndpointVolume)endpoint);
        }
        finally
        {
            if (endpoint is not null) Marshal.ReleaseComObject(endpoint);
            if (device is not null) Marshal.ReleaseComObject(device);
            Marshal.ReleaseComObject(enumerator);
        }
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface DeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, uint mask, out IntPtr devices);
        void GetDefaultAudioEndpoint(int flow, int role, out Device device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface Device
    {
        void Activate(in Guid iid, uint context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface EndpointVolume
    {
        void RegisterControlChangeNotify(IntPtr callback);
        void UnregisterControlChangeNotify(IntPtr callback);
        void GetChannelCount(out uint channels);
        void SetMasterVolumeLevel(float decibels, IntPtr context);
        void SetMasterVolumeLevelScalar(float scalar, IntPtr context);
        void GetMasterVolumeLevel(out float decibels);
        void GetMasterVolumeLevelScalar(out float scalar);
        void SetChannelVolumeLevel(uint channel, float decibels, IntPtr context);
        void SetChannelVolumeLevelScalar(uint channel, float scalar, IntPtr context);
        void GetChannelVolumeLevel(uint channel, out float decibels);
        void GetChannelVolumeLevelScalar(uint channel, out float scalar);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool muted, IntPtr context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool muted);
    }
}
