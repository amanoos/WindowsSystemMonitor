namespace PerfAlerts.Core;

/// <summary>
/// Picks the likeliest reason from the last few minutes of samples. It reports what was using the resource
/// at the time, which is strong evidence but not proof.
/// </summary>
public static class CauseFinder
{
    // GUESS: share a program needs, out of the programs listed, before it is named as the reason.
    // The collector lists only the top few, so this is not a share of the whole machine.
    private const double DominantShare = 0.35;

    public static Cause Find(Rule rule, string instance, IReadOnlyList<Sample> history) => rule.CauseKind switch
    {
        CauseKind.Cpu => ByProcess(history, p => p.CpuPercent, v => $"{v:0}% of the CPU", "CPU", minimum: 5),
        CauseKind.Memory => ByProcess(history, p => p.MemoryMb, FormatMemory, "memory", minimum: 200),
        CauseKind.Disk => Disk(history),
        CauseKind.Throttling => Throttling(history),
        CauseKind.Temperature => Temperature(rule, history),
        CauseKind.DiskSpace => new($"Drive {instance} is nearly full. Windows slows down when it has no room for the page file, updates and temporary files.", Confidence.Likely),
        _ => new("No reason found.", Confidence.Unknown),
    };

    private static Cause Disk(IReadOnlyList<Sample> history)
    {
        // Out of memory shows up as a slow disk, because Windows swaps memory to it.
        if (Average(history, Metrics.MemoryUsed) is >= 93)
            return new("Memory is almost full, so Windows is probably swapping it to disk.", Confidence.Likely, "memory-full");
        var cause = ByProcess(history, p => p.IoMbPerSec, v => $"{v:0.#} MB/s of disk or network traffic", "disk traffic", minimum: 1);
        return cause.Confidence == Confidence.Unknown
            ? new("Very little is being read or written, yet the disk is slow to answer. The drive itself may be failing or asleep, so check its health.", Confidence.Possible)
            : cause;
    }

    private static Cause Throttling(IReadOnlyList<Sample> history)
    {
        var temperature = Average(history, Metrics.CpuTemperature);
        return temperature switch
        {
            >= 85 => new($"The CPU is slowing itself down because it is hot ({temperature:0} °C). Check fans, dust and airflow.", Confidence.Likely, "cpu-hot"),
            not null => new($"The CPU is only {temperature:0} °C, so heat is unlikely. A power limit or the Windows power plan may be holding it back.", Confidence.Possible),
            _ => new("The CPU is being held back by heat or a power limit. No temperature reading is available to tell which.", Confidence.Possible),
        };
    }

    private static Cause Temperature(Rule rule, IReadOnlyList<Sample> history)
    {
        if (rule.MetricId == Metrics.GpuTemperature)
            return new("The graphics card is working hard or not getting enough cooling.", Confidence.Possible);
        if (Average(history, Metrics.CpuUsage) is < 30)
            return new("The CPU is hot without much work to do, which points to cooling: a stopped fan, dust or a loose cooler.", Confidence.Likely);
        var busiest = ByProcess(history, p => p.CpuPercent, v => $"{v:0}% of the CPU", "CPU", minimum: 5);
        return busiest with { Text = "Heavy work is heating the CPU. " + busiest.Text };
    }

    private static Cause ByProcess(IReadOnlyList<Sample> history, Func<ProcessUsage, double> usage,
        Func<double, string> format, string resource, double minimum)
    {
        var samples = history.Where(s => s.Processes.Count > 0).ToList();
        if (samples.Count == 0) return new("No program details were recorded, so the reason is unknown.", Confidence.Unknown);

        // Average over the window, so a program that was busy for one sample doesn't get the blame.
        // The collector already adds up programs that run as many processes, such as browsers.
        var totals = samples
            .SelectMany(s => s.Processes)
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Usage: g.Sum(usage) / samples.Count))
            .OrderByDescending(p => p.Usage)
            .ToList();

        var top = totals[0];
        if (top.Usage < minimum) return new($"No program stands out as using much {resource}.", Confidence.Unknown);
        if (top.Usage / totals.Sum(p => p.Usage) >= DominantShare)
            return new($"{top.Name} is using {format(top.Usage)}.", Confidence.Likely);

        var several = totals.Take(3).Where(p => p.Usage >= minimum).Select(p => $"{p.Name} ({format(p.Usage)})");
        return new($"No single program is to blame. The biggest users are {string.Join(", ", several)}.", Confidence.Possible);
    }

    private static double? Average(IReadOnlyList<Sample> history, string metric)
    {
        var values = history.Select(s => s.Highest(metric)).OfType<double>().ToList();
        return values.Count == 0 ? null : values.Average();
    }

    private static string FormatMemory(double mb) => mb >= 1024 ? $"{mb / 1024:0.#} GB of memory" : $"{mb:0} MB of memory";
}
