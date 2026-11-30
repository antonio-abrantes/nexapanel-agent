using System.ComponentModel;
using System.Security;
using LibreHardwareMonitor.Hardware;

namespace NexaPanel.Agent.Metrics;

internal sealed class CpuPackageTemperature : IDisposable
{
    internal const string AverageKey = "cpu.cores.average.temperature.celsius";
    internal const string HeadroomKey = "cpu.thermal.headroom.celsius";
    internal const string TjMaxKey = "cpu.package.tjmax.celsius";
    private const string PackageKey = "cpu.package.temperature.celsius";
    private const string DistanceSuffix = " Distance to TjMax";
    private const string Provider = "librehardwaremonitor";

    private Computer? computer;
    private DateTime nextRead;
    private float? package, average, headroom, tjMax;
    public bool Available => package.HasValue || average.HasValue;

    public void Collect(List<Metric> values, DateTime now)
    {
        if (now < nextRead) return;
        nextRead = now.AddSeconds(2);
        float? currentPackage = null, currentAverage = null, currentHeadroom = null, currentTjMax = null;
        try
        {
            if (computer is null)
            {
                computer = new Computer { IsCpuEnabled = true };
                computer.Open();
            }
            var cpu = computer.Hardware.FirstOrDefault(device => device.HardwareType == HardwareType.Cpu);
            if (cpu is not null)
            {
                cpu.Update();
                foreach (var sensor in cpu.Sensors)
                {
                    if (sensor.SensorType != SensorType.Temperature || sensor.Value is not float value ||
                        value is not (>= -40 and <= 150)) continue;

                    if (sensor.Name.Equals("CPU Package", StringComparison.Ordinal))
                    {
                        currentPackage = value;
                        var limit = sensor.Parameters.FirstOrDefault(parameter =>
                            parameter.Name.Equals("TjMax [°C]", StringComparison.Ordinal))?.DefaultValue;
                        if (limit is >= 1 and <= 150) currentTjMax = limit;
                    }
                    else if (sensor.Name.Equals("Core Average", StringComparison.Ordinal))
                        currentAverage = value;
                    else if (sensor.Name.EndsWith(DistanceSuffix, StringComparison.Ordinal))
                        currentHeadroom = Math.Min(currentHeadroom ?? value, value);
                }
            }
        }
        catch (Exception exception) when (IsSensorError(exception))
        {
            Dispose();
            nextRead = now.AddSeconds(30);
        }

        Publish(values, now, PackageKey, "package", package, currentPackage);
        Publish(values, now, AverageKey, "cores-average", average, currentAverage);
        Publish(values, now, HeadroomKey, "thermal-headroom", headroom, currentHeadroom);
        Publish(values, now, TjMaxKey, "tjmax", tjMax, currentTjMax);
        package = currentPackage;
        average = currentAverage;
        headroom = currentHeadroom;
        tjMax = currentTjMax;
    }

    private static void Publish(List<Metric> values, DateTime now, string key, string sensorId,
        float? previous, float? current)
    {
        if (previous.HasValue || current.HasValue)
            values.Add(Metric.Read(key, "number", "°C", current, now, new(Provider, "cpu_package", "cpu-0", sensorId)));
    }

    private static bool IsSensorError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException or Win32Exception
            or InvalidOperationException or NotSupportedException;

    public void Dispose()
    {
        var device = computer;
        computer = null;
        try { device?.Close(); }
        catch (Exception exception) when (IsSensorError(exception)) { }
    }
}
