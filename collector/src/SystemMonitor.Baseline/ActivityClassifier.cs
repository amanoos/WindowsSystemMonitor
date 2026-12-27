namespace SystemMonitor.Baseline;

public static class Activity
{
    public const string Building = "building", Ripping = "ripping", Watching = "watching",
        Idle = "idle", General = "general", All = "all";
    public static readonly string[] Baselines = [All, Building, Ripping, Watching, Idle, General];
}

/// <summary>
/// Guesses what the machine is being used for. An open program is not enough: it must be
/// doing work, because compilers and media players often sit in the background.
/// </summary>
public sealed class ActivityClassifier(CollectorSettings settings)
{
    private readonly HashSet<string> _build = new(settings.BuildProcesses, StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _rip = new(settings.RipProcesses, StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _video = new(settings.VideoProcesses, StringComparer.OrdinalIgnoreCase);

    public string Classify(IReadOnlyCollection<ProcessUsage> processes, double? videoDecodePercent, TimeSpan sinceInput)
    {
        if (processes.Where(p => _build.Contains(p.Name)).Sum(p => p.CpuPercent) >= settings.BuildingMinCpuPercent)
            return Activity.Building;

        var ripping = processes.Where(p => _rip.Contains(p.Name)).ToList();
        if (ripping.Sum(p => p.CpuPercent) >= settings.RippingMinCpuPercent ||
            ripping.Sum(p => p.IoMbPerSecond) >= settings.RippingMinIoMbPerSecond)
            return Activity.Ripping;

        if (videoDecodePercent >= settings.WatchingMinVideoDecodePercent ||
            processes.Where(p => _video.Contains(p.Name)).Sum(p => p.CpuPercent) >= settings.WatchingMinPlayerCpuPercent)
            return Activity.Watching;

        // Deliberately ignores CPU load: a runaway process on an unattended PC should stand out against idle.
        return sinceInput.TotalSeconds >= settings.IdleAfterSeconds ? Activity.Idle : Activity.General;
    }
}
