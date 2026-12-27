using System.Text.Json;

namespace SystemMonitor.Baseline;

/// <summary>
/// Every default here is a starting guess, not something measured on this machine.
/// Override any of them in collector.json, next to the executable.
/// </summary>
public sealed class CollectorSettings
{
    public int IntervalSeconds { get; set; } = 10;
    public int TopProcesses { get; set; } = 5;
    public int RetentionDays { get; set; } = 35;
    public int BaselineEveryMinutes { get; set; } = 60;

    // When a normal range may be used, and when it stops moving.
    public int MinSamples { get; set; } = 720;
    public int MinDays { get; set; } = 3;
    public int FreezeDays { get; set; } = 7;
    public int FreezeAfterCalendarDays { get; set; } = 28;
    public int RollingDays { get; set; } = 7;

    // How the current activity is recognised.
    public int IdleAfterSeconds { get; set; } = 300;
    public double BuildingMinCpuPercent { get; set; } = 5;
    public double RippingMinCpuPercent { get; set; } = 1;
    public double RippingMinIoMbPerSecond { get; set; } = 0.1;
    public double WatchingMinVideoDecodePercent { get; set; } = 1;
    public double WatchingMinPlayerCpuPercent { get; set; } = 1;
    public string[] BuildProcesses { get; set; } =
        ["dotnet", "MSBuild", "VBCSCompiler", "csc", "node", "esbuild", "cl", "link", "cargo", "rustc", "claude"];
    public string[] RipProcesses { get; set; } =
        ["FlacRipper"];
    public string[] VideoProcesses { get; set; } =
        ["vlc", "mpc-hc64", "mpc-be64", "mpv", "PotPlayerMini64", "Video.UI"];

    /// <summary>Empty means %LOCALAPPDATA%\WindowsSystemMonitor\metrics.db.</summary>
    public string DatabasePath { get; set; } = "";

    public string ResolveDatabasePath() => DatabasePath.Length > 0
        ? Environment.ExpandEnvironmentVariables(DatabasePath)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WindowsSystemMonitor", "metrics.db");

    public static CollectorSettings Load(string path)
    {
        var settings = File.Exists(path)
            ? JsonSerializer.Deserialize<CollectorSettings>(File.ReadAllText(path), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            }) ?? new()
            : new();
        settings.Validate();
        return settings;
    }

    public void Validate()
    {
        if (IntervalSeconds < 1 || TopProcesses < 1 || BaselineEveryMinutes < 1 || MinSamples < 1 ||
            MinDays < 1 || RollingDays < 1)
            throw new InvalidDataException("collector.json: intervals, counts and day limits must be at least 1.");
        if (FreezeDays < MinDays)
            throw new InvalidDataException("collector.json: FreezeDays must be at least MinDays.");
        if (RetentionDays <= FreezeAfterCalendarDays || RetentionDays <= RollingDays)
            throw new InvalidDataException(
                "collector.json: RetentionDays must be longer than FreezeAfterCalendarDays and RollingDays.");
    }
}
