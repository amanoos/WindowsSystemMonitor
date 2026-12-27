using PerfAlerts.App;
using PerfAlerts.Core;
using PerfAlerts.Data;
using Monitor = PerfAlerts.Data.Monitor;

const string Usage = """
    PerfAlerts                     Watch the collector's database and alert
    PerfAlerts --demo              Play made-up slowdowns (nothing is recorded)
    PerfAlerts --test-notification Show one notification and exit
    PerfAlerts --unregister        Remove the registry entry used for notifications

    --db <path>      The collector's metrics.db, if it is not in the usual place
    --no-toast       Print alerts only
    """;

string? databasePath = null, mode = null;
var toast = true;
for (var i = 0; i < args.Length; i++)
    switch (args[i])
    {
        case "--demo" or "--test-notification" or "--unregister" when mode is null: mode = args[i]; break;
        case "--no-toast": toast = false; break;
        case "--db" when i + 1 < args.Length: databasePath = args[++i]; break;
        default: Console.Error.WriteLine(Usage); return 1;
    }

if (mode == "--unregister") { ToastSink.Unregister(); return 0; }

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

ToastSink? toasts = null;
if (toast)
    try { toasts = new ToastSink(); }
    catch (Exception e) when (mode != "--test-notification") { Console.Error.WriteLine($"Notifications are not available, printing only: {e.Message}"); }

if (mode == "--test-notification")
{
    if (toasts is null) { Console.Error.WriteLine(Usage); return 1; }
    toasts.Show("Test: Windows System Monitor", "This is what an alert looks like.", "The reason goes here.", "test");
    await Task.Delay(1000); // let Windows pick it up before the program ends
    return 0;
}

var sinks = new List<IAlertSink> { new ConsoleSink() };
if (toasts is not null) sinks.Add(toasts);

try
{
    if (mode == "--demo")
    {
        Console.WriteLine("Demo with made-up data, about 70 minutes played in under a minute. Ctrl+C stops it.");
        await new Monitor(new DemoSource(TimeSpan.FromMilliseconds(40)), new AlertEngine(new SampleBaseline()), sinks, Console.Error.WriteLine)
        { DontNotifyOlderThan = null }.RunAsync(stop.Token);
    }
    else await WatchAsync();
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
return 0;

async Task WatchAsync()
{
    // A second copy would show every alert twice.
    using var single = new Mutex(true, @"Local\WindowsSystemMonitor.Alerts", out var first);
    if (!first) { Console.Error.WriteLine("The alerts program is already running."); return; }

    databasePath ??= MetricsDatabase.DefaultPath;
    var database = new MetricsDatabase(databasePath);
    var history = new AlertsDatabase(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "alerts.db"));
    history.CloseLeftovers(DateTimeOffset.UtcNow);
    sinks.Insert(0, history);

    var baseline = new DatabaseBaseline(database);
    var source = new DatabaseSource(database, TimeSpan.FromSeconds(5), TimeProvider.System, (message, isProblem) =>
    {
        Console.WriteLine(message);
        if (isProblem) toasts?.Show("Not monitoring", message, "", "collector");
    });

    DateTimeOffset nextRefresh = default, nextDrift = default;
    Monitor? monitor = null;
    monitor = new Monitor(source, new AlertEngine(baseline), sinks, Console.Error.WriteLine)
    {
        BeforeSample = async cancellationToken =>
        {
            var now = DateTimeOffset.UtcNow;
            if (now >= nextRefresh)
            {
                baseline.Refresh();
                nextRefresh = now.AddMinutes(5);
            }
            if (now >= nextDrift)
            {
                nextDrift = now.AddDays(1);
                var found = DriftCheck.Run(database.ReadDrifts(), database.ReadSamples(now.AddDays(-1), limit: 20_000), now).ToList();
                var known = history.SyncDrift(found, now);
                foreach (var alert in found.Where(a => !known.Contains((a.RuleId, a.Instance))))
                    await monitor!.PublishAsync(alert, cancellationToken);
            }
        },
    };
    Console.WriteLine($"Watching {databasePath}. Ctrl+C stops it.");
    await monitor.RunAsync(stop.Token);
}
