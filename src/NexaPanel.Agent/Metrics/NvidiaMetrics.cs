using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace NexaPanel.Agent.Metrics;

internal sealed class NvidiaMetrics : IDisposable
{
    private readonly nint library;
    private readonly Simple shutdown;
    private readonly UtilizationQuery? utilization;
    private readonly TemperatureQuery? temperature;
    private readonly PowerQuery? power;
    private readonly List<(nint Handle, string Id)> devices = [];

    private NvidiaMetrics(nint library, Simple shutdown, CountQuery count, HandleQuery getHandle, UuidQuery getUuid)
    {
        this.library = library;
        this.shutdown = shutdown;
        utilization = Export<UtilizationQuery>(library, "nvmlDeviceGetUtilizationRates");
        temperature = Export<TemperatureQuery>(library, "nvmlDeviceGetTemperature");
        power = Export<PowerQuery>(library, "nvmlDeviceGetPowerUsage");
        if (count(out uint number) != 0) return;
        for (uint i = 0; i < Math.Min(number, 16u); ++i)
        {
            var uuid = new StringBuilder(96);
            if (getHandle(i, out var device) == 0 && getUuid(device, uuid, (uint)uuid.Capacity) == 0 &&
                Regex.IsMatch(uuid.ToString(), "^[a-zA-Z0-9_-]{1,64}$"))
                devices.Add((device, uuid.ToString()));
        }
    }

    public static NvidiaMetrics? TryOpen()
    {
        var paths = new[] { Path.Combine(Environment.SystemDirectory, "nvml.dll"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvml.dll") };
        foreach (string path in paths)
        {
            if (!NativeLibrary.TryLoad(path, out var library)) continue;
            var init = Export<Simple>(library, "nvmlInit_v2");
            var shutdown = Export<Simple>(library, "nvmlShutdown");
            var count = Export<CountQuery>(library, "nvmlDeviceGetCount_v2");
            var handle = Export<HandleQuery>(library, "nvmlDeviceGetHandleByIndex_v2");
            var uuid = Export<UuidQuery>(library, "nvmlDeviceGetUUID");
            if (init is not null && shutdown is not null && count is not null && handle is not null && uuid is not null && init() == 0)
                return new NvidiaMetrics(library, shutdown, count, handle, uuid);
            NativeLibrary.Free(library);
        }
        return null;
    }

    public List<Metric> Read(DateTime now)
    {
        var values = new List<Metric>();
        foreach (var (handle, id) in devices)
        {
            uint? percent = utilization is not null && utilization(handle, out var load) == 0 && load.Gpu <= 100 ? load.Gpu : null;
            uint? degrees = temperature is not null && temperature(handle, 0, out uint temp) == 0 ? temp : null;
            double? watts = power is not null && power(handle, out uint mw) == 0 ? mw / 1000.0 : null;
            values.Add(Metric.Read("gpu.total.percent", "number", "%", percent, now, new("nvml", "gpu_adapter", id)));
            values.Add(Metric.Read("gpu.temperature.celsius", "number", "°C", degrees, now, new("nvml", "gpu_adapter", id, "gpu")));
            values.Add(Metric.Read("gpu.board.power.watts", "number", "W", watts, now, new("nvml", "gpu_board", id, "board")));
        }
        return values;
    }

    public void Dispose()
    {
        shutdown();
        NativeLibrary.Free(library);
    }

    private static T? Export<T>(nint library, string name) where T : Delegate =>
        NativeLibrary.TryGetExport(library, name, out var address) ? Marshal.GetDelegateForFunctionPointer<T>(address) : null;
    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization { public uint Gpu, Memory; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Simple();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CountQuery(out uint count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int HandleQuery(uint index, out nint handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate int UuidQuery(nint handle, StringBuilder uuid, uint limit);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int UtilizationQuery(nint handle, out Utilization value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int TemperatureQuery(nint handle, uint sensor, out uint temp);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PowerQuery(nint handle, out uint power);
}
