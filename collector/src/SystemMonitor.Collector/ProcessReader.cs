using System.Runtime.InteropServices;
using SystemMonitor.Baseline;

namespace SystemMonitor.Collector;

/// <summary>
/// Reads every process in one call. System.Diagnostics.Process cannot read the CPU time of
/// protected processes without elevation and does not expose I/O; this call gives both.
/// </summary>
internal sealed class ProcessReader
{
    private const int SystemProcessInformation = 5;
    private const uint LengthMismatch = 0xC0000004;
    private int _bufferSize = 1 << 20;
    private Dictionary<(long Pid, long Created), (long Cpu, long Io)> _previous = [];

    public List<ProcessUsage> Read(TimeSpan elapsed)
    {
        var snapshot = Snapshot();
        var cpuCapacity = elapsed.Ticks * (double)Environment.ProcessorCount;
        var usage = snapshot
            .Select(p =>
            {
                // A process first seen now has only its own lifetime total, which all falls in this interval
                // if it was created during it. Otherwise (first read) there is no rate yet.
                var isNew = !_previous.TryGetValue((p.Pid, p.Created), out var before);
                if (isNew && _previous.Count == 0) before = (p.Cpu, p.Io);
                return (p.Name, Cpu: p.Cpu - before.Cpu, Io: p.Io - before.Io, p.WorkingSet);
            })
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ProcessUsage(g.Key, g.Count(),
                Math.Clamp(g.Sum(p => p.Cpu) / cpuCapacity * 100, 0, 100),
                g.Sum(p => p.WorkingSet) / 1048576.0,
                Math.Max(0, g.Sum(p => p.Io)) / 1048576.0 / elapsed.TotalSeconds))
            .ToList();
        _previous = snapshot.ToDictionary(p => (p.Pid, p.Created), p => (p.Cpu, p.Io));
        return usage;
    }

    public static List<ProcessUsage> Top(List<ProcessUsage> all, int count) =>
        all.OrderByDescending(p => p.CpuPercent).Take(count)
            .Concat(all.OrderByDescending(p => p.MemoryMb).Take(count))
            .Concat(all.OrderByDescending(p => p.IoMbPerSecond).Take(count))
            .Distinct().ToList();

    private unsafe List<(long Pid, long Created, string Name, long Cpu, long Io, long WorkingSet)> Snapshot()
    {
        while (true)
        {
            var buffer = Marshal.AllocHGlobal(_bufferSize);
            try
            {
                var status = NtQuerySystemInformation(SystemProcessInformation, buffer, _bufferSize, out _);
                if (status == LengthMismatch && _bufferSize < 1 << 28) { _bufferSize *= 2; continue; }
                if (status != 0) throw new InvalidOperationException($"NtQuerySystemInformation failed: 0x{status:X8}");

                var result = new List<(long, long, string, long, long, long)>();
                var entry = (byte*)buffer;
                while (true)
                {
                    // Offsets of SYSTEM_PROCESS_INFORMATION on 64-bit Windows.
                    var pid = *(long*)(entry + 0x50);
                    var nameLength = *(ushort*)(entry + 0x38) / 2;
                    var namePointer = *(char**)(entry + 0x40);
                    if (pid != 0) // 0 is the idle process, not a program
                    {
                        var name = namePointer == null ? "System" : new string(namePointer, 0, nameLength);
                        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
                        result.Add((pid, *(long*)(entry + 0x20), name,
                            *(long*)(entry + 0x28) + *(long*)(entry + 0x30),   // user + kernel, 100 ns
                            *(long*)(entry + 0xE8) + *(long*)(entry + 0xF0),   // bytes read + written
                            *(long*)(entry + 0x90)));                          // working set
                    }
                    var next = *(uint*)entry;
                    if (next == 0) return result;
                    entry += next;
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    [DllImport("ntdll.dll")]
    private static extern uint NtQuerySystemInformation(int infoClass, nint buffer, int length, out int needed);
}
