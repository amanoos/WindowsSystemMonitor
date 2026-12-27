using System.Runtime.CompilerServices;
using PerfAlerts.Core;

namespace PerfAlerts.Data;

/// <summary>Follows metrics.db as the collector adds to it.</summary>
/// <param name="status">Called with a plain message when data stops or starts arriving.</param>
public sealed class DatabaseSource(MetricsDatabase database, TimeSpan poll, TimeProvider time, Action<string, bool> status) : ISampleSource
{
    // Long enough to fill the longest rule window (20 minutes) straight after a start.
    private static readonly TimeSpan Warmup = TimeSpan.FromMinutes(25);
    private static readonly TimeSpan SilenceLimit = TimeSpan.FromMinutes(5);

    public async IAsyncEnumerable<Sample> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var last = time.GetUtcNow() - Warmup;
        var emptyPolls = 0;
        var checkedVersion = false;
        while (true)
        {
            IReadOnlyList<Sample> samples = [];
            string? problem = null;
            if (!database.Exists) problem = "The collector's database doesn't exist yet.";
            else
                try
                {
                    if (!checkedVersion) { database.CheckVersion(); checkedVersion = true; }
                    samples = database.ReadSamples(last);
                }
                catch (Microsoft.Data.Sqlite.SqliteException e) { problem = $"Reading the collector's database failed: {e.Message}"; }

            foreach (var sample in samples)
            {
                last = sample.Timestamp;
                yield return sample;
            }
            if (samples.Count > 0)
            {
                if (emptyPolls * poll >= SilenceLimit) status("Samples are arriving again.", false);
                emptyPolls = 0;
            }
            else
            {
                // Count polls, not clock time: this program sleeps when the PC does, and that isn't a fault.
                emptyPolls++;
                if (emptyPolls * poll >= SilenceLimit && (emptyPolls - 1) * poll < SilenceLimit)
                    status(problem ?? "The collector has stopped sending samples, so performance is not being watched.", true);
            }
            await Task.Delay(poll, time, cancellationToken);
        }
    }
}

/// <summary>Connects a source, the rules and the places alerts go.</summary>
public sealed class Monitor(ISampleSource source, AlertEngine engine, IReadOnlyList<IAlertSink> sinks, Action<string>? log = null)
{
    /// <summary>Alerts older than this come from catching up on history. Record them, but don't interrupt anyone.</summary>
    public TimeSpan? DontNotifyOlderThan { get; init; } = TimeSpan.FromMinutes(2);

    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Runs before each sample, for example to refresh the normal ranges.</summary>
    public Func<CancellationToken, Task>? BeforeSample { get; init; }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await foreach (var sample in source.ReadAsync(cancellationToken))
        {
            if (BeforeSample is not null) await BeforeSample(cancellationToken);
            foreach (var alert in engine.Process(sample))
            {
                var stale = DontNotifyOlderThan is { } limit && Time.GetUtcNow() - alert.Timestamp > limit;
                await PublishAsync(stale ? alert with { Notify = false } : alert, cancellationToken);
            }
        }
    }

    public async Task PublishAsync(Alert alert, CancellationToken cancellationToken)
    {
        foreach (var sink in sinks)
            try { await sink.PublishAsync(alert, cancellationToken); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // One broken output, such as notifications being turned off, must not stop the others.
                log?.Invoke($"{sink.GetType().Name} failed: {e.Message}");
            }
    }
}
