using System.Runtime.InteropServices;

namespace NexaPanel.Agent.Metrics;

internal sealed class AmdMetrics : IDisposable
{
    private const int SensorCount = 256;
    private const int EdgeTemperature = 8;
    private const int GraphicsActivity = 19;
    private static readonly Allocate AllocateMemory = Marshal.AllocHGlobal;
    private readonly nint library, context;
    private readonly Destroy destroy;
    private readonly ReadLog? readLog;
    private readonly ReadActivity? readActivity;
    private readonly ReadTemperature? readTemperature;
    private readonly Adapter[] adapters;

    private AmdMetrics(nint library, nint context, Destroy destroy, Adapter[] adapters)
    {
        this.library = library;
        this.context = context;
        this.destroy = destroy;
        this.adapters = adapters;
        readLog = Export<ReadLog>(library, "ADL2_New_QueryPMLogData_Get");
        readActivity = Export<ReadActivity>(library, "ADL2_Overdrive5_CurrentActivity_Get");
        readTemperature = Export<ReadTemperature>(library, "ADL2_Overdrive5_Temperature_Get");
    }

    public static AmdMetrics? TryOpen()
    {
        if (!NativeLibrary.TryLoad(Path.Combine(Environment.SystemDirectory, "atiadlxx.dll"), out var library))
            return null;
        var create = Export<Create>(library, "ADL2_Main_Control_Create");
        var destroy = Export<Destroy>(library, "ADL2_Main_Control_Destroy");
        var getCount = Export<Count>(library, "ADL2_Adapter_NumberOfAdapters_Get");
        var getAdapters = Export<Enumerate>(library, "ADL2_Adapter_AdapterInfo_Get");
        nint context = 0;
        bool retained = false;
        try
        {
            if (create is null || destroy is null || getCount is null || getAdapters is null ||
                create(AllocateMemory, 0, out context) != 0) return null;
            if (getCount(context, out int count) != 0 || count is < 1 or > 128) return null;
            int size = Marshal.SizeOf<AdapterInfo>();
            nint buffer = Marshal.AllocHGlobal(size * count);
            try
            {
                Marshal.Copy(new byte[size * count], 0, buffer, size * count);
                for (int i = 0; i < count; ++i) Marshal.WriteInt32(buffer, i * size, size);
                if (getAdapters(context, buffer, size * count) != 0) return null;
                var adapters = new Dictionary<string, Adapter>();
                for (int i = 0; i < count && adapters.Count < 16; ++i)
                {
                    var info = Marshal.PtrToStructure<AdapterInfo>(buffer + i * size);
                    if (info.Vendor is not (1002 or 0x1002) || info.Index < 0 ||
                        info.Bus < 0 || info.Device < 0 || info.Function < 0 || info.Present == 0) continue;
                    string id = FormattableString.Invariant($"amd-pci-{info.Bus}-{info.Device}-{info.Function}");
                    adapters.TryAdd(id, new(info.Index, id));
                }
                if (adapters.Count == 0) return null;
                var metrics = new AmdMetrics(library, context, destroy, [.. adapters.Values]);
                retained = true;
                return metrics;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally
        {
            if (!retained)
            {
                if (context != 0) destroy?.Invoke(context);
                NativeLibrary.Free(library);
            }
        }
    }

    public void Read(List<Metric> values, DateTime now)
    {
        foreach (var adapter in adapters)
        {
            var log = new SensorLog { Size = Marshal.SizeOf<SensorLog>(), Sensors = new Sensor[SensorCount] };
            bool hasLog = readLog is not null && readLog(context, adapter.Index, ref log) == 0;
            int? load = hasLog ? log.Read(GraphicsActivity, 0, 100) : null;
            double? degrees = hasLog ? log.Read(EdgeTemperature, -40, 150) : null;
            if (load is null && readActivity is not null)
            {
                var activity = new Activity { Size = Marshal.SizeOf<Activity>() };
                if (readActivity(context, adapter.Index, ref activity) == 0 && activity.Percent is >= 0 and <= 100)
                    load = activity.Percent;
            }
            if (degrees is null && readTemperature is not null)
            {
                var sensor = new Temperature { Size = Marshal.SizeOf<Temperature>() };
                if (readTemperature(context, adapter.Index, 0, ref sensor) == 0 && sensor.MilliCelsius is >= -40000 and <= 150000)
                    degrees = sensor.MilliCelsius / 1000.0;
            }
            values.Add(Metric.Read("gpu.total.percent", "number", "%", load, now, new("amd-adl", "gpu_adapter", adapter.Id)));
            values.Add(Metric.Read("gpu.temperature.celsius", "number", "°C", degrees, now,
                new("amd-adl", "gpu_adapter", adapter.Id, "edge")));
        }
    }

    public void Dispose()
    {
        destroy(context);
        NativeLibrary.Free(library);
    }

    private static T? Export<T>(nint library, string name) where T : Delegate =>
        NativeLibrary.TryGetExport(library, name, out var address) ? Marshal.GetDelegateForFunctionPointer<T>(address) : null;
    private sealed record Adapter(int Index, string Id);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct AdapterInfo
    {
        public int Size, Index;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string UniqueId;
        public int Bus, Device, Function, Vendor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Display;
        public int Present, Exists;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Driver;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string DriverExt;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Pnp;
        public int DisplayIndex;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Sensor { public int Supported, Value; }
    [StructLayout(LayoutKind.Sequential)]
    private struct SensorLog
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = SensorCount)] public Sensor[] Sensors;
        public int? Read(int index, int min, int max) => Sensors[index] is { Supported: 1, Value: var value } &&
            value >= min && value <= max ? value : null;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Activity
    {
        public int Size, EngineClock, MemoryClock, Voltage, Percent, PerformanceLevel, BusSpeed, BusLanes, MaxLanes, Reserved;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Temperature { public int Size, MilliCelsius; }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Create(Allocate alloc, int connected, out nint context);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate nint Allocate(int bytes);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Destroy(nint context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Count(nint context, out int count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Enumerate(nint context, nint buffer, int bytes);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadLog(nint context, int adapter, ref SensorLog data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadActivity(nint context, int adapter, ref Activity data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadTemperature(nint context, int adapter, int controller, ref Temperature data);
}
