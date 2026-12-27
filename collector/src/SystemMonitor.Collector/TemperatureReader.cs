using LibreHardwareMonitor.Hardware;
using SystemMonitor.Baseline;

namespace SystemMonitor.Collector;

/// <summary>Temperatures through LibreHardwareMonitor. Any sensor may be missing; nothing here stops collection.</summary>
internal sealed class TemperatureReader : IDisposable
{
    private readonly Computer? _computer;
    private DateTime _nextDiskRead = DateTime.MinValue;

    public string? Problem { get; private set; }

    public TemperatureReader()
    {
        try
        {
            _computer = new Computer { IsCpuEnabled = true, IsGpuEnabled = true, IsStorageEnabled = true };
            _computer.Open();
        }
        catch (Exception e)
        {
            Problem = e.Message;
            _computer = null;
        }
    }

    public void Read(List<MetricValue> values)
    {
        if (_computer is null) return;
        // Once a minute, because each read sends a command to the drive.
        var readDisks = DateTime.UtcNow >= _nextDiskRead;
        if (readDisks) _nextDiskRead = DateTime.UtcNow.AddMinutes(1);

        var used = new HashSet<(string, string)>();
        foreach (var hardware in _computer.Hardware)
        {
            var (id, preferred) = hardware.HardwareType switch
            {
                HardwareType.Cpu => ("temperature.cpu", new[] { "CPU Package", "Core (Tctl/Tdie)", "Core (Tdie)", "Core (Tctl)" }),
                HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel => ("temperature.gpu", new[] { "GPU Core" }),
                HardwareType.Storage => ("temperature.disk", new[] { "Temperature", "Composite Temperature" }),
                _ => ("", Array.Empty<string>())
            };
            if (id == "" || (id == "temperature.disk" && !readDisks)) continue;
            try
            {
                hardware.Update();
                var readings = hardware.Sensors
                    .Where(s => s.SensorType == SensorType.Temperature && s.Value is > 0 and < 150
                                && !s.Name.Contains("Distance", StringComparison.OrdinalIgnoreCase)  // distance to TjMax, not a temperature
                                && !s.Name.Contains("Warning", StringComparison.OrdinalIgnoreCase)
                                && !s.Name.Contains("Critical", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (readings.Count == 0) continue;
                var sensor = preferred.Select(n => readings.FirstOrDefault(s => s.Name == n)).FirstOrDefault(s => s is not null)
                             ?? readings.MaxBy(s => s.Value)!;

                var instance = hardware.Name.Trim();
                for (var n = 2; !used.Add((id, instance)); n++) instance = $"{hardware.Name.Trim()} #{n}";
                values.Add(new(id, instance, sensor.Value!.Value));
            }
            catch (Exception e) { Problem = $"{hardware.Name}: {e.Message}"; }
        }
    }

    public void Dispose() => _computer?.Close();
}
