using System.Diagnostics;
using SystemMonitor.Baseline;
using SystemMonitor.Collector;

var settings = CollectorSettings.Load(Path.Combine(AppContext.BaseDirectory, "collector.json"));
var path = settings.ResolveDatabasePath();
const string RunningName = @"Local\WindowsSystemMonitor.Collector", StopName = @"Local\WindowsSystemMonitor.Collector.Stop";

switch (args.FirstOrDefault() ?? "run")
{
    case "probe": return Probe();
    case "run":
        if (args.Contains("--background")) Background.Detach(Path.Combine(Path.GetDirectoryName(path)!, "collector.log"));
        return await Run();
    case "stop": return Stop();
    case "autostart": return Background.Autostart(args.ElementAtOrDefault(1));
    case "status": return Status();
    case "relearn": return Relearn();
    default:
        Console.WriteLine("""
            probe    take one reading, print it, store nothing
            run      collect until Ctrl+C or "stop" (default); add --background to hide the window
            stop     stop the collector, also one running in the background
            autostart on | off | status    start in the background when you sign in to Windows
            status   print the normal ranges learned so far
            relearn  forget the learned normal and start again from now
            """);
        return 1;
}

int Probe()
{
    using var sampler = new WindowsSampler(settings);
    sampler.Take();
    Thread.Sleep(2000);
    var sample = sampler.Take();
    if (sample is null) { Console.Error.WriteLine("No reading."); return 1; }

    Console.WriteLine($"Activity looks like: {sample.Activity}\n");
    foreach (var v in sample.Values)
        Console.WriteLine($"{v.Id,-20} {v.Instance,-28} {v.Value,12:N2} {MetricCatalog.All[v.Id].Unit}");
    Console.WriteLine($"\n{"Process",-32} {"CPU %",8} {"Memory MB",12} {"I/O MB/s",10}");
    foreach (var p in sample.TopProcesses)
        Console.WriteLine($"{p.Name + (p.Instances > 1 ? $" x{p.Instances}" : ""),-32} {p.CpuPercent,8:N1} {p.MemoryMb,12:N0} {p.IoMbPerSecond,10:N2}");

    var missing = MetricCatalog.All.Keys.Except(sample.Values.Select(v => v.Id)).ToList();
    if (missing.Count > 0) Console.WriteLine($"\nNot available: {string.Join(", ", missing)}");
    foreach (var problem in sampler.Problems) Console.WriteLine($"  {problem}");
    if (!Environment.IsPrivilegedProcess)
        Console.WriteLine("Not running as administrator, so CPU temperature is probably missing.");
    return 0;
}

async Task<int> Run()
{
    using var single = new Mutex(true, RunningName, out var first);
    if (!first) { Console.Error.WriteLine("The collector is already running."); return 1; }

    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    using var stopRequest = new EventWaitHandle(false, EventResetMode.AutoReset, StopName);
    var waiting = ThreadPool.RegisterWaitForSingleObject(stopRequest, (_, _) => stop.Cancel(), null, Timeout.Infinite, true);

    // A monitor should not compete with the work it is measuring.
    using (var self = Process.GetCurrentProcess()) self.PriorityClass = ProcessPriorityClass.BelowNormal;

    using var store = new MetricStore(path, settings);
    store.SetInfo("elevated", Environment.IsPrivilegedProcess ? "1" : "0");
    store.SetInfo("logical_cpus", Environment.ProcessorCount.ToString());
    using var sampler = new WindowsSampler(settings);
    var calculator = new BaselineCalculator(settings);
    foreach (var problem in sampler.Problems) Console.WriteLine($"Not available: {problem}");
    Console.WriteLine($"{DateTime.Now:s} Collecting every {settings.IntervalSeconds} s into {path}. Press Ctrl+C or run \"stop\" to end.");

    sampler.Take();
    var nextBaseline = DateTimeOffset.MinValue;
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.IntervalSeconds));
    try
    {
        while (await timer.WaitForNextTickAsync(stop.Token))
        {
            try
            {
                if (sampler.Take() is { } sample) store.Add(sample);
                if (DateTimeOffset.UtcNow < nextBaseline) continue;
                nextBaseline = DateTimeOffset.UtcNow.AddMinutes(settings.BaselineEveryMinutes);
                store.DeleteOld(DateTimeOffset.UtcNow);
                store.UpdateBaselines(calculator, DateTimeOffset.UtcNow);
            }
            catch (Exception e)
            {
                // Lose one reading, not the whole history.
                Console.Error.WriteLine($"{DateTime.Now:s} {e.GetType().Name}: {e.Message}");
            }
        }
    }
    catch (OperationCanceledException) { }
    waiting.Unregister(null);
    Console.WriteLine($"{DateTime.Now:s} Stopped.");
    return 0;
}

int Stop()
{
    if (!EventWaitHandle.TryOpenExisting(StopName, out var request)) { Console.WriteLine("The collector is not running."); return 0; }
    using (request) request.Set();
    // The running collector owns this mutex until it has finished writing.
    for (var i = 0; i < 40; i++)
    {
        if (!Mutex.TryOpenExisting(RunningName, out var running)) { Console.WriteLine("Stopped."); return 0; }
        running.Dispose();
        Thread.Sleep(500);
    }
    Console.Error.WriteLine("The collector was asked to stop but is still running.");
    return 1;
}

int Status()
{
    if (!File.Exists(path)) { Console.WriteLine("Nothing collected yet."); return 0; }
    using var store = new MetricStore(path, settings);
    store.UpdateBaselines(new BaselineCalculator(settings), DateTimeOffset.UtcNow);
    Console.WriteLine($"{"Metric",-20} {"Instance",-18} {"Activity",-9} {"Status",-12} {"Low",9} {"Typical",9} {"High",9} Unit     Samples Days");
    foreach (var b in store.ReadBaselines().Where(b => b.Baseline == "reference" && b.Result.SampleCount > 0))
        Console.WriteLine($"{b.Metric,-20} {b.Instance,-18} {b.Activity,-9} {b.Result.Status,-12} {b.Result.Low,9:N1} {b.Result.Median,9:N1} {b.Result.High,9:N1} {b.Unit,-8} {b.Result.SampleCount,7} {b.Result.DayCount,4}");
    return 0;
}

int Relearn()
{
    using var store = new MetricStore(path, settings);
    store.Relearn(DateTimeOffset.UtcNow);
    Console.WriteLine("The normal ranges will be learned again from now. Collected samples were kept.");
    return 0;
}
