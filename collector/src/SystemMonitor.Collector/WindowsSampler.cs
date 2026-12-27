using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using SystemMonitor.Baseline;

namespace SystemMonitor.Collector;

internal sealed partial class WindowsSampler : IDisposable
{
    private const string
        Performance = @"\Processor Information(_Total)\% Processor Performance",
        Committed = @"\Memory\% Committed Bytes In Use",
        PagesInput = @"\Memory\Pages Input/sec",
        DiskIdle = @"\PhysicalDisk(*)\% Idle Time",
        DiskReads = @"\PhysicalDisk(*)\Disk Reads/sec",
        DiskWrites = @"\PhysicalDisk(*)\Disk Writes/sec",
        DiskReadTime = @"\PhysicalDisk(*)\Avg. Disk sec/Read",
        DiskWriteTime = @"\PhysicalDisk(*)\Avg. Disk sec/Write",
        DiskQueue = @"\PhysicalDisk(*)\Current Disk Queue Length",
        DiskReadBytes = @"\PhysicalDisk(*)\Disk Read Bytes/sec",
        DiskWriteBytes = @"\PhysicalDisk(*)\Disk Write Bytes/sec",
        GpuEngine = @"\GPU Engine(*)\Utilization Percentage",
        GpuMemory = @"\GPU Adapter Memory(*)\Dedicated Usage";

    private readonly CollectorSettings _settings;
    private readonly ActivityClassifier _classifier;
    private readonly PdhQuery _pdh = new();
    private readonly ProcessReader _processes = new();
    private readonly TemperatureReader _temperatures = new();
    private long _lastTimestamp;
    private (ulong Idle, ulong Total) _cpu;
    private Dictionary<string, (long Received, long Sent)> _network = [];

    public WindowsSampler(CollectorSettings settings)
    {
        _settings = settings;
        _classifier = new(settings);
        foreach (var path in new[]
                 {
                     Performance, Committed, PagesInput, DiskIdle, DiskReads, DiskWrites, DiskReadTime,
                     DiskWriteTime, DiskQueue, DiskReadBytes, DiskWriteBytes, GpuEngine, GpuMemory
                 })
            _pdh.Add(path);
    }

    public IEnumerable<string> Problems =>
        _temperatures.Problem is { } p ? _pdh.Unavailable.Append("Temperatures: " + p) : _pdh.Unavailable;

    /// <summary>
    /// Null on the first call and after a long gap such as sleep, because rates need a recent previous reading.
    /// </summary>
    public Sample? Take()
    {
        var timestamp = Stopwatch.GetTimestamp();
        var hasPrevious = _lastTimestamp != 0;
        var elapsed = hasPrevious ? Stopwatch.GetElapsedTime(_lastTimestamp, timestamp) : TimeSpan.FromSeconds(1);
        _lastTimestamp = timestamp;

        var values = new List<MetricValue>();
        ReadCpu(values);
        ReadMemory(values);
        var videoDecode = _pdh.Collect() ? ReadCounters(values) : null;
        ReadDrives(values);
        ReadNetwork(values, elapsed);
        var processes = _processes.Read(elapsed);
        _temperatures.Read(values);

        if (!hasPrevious || elapsed.TotalSeconds > _settings.IntervalSeconds * 3) return null;

        var activity = _classifier.Classify(processes, videoDecode, SinceInput());
        return new Sample(DateTimeOffset.UtcNow, elapsed, activity, values, ProcessReader.Top(processes, _settings.TopProcesses));
    }

