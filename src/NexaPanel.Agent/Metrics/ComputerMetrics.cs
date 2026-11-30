using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace NexaPanel.Agent.Metrics;

internal sealed record MetricOrigin(string Provider, string Scope,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HardwareId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SensorId = null);
internal sealed record Metric(string Key, string Type, string Unit, object? Value, string Quality,
    DateTime ObservedAt, MetricOrigin Origin, int TtlMs = 20000,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null)
{
    public static Metric Read(string key, string type, string unit, object? value, DateTime now, MetricOrigin origin) =>
        new(key, type, unit, value, value is null ? "unavailable" : "fresh", now, origin,
            Reason: value is null ? "unavailable" : null);
}

internal sealed record Capabilities(bool LogicalCpu, bool Gpu, bool Temperature, bool Power)
{
    public int[] SchemaVersions => [1];
    public int[] CatalogVersions => [1];
    public string[] Commands { get; init; } = [];
}

internal sealed class ComputerMetrics(string[] volumes) : IDisposable
{
    private readonly ProcessorCounters cpu = new();
    private readonly NvidiaMetrics? nvidia = NvidiaMetrics.TryOpen();
    private readonly AmdMetrics? amd = AmdMetrics.TryOpen();
    private readonly CpuPackageTemperature cpuTemperature = new();
    private bool gpu, temperature, power;
    private DateTime nextGpu;
    public int LogicalCount => Math.Clamp(cpu.TotalCount, 1, 256);
    public Capabilities Capabilities => new(cpu.HasLogical, gpu, temperature || cpuTemperature.Available, power);

    public void Begin() => cpu.Sample();

    public List<Metric> Collect()
    {
        var now = DateTime.UtcNow;
        var result = new List<Metric>();
        cpu.Read(result, now);
        cpuTemperature.Collect(result, now);
        var ram = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        bool available = GlobalMemoryStatusEx(ref ram) && ram.Total > 0 && ram.Available <= ram.Total;
        var memory = new MetricOrigin("windows-memory", "system");
        var used = available ? ram.Total - ram.Available : 0;
        result.Add(Metric.Read("memory.used.percent", "number", "%", available ? 100.0 * used / ram.Total : null, now, memory));
        result.Add(Metric.Read("memory.used.bytes", "number", "B", Bytes(available ? used : null), now, memory));
        result.Add(Metric.Read("memory.total.bytes", "number", "B", Bytes(available ? ram.Total : null), now, memory));
        foreach (var volume in volumes)
        {
            ulong? total = null;
            ulong? occupied = null;
            try
            {
                var drive = new DriveInfo(volume);
                if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                {
                    long size = drive.TotalSize, free = drive.TotalFreeSpace;
                    if (size >= free && free >= 0)
                    {
                        total = (ulong)size;
                        occupied = (ulong)(size - free);
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            var disk = new MetricOrigin("windows-volume", "volume", volume[..1]);
            result.Add(Metric.Read("disk.used.bytes", "number", "B", Bytes(occupied), now, disk));
            result.Add(Metric.Read("disk.total.bytes", "number", "B", Bytes(total), now, disk));
        }
        if ((nvidia is not null || amd is not null) && now >= nextGpu)
        {
            var readings = nvidia?.Read(now) ?? [];
            amd?.Read(readings, now);
            result.AddRange(readings);
            gpu = readings.Any(value => value.Key == "gpu.total.percent" && value.Value is not null);
            temperature = readings.Any(value => value.Key == "gpu.temperature.celsius" && value.Value is not null);
            power = readings.Any(value => value.Key == "gpu.board.power.watts" && value.Value is not null);
            nextGpu = now.AddSeconds(2);
        }
        return result;
    }

    private static ulong? Bytes(ulong? value) => value <= 9_007_199_254_740_991UL ? value : null;

    public void Dispose()
    {
        cpu.Dispose();
        cpuTemperature.Dispose();
        nvidia?.Dispose();
        amd?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong Total, Available, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
