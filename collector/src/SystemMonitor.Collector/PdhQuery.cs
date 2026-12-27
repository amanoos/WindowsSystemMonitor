using System.Runtime.InteropServices;

namespace SystemMonitor.Collector;

/// <summary>
/// Windows performance counters through pdh.dll. PdhAddEnglishCounter is used so that counter
/// names work on any display language, and wildcards pick up new GPU engines as they appear.
/// </summary>
internal sealed class PdhQuery : IDisposable
{
    private const uint FormatDouble = 0x200, NoCap100 = 0x8000, MoreData = 0x800007D2;
    private readonly nint _query;
    private readonly Dictionary<string, nint> _counters = [];

    public PdhQuery() => Check(PdhOpenQueryW(null, 0, out _query));

    /// <summary>Counters that this PC does not have, with the reason.</summary>
    public List<string> Unavailable { get; } = [];

    public void Add(string path)
    {
        var status = PdhAddEnglishCounterW(_query, path, 0, out var counter);
        if (status == 0) _counters[path] = counter;
        else Unavailable.Add($"{path} (0x{status:X8})");
    }

    public bool Collect() => PdhCollectQueryData(_query) == 0;

    /// <summary>One value, or null when it is unavailable.</summary>
    public double? Value(string path)
    {
        if (!_counters.TryGetValue(path, out var counter)) return null;
        return PdhGetFormattedCounterValue(counter, FormatDouble | NoCap100, 0, out var value) == 0 && value.Status <= 1
            ? value.Double : null;
    }

    /// <summary>Every instance of a wildcard counter.</summary>
    public unsafe List<(string Instance, double Value)> Values(string path)
    {
        var result = new List<(string, double)>();
        if (!_counters.TryGetValue(path, out var counter)) return result;

        // The number of instances can grow between the size call and the read, so allow a few tries.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            uint size = 0, count = 0;
            if (PdhGetFormattedCounterArrayW(counter, FormatDouble | NoCap100, ref size, ref count, 0) != MoreData) return result;
            size += 4096;
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                var status = PdhGetFormattedCounterArrayW(counter, FormatDouble | NoCap100, ref size, ref count, buffer);
                if (status == MoreData) continue;
                if (status != 0) return result;
                var items = new ReadOnlySpan<CounterItem>((void*)buffer, (int)count);
                foreach (var item in items)
                    if (item.Value.Status <= 1 && Marshal.PtrToStringUni(item.Name) is { } name)
                        result.Add((name, item.Value.Double));
                return result;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return result;
    }

    public void Dispose() => PdhCloseQuery(_query);

    private static void Check(uint status)
    {
        if (status != 0) throw new InvalidOperationException($"PDH error 0x{status:X8}");
    }

    // 64-bit layout: the status is padded to 8 bytes before the value.
    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct CounterValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double Double;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem
    {
        public nint Name;
        public CounterValue Value;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQueryW(string? source, nint userData, out nint query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounterW(nint query, string path, nint userData, out nint counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterValue(nint counter, uint format, nint type, out CounterValue value);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint size, ref uint count, nint items);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(nint query);
}
