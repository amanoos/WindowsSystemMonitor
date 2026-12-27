using DesktopHealth.Dashboard.Health;

namespace DesktopHealth.Dashboard.Data;

/// <summary>Where the page gets its readings and normal ranges from.</summary>
public interface IMetricSource
{
    Task<SystemSnapshot> GetSnapshotAsync(TimeSpan window, CancellationToken cancellationToken = default);
}

public enum DataSourceMode
{
    /// <summary>The collector's database when it exists, sample data otherwise.</summary>
    Auto,
    Sample,
    Collector
}

public class DataOptions
{
    public DataSourceMode Source { get; set; } = DataSourceMode.Auto;

    /// <summary>The collector's SQLite file. Environment variables such as %LOCALAPPDATA% are expanded.</summary>
    public string DatabasePath { get; set; } = @"%LOCALAPPDATA%\WindowsSystemMonitor\metrics.db";

    /// <summary>Free disk space has no learned range, so it uses fixed limits. They match the alerts program's
    /// "disk-space" rule, so that the page and the alerts agree. All three are guesses.</summary>
    public double DiskFreeDriftingGb { get; set; } = 25;
    public double DiskFreeDegradedGb { get; set; } = 8;

    /// <summary>Drives with at least this share free are fine however small they are.</summary>
    public double DiskFreeOnlyBelowPercent { get; set; } = 15;

    /// <param name="driveSizeGb">Null when unknown; then only the fixed limits apply.</param>
    public NormalRange FreeSpaceRange(double? driveSizeGb)
    {
        var low = driveSizeGb is { } size ? Math.Min(DiskFreeDriftingGb, size * DiskFreeOnlyBelowPercent / 100) : DiskFreeDriftingGb;
        return new NormalRange(low, driveSizeGb ?? low, low - Math.Min(DiskFreeDegradedGb, low));
    }

    public string ExpandedDatabasePath => Environment.ExpandEnvironmentVariables(DatabasePath);
}
