using System.Runtime.InteropServices;

namespace NexaPanel.Agent.Metrics;

internal sealed class ProcessorCounters : IDisposable
{
    private readonly nint query;
    private readonly nint total;
    private readonly List<Counter> logical = [];
    private readonly int? physicalCores;
    private (ulong Idle, ulong Total)? previousTimes;
    public int TotalCount { get; }
    public bool HasLogical => logical.Any(item => item.Handle != 0);
    private sealed record Counter(string Id, nint Handle);
    private sealed record LogicalItem(string Id, double? Percent);
    private sealed record LogicalBatch(string SampleId, int Offset, int Total,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        int? PhysicalCores, LogicalItem[] Items);

    public ProcessorCounters()
    {
        TotalCount = (int)GetActiveProcessorCount(ushort.MaxValue);
        if (PdhOpenQueryW(null, 0, out query) != 0) return;
        total = Add(@"\Processor Information(_Total)\% Processor Time");
        if (TotalCount is < 1 or > 256) return;
        physicalCores = CountPhysical(TotalCount);
        for (ushort group = 0; group < GetActiveProcessorGroupCount(); group++)
        {
            for (int index = 0; index < GetActiveProcessorCount(group); index++)
            {
                string instance = FormattableString.Invariant($"{group},{index}");
                logical.Add(new Counter(FormattableString.Invariant($"g{group}-p{index}"),
                    Add($@"\Processor Information({instance})\% Processor Time")));
            }
        }
    }

    private nint Add(string path) => PdhAddEnglishCounterW(query, path, 0, out var handle) == 0 ? handle : 0;
    public void Sample()
    {
        if (query != 0) PdhCollectQueryData(query);
        previousTimes = SystemTimes();
    }

    public void Read(List<Metric> result, DateTime now)
    {
        bool valid = query != 0 && PdhCollectQueryData(query) == 0;
        var origin = new MetricOrigin("windows-pdh", "system");
        var items = logical.Select(item => new LogicalItem(item.Id, valid ? Value(item.Handle) : null)).ToArray();
        double? usage = valid ? Value(total) : null;
        if (usage is null && items.Length == TotalCount && items.Length > 0 && items.All(item => item.Percent.HasValue))
            usage = items.Average(item => item.Percent!.Value);
        var times = SystemTimes();
        var totalOrigin = origin;
        if (usage is null && times is { } next && previousTimes is { } previous &&
            next.Total > previous.Total && next.Idle >= previous.Idle)
        {
            double elapsed = next.Total - previous.Total;
            double idle = next.Idle - previous.Idle;
            if (idle <= elapsed)
            {
                usage = 100 * (1 - idle / elapsed);
                totalOrigin = new("windows-system-times", "system");
            }
        }
        previousTimes = times;
        result.Add(Metric.Read("cpu.total.percent", "number", "%", usage, now, totalOrigin));
        if (items.Length == 0 || !items.Any(item => item.Percent.HasValue))
        {
            result.Add(Metric.Read("cpu.logical.load", "logical_load", "%", null, now, origin));
            return;
        }
        string sample = Guid.NewGuid().ToString("N");
        const int chunkSize = 12;
        for (int offset = 0; offset < items.Length; offset += chunkSize)
        {
            var batch = new LogicalBatch(sample, offset, items.Length, physicalCores,
                items[offset..Math.Min(offset + chunkSize, items.Length)]);
            result.Add(Metric.Read("cpu.logical.load", "logical_load", "%", batch, now, origin));
        }
    }

    private static double? Value(nint counter) => counter != 0 &&
        PdhGetFormattedCounterValue(counter, 0x200, 0, out var value) == 0 && value.Status <= 1 && double.IsFinite(value.Value)
            ? Math.Clamp(value.Value, 0, 100) : null;

    private static (ulong Idle, ulong Total)? SystemTimes()
    {
        // GetSystemTimes covers only the calling thread's primary group on multi-group systems.
        return GetActiveProcessorGroupCount() == 1 && GetSystemTimes(out var idle, out var kernel, out var user)
            ? (idle, kernel + user) : null;
    }

    private static int? CountPhysical(int logicalCount)
    {
        uint length = 0;
        GetLogicalProcessorInformationEx(0, 0, ref length);
        if (length is < 8 or > 65536) return null;
        nint buffer = Marshal.AllocHGlobal((int)length);
        try
        {
            if (!GetLogicalProcessorInformationEx(0, buffer, ref length)) return null;
            int count = 0;
            for (int offset = 0; offset < length;)
            {
                if (length - offset < 8) return null;
                int size = Marshal.ReadInt32(buffer, offset + 4);
                if (size < 8 || size > length - offset) return null;
                if (Marshal.ReadInt32(buffer, offset) == 0) ++count;
                offset += size;
            }
            return count >= 1 && count <= logicalCount ? count : null;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Dispose()
    {
        if (query != 0) PdhCloseQuery(query);
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct FormattedValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double Value;
    }

    [DllImport("pdh.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? source, nuint userData, out nint query);
    [DllImport("pdh.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(nint query, string path, nuint userData, out nint counter);
    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(nint counter, uint format, nint type, out FormattedValue value);
    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(nint query);
    [DllImport("kernel32.dll")]
    private static extern uint GetActiveProcessorCount(ushort group);
    [DllImport("kernel32.dll")]
    private static extern ushort GetActiveProcessorGroupCount();
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, nint buffer, ref uint length);
}