    private void ReadCpu(List<MetricValue> values)
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return;
        var total = kernel + user; // kernel time already includes idle time
        if (_cpu.Total != 0 && total > _cpu.Total)
            values.Add(new("cpu.usage", "", Math.Clamp(100.0 * (1 - (double)(idle - _cpu.Idle) / (total - _cpu.Total)), 0, 100)));
        _cpu = (idle, total);
    }

    private static void ReadMemory(List<MetricValue> values)
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (GlobalMemoryStatusEx(ref status) && status.TotalPhysical > 0)
            values.Add(new("memory.used", "", 100.0 * (status.TotalPhysical - status.AvailablePhysical) / status.TotalPhysical));
    }

    private double? ReadCounters(List<MetricValue> values)
    {
        void Single(string id, string path)
        {
            if (_pdh.Value(path) is { } v) values.Add(new(id, "", v));
        }
        Single("cpu.performance", Performance);
        Single("memory.committed", Committed);
        Single("memory.pages_input", PagesInput);

        List<(string Instance, double Value)> Disks(string path) => _pdh.Values(path).Where(d => d.Instance != "_Total").ToList();
        foreach (var (disk, idle) in Disks(DiskIdle)) values.Add(new("disk.active", disk, Math.Clamp(100 - idle, 0, 100)));
        foreach (var (disk, queue) in Disks(DiskQueue)) values.Add(new("disk.queue", disk, queue));
        foreach (var (disk, bytes) in Disks(DiskReadBytes)) values.Add(new("disk.read", disk, bytes / 1048576));
        foreach (var (disk, bytes) in Disks(DiskWriteBytes)) values.Add(new("disk.write", disk, bytes / 1048576));

        // Windows reports 0 latency when nothing was read or written. That is "no answer", not "fast".
        void Latency(string id, string timePath, string countPath)
        {
            var busy = Disks(countPath).Where(d => d.Value > 0).Select(d => d.Instance).ToHashSet();
            foreach (var (disk, seconds) in Disks(timePath))
                if (busy.Contains(disk)) values.Add(new(id, disk, seconds * 1000));
        }
        Latency("disk.read_latency", DiskReadTime, DiskReads);
        Latency("disk.write_latency", DiskWriteTime, DiskWrites);

        if (_pdh.Values(GpuMemory) is { Count: > 0 } memory)
            values.Add(new("gpu.memory_used", "", memory.Sum(m => m.Value) / 1048576));

        // One instance per process per engine: add processes together, then take the busiest engine,
        // which is how Task Manager arrives at its single GPU figure.
        var engines = _pdh.Values(GpuEngine)
            .Select(e => (Match: EngineName().Match(e.Instance), e.Value))
            .Where(e => e.Match.Success)
            .GroupBy(e => (Engine: e.Match.Groups["engine"].Value, Type: e.Match.Groups["type"].Value))
            .Select(g => (g.Key.Type, Usage: Math.Clamp(g.Sum(e => e.Value), 0, 100)))
            .ToList();
        if (engines.Count == 0) return null;
        values.Add(new("gpu.usage", "", engines.Max(e => e.Usage)));
        var decode = engines.Where(e => e.Type.StartsWith("Video", StringComparison.OrdinalIgnoreCase)
                                        && !e.Type.Contains("Encode", StringComparison.OrdinalIgnoreCase)
                                        && !e.Type.Contains("Processing", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Usage).DefaultIfEmpty(0).Max();
        values.Add(new("gpu.video_decode", "", decode));
        return decode;
    }

    private static void ReadDrives(List<MetricValue> values)
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady || drive.TotalSize == 0) continue;
                var name = drive.Name.TrimEnd('\\');
                values.Add(new("disk.free", name, 100.0 * drive.TotalFreeSpace / drive.TotalSize));
                values.Add(new("disk.free_mb", name, drive.TotalFreeSpace / 1048576.0));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { } // for example a locked BitLocker drive
        }
    }

    private void ReadNetwork(List<MetricValue> values, TimeSpan elapsed)
    {
        var current = new Dictionary<string, (long Received, long Sent)>();
        long received = 0, sent = 0;
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                // Only adapters with a gateway, so Hyper-V and WSL virtual adapters are not counted twice.
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.GetIPProperties().GatewayAddresses.Count == 0) continue;
                var statistics = adapter.GetIPStatistics();
                var now = (statistics.BytesReceived, statistics.BytesSent);
                current[adapter.Id] = now;
                if (_network.TryGetValue(adapter.Id, out var before) && now.BytesReceived >= before.Received && now.BytesSent >= before.Sent)
                {
                    received += now.BytesReceived - before.Received;
                    sent += now.BytesSent - before.Sent;
                }
            }
        }
        catch (NetworkInformationException) { return; } // an adapter disappeared while it was being read
        _network = current;
        if (current.Count == 0) return;
        values.Add(new("network.received", "", received / 1048576.0 / elapsed.TotalSeconds));
        values.Add(new("network.sent", "", sent / 1048576.0 / elapsed.TotalSeconds));
    }

    private static TimeSpan SinceInput()
    {
        var info = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        return GetLastInputInfo(ref info)
            ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time))
            : TimeSpan.Zero;
    }

    public void Dispose()
    {
        _pdh.Dispose();
        _temperatures.Dispose();
    }

    // Example: pid_1234_luid_0x00000000_0x0000C1A2_phys_0_eng_3_engtype_VideoDecode
    [GeneratedRegex(@"(?<engine>luid_.+_eng_\d+)_engtype_(?<type>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex EngineName();

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtended;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput { public uint Size, Time; }

    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInput info);
}
