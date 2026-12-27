using Microsoft.Data.Sqlite;
using SystemMonitor.Baseline;
using Xunit;

public sealed class Tests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 1, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly MetricDefinition Cpu = MetricCatalog.All["cpu.usage"];
    private readonly CollectorSettings _settings = new() { MinSamples = 30 };
    private readonly string _folder = Directory.CreateTempSubdirectory("sysmon").FullName;
    private BaselineCalculator Calculator => new(_settings, TimeZoneInfo.Utc);

    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_folder, true); }

    private static List<Observation> Days(int days, int perDay, Func<int, double> value) =>
        Enumerable.Range(0, days * perDay).Select(i => new Observation(
            Start.AddDays(i / perDay).AddSeconds(i % perDay * 10).ToUnixTimeMilliseconds(), value(i))).ToList();

    private static long Ms(int day) => Start.AddDays(day).ToUnixTimeMilliseconds();

    [Fact]
    public void Range_is_5th_to_95th_percentile()
    {
        var r = Calculator.Reference(Cpu, Days(4, 101, i => i % 101), Ms(4));
        Assert.Equal((5.0, 50.0, 95.0), (Math.Round(r.Low!.Value, 1), r.Median!.Value, Math.Round(r.High!.Value, 1)));
    }

    [Fact]
    public void Steady_metric_keeps_a_minimum_band_inside_limits()
    {
        var r = Calculator.Reference(Cpu, Days(4, 20, _ => 2), Ms(4));
        Assert.Equal((0.0, 7.0), (r.Low!.Value, r.High!.Value));
        Assert.Equal(100, Calculator.Reference(Cpu, Days(4, 20, _ => 98), Ms(4)).High);
    }

    [Theory]
    [InlineData(2, 100, "learning")]    // enough samples, too few days
    [InlineData(5, 2, "learning")]      // enough days, too few samples
    [InlineData(4, 20, "provisional")]
    [InlineData(7, 20, "frozen")]
    public void Status_follows_samples_and_days(int days, int perDay, string expected)
    {
        var r = Calculator.Reference(Cpu, Days(days, perDay, _ => 10), Ms(days));
        Assert.Equal(expected, r.Status);
        Assert.Equal(expected == "learning", r.High is null);
    }

    [Fact]
    public void Rare_activity_freezes_after_calendar_limit() =>
        Assert.Equal("frozen", Calculator.Reference(Cpu, Days(3, 20, _ => 10), Ms(28)).Status);

    [Fact]
    public void Nothing_observed_is_learning() =>
        Assert.Equal("learning", Calculator.Rolling(Cpu, []).Status);

    private static void Fill(MetricStore store, int fromDay, int days, double cpu, string activity = Activity.General)
    {
        for (var d = fromDay; d < fromDay + days; d++)
            for (var i = 0; i < 20; i++)
                store.Add(new Sample(Start.AddDays(d).AddSeconds(i * 10), TimeSpan.FromSeconds(10), activity,
                    [new("cpu.usage", "", cpu)], [new("chrome", 3, cpu, 900, 0.1)]));
    }

    private static BaselineResult Get(MetricStore store, string baseline, string activity = Activity.All) =>
        store.ReadBaselines().Single(b => b.Metric == "cpu.usage" && b.Baseline == baseline && b.Activity == activity).Result;

    [Fact]
    public void Slow_degradation_moves_rolling_but_not_the_frozen_reference()
    {
        using var store = new MetricStore(Path.Combine(_folder, "m.db"), _settings);
        Fill(store, 0, 7, 20);
        store.UpdateBaselines(Calculator, Start.AddDays(7));
        Assert.Equal("frozen", Get(store, "reference").Status);

        Fill(store, 7, 14, 60);
        store.UpdateBaselines(Calculator, Start.AddDays(21));
        Assert.Equal(20, Get(store, "reference").Median);
        Assert.Equal(60, Get(store, "rolling").Median);

        // Deleting old samples must not lose the frozen reference.
        store.DeleteOld(Start.AddDays(60));
        store.UpdateBaselines(Calculator, Start.AddDays(60));
        Assert.Equal(20, Get(store, "reference").Median);
        Assert.Equal("learning", Get(store, "rolling").Status);
    }

    [Fact]
    public void Activities_get_their_own_range_and_relearn_starts_over()
    {
        using var store = new MetricStore(Path.Combine(_folder, "m.db"), _settings);
        Fill(store, 0, 7, 5, Activity.Idle);
        Fill(store, 7, 7, 80, Activity.Building);
        store.UpdateBaselines(Calculator, Start.AddDays(14));
        Assert.Equal(5, Get(store, "reference", Activity.Idle).Median);
        Assert.Equal(80, Get(store, "reference", Activity.Building).Median);
        Assert.Equal("learning", Get(store, "reference", Activity.Ripping).Status);

        store.Relearn(Start.AddDays(14));
        store.UpdateBaselines(Calculator, Start.AddDays(14));
        Assert.Equal((("learning"), 0), (Get(store, "reference").Status, Get(store, "reference").SampleCount));
    }

    [Fact]
    public void Another_program_can_read_while_the_collector_is_open()
    {
        var path = Path.Combine(_folder, "m.db");
        using var store = new MetricStore(path, _settings);
        Fill(store, 0, 1, 20);
        using var reader = new SqliteConnection($"Data Source={path};Mode=ReadOnly");
        reader.Open();
        Fill(store, 1, 1, 20);
        using var command = reader.CreateCommand();
        command.CommandText = "SELECT count(*) FROM v_samples WHERE metric_id = 'cpu.usage'";
        Assert.Equal(40L, command.ExecuteScalar());
    }

    [Fact]
    public void Activity_needs_work_not_just_an_open_program()
    {
        var c = new ActivityClassifier(_settings);
        ProcessUsage P(string name, double cpu, double io = 0) => new(name, 1, cpu, 100, io);
        var none = TimeSpan.Zero;
        Assert.Equal(Activity.General, c.Classify([P("MSBuild", 0.1), P("FlacRipper", 0.2, 0.01)], 0, none));
        Assert.Equal(Activity.Building, c.Classify([P("dotnet", 3), P("vbcscompiler", 4)], 0, none));
        Assert.Equal(Activity.Ripping, c.Classify([P("flacripper", 0.3, 0.5)], 0, none));
        Assert.Equal(Activity.Watching, c.Classify([P("chrome", 3)], 6, TimeSpan.FromHours(1)));
        Assert.Equal(Activity.Watching, c.Classify([P("vlc", 3)], null, none));
        Assert.Equal(Activity.Idle, c.Classify([P("svchost", 40)], 0, TimeSpan.FromHours(1)));
    }
}
