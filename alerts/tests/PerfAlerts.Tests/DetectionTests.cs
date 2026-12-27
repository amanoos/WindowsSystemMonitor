using PerfAlerts.Core;

namespace PerfAlerts.Tests;

public class DetectionTests
{
    private static readonly MetricKey Cpu = new(Metrics.CpuUsage);
    private static readonly MetricKey Speed = new(Metrics.CpuPerformance);
    private static readonly MetricKey Heat = new(Metrics.CpuTemperature, "CPU Package");
    private static readonly MetricKey Memory = new(Metrics.MemoryUsed);
    private static readonly MetricKey Commit = new(Metrics.MemoryCommitted);
    private static readonly MetricKey Read = new(Metrics.DiskReadLatency, "0 C:");
    private static readonly MetricKey Write = new(Metrics.DiskWriteLatency, "0 C:");

    private readonly Simulation _pc = new();
    private readonly SampleBaseline _baseline = new();
    private readonly AlertEngine _engine;

    public DetectionTests() => _engine = new(_baseline);

    private List<Alert> Run(double minutes, Action<Dictionary<MetricKey, double>, List<ProcessUsage>, double>? change = null,
        string activity = Activities.General) =>
        [.. _pc.Run(TimeSpan.FromMinutes(minutes), activity, change).SelectMany(_engine.Process)];

    [Fact]
    public void A_healthy_day_is_silent() => Assert.Empty(Run(8 * 60));

    [Fact]
    public void Brief_spikes_do_not_alert() =>
        Assert.Empty(Run(60, (v, _, t) => { if (t % 5 < 1) { v[Cpu] = 100; v[Read] = 200; } }));

    [Fact]
    public void One_good_sample_does_not_hide_a_sustained_problem()
    {
        var n = 0;
        Assert.Contains(Run(8, (v, _, _) => v[Read] = ++n % 10 == 0 ? 1 : 90), a => a.Level == AlertLevel.Degraded);
    }

    [Fact]
    public void Runaway_program_is_named_and_clears_afterwards()
    {
        var alert = Assert.Single(Run(8, (v, p, _) => { v[Cpu] = 99; p.Add(new("runaway", 1, 80, 100, 0)); }), a => a.Level == AlertLevel.Degraded);
        Assert.Equal("cpu-busy", alert.RuleId);
        Assert.Contains("runaway", alert.Cause.Text);
        Assert.Equal(Confidence.Likely, alert.Cause.Confidence);

        var clear = Assert.Single(Run(10));
        Assert.Equal(AlertLevel.Normal, clear.Level);
        Assert.True(clear.Notify);
    }

    [Theory]
    [InlineData(Activities.General, true)]
    [InlineData(Activities.Building, false)]
    [InlineData(Activities.Ripping, false)]
    public void Fifteen_busy_minutes_are_fine_while_building_or_ripping(string activity, bool alerts) =>
        Assert.Equal(alerts, Run(15, (v, _, _) => v[Cpu] = 99, activity).Count > 0);

    [Fact]
    public void Memory_leak_warns_before_it_degrades()
    {
        var alerts = Run(60, (v, p, t) => { v[Memory] = Math.Min(97, 50 + t); p.Add(new("leaky", 1, 1, 2000 + t * 300, 0)); });
        Assert.Equal([AlertLevel.EarlyWarning, AlertLevel.Degraded], alerts.Select(a => a.Level));
        Assert.Contains("climbing", alerts[0].Problem);
        Assert.True(alerts[0].Value < 85); // before the fixed warning limit
        Assert.All(alerts, a => Assert.Contains("leaky", a.Cause.Text));
        Assert.True(alerts[1].Timestamp - alerts[0].Timestamp > TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void Memory_that_levels_off_in_the_usual_range_is_silent() =>
        Assert.Empty(Run(60, (v, _, t) => v[Memory] = Math.Min(60, 30 + t * 2)));

    [Fact]
    public void Overheating_blames_heat_and_shows_one_notification()
    {
        Run(10); // healthy minutes just before must not hide the evidence
        var alerts = Run(8, (v, _, _) => { v[Cpu] = 88; v[Heat] = 98; v[Speed] = 50; }, Activities.Building);
        var throttled = Assert.Single(alerts, a => a.RuleId == "cpu-throttled" && a.Level == AlertLevel.Degraded);
        Assert.Contains("hot", throttled.Cause.Text);
        var shown = Assert.Single(alerts, a => a.Notify);
        Assert.Equal("cpu-hot", shown.RuleId);
        Assert.Contains("Heavy work", shown.Cause.Text);
    }

    [Fact]
    public void Slow_cpu_without_a_temperature_reading_admits_it()
    {
        var alerts = Run(8, (v, _, _) => { v[Cpu] = 60; v.Remove(Heat); v[Speed] = 50; });
        Assert.All(alerts, a => Assert.Equal(Confidence.Possible, a.Cause.Confidence));
        Assert.Contains("No temperature reading", alerts[^1].Cause.Text);
    }

    [Fact]
    public void An_idle_cpu_slowing_down_is_normal() =>
        Assert.Empty(Run(60, (v, _, _) => { v[Cpu] = 3; v[Speed] = 40; }));

    [Fact]
    public void Throttling_clears_when_the_load_ends()
    {
        Assert.NotEmpty(Run(8, (v, _, _) => { v[Cpu] = 70; v[Speed] = 50; }));
        Assert.Contains(Run(5, (v, _, _) => { v[Cpu] = 3; v[Speed] = 40; }), a => a.RuleId == "cpu-throttled" && a.Level == AlertLevel.Normal);
    }

    [Fact]
    public void Slow_disk_with_full_memory_blames_memory()
    {
        var alerts = Run(10, (v, _, _) => { v[Memory] = 96; v[Read] = 90; });
        Assert.Equal("memory-full", Assert.Single(alerts, a => a.RuleId == "disk-slow-read" && a.Level == AlertLevel.Degraded).Cause.RelatedRuleId);
    }

    [Fact]
    public void Slow_disk_with_no_traffic_suggests_checking_the_drive() =>
        Assert.Contains("check its health", Run(6, (v, _, _) => v[Read] = 90)[^1].Cause.Text);

    [Fact]
    public void Reads_and_writes_slow_together_show_one_notification_and_one_all_clear()
    {
        Assert.Single(Run(10, (v, _, _) => { v[Read] = 90; v[Write] = 90; }), a => a.Notify);
        Assert.Single(Run(10), a => a.Notify);
    }

    [Fact]
    public void The_all_clear_waits_until_the_whole_problem_is_gone()
    {
        Run(10, (v, _, _) => { v[Memory] = 95; v[Commit] = 97; });
        Assert.DoesNotContain(Run(10, (v, _, _) => v[Commit] = 97), a => a.Notify);
        Assert.Single(Run(10), a => a.Notify && a.Level == AlertLevel.Normal);
    }

    [Fact]
    public void Low_disk_space_alerts_but_a_small_healthy_drive_does_not()
    {
        MetricKey c = new(Metrics.DiskFreeMb, "C:"), cPercent = new(Metrics.DiskFreePercent, "C:");
        Assert.Empty(Run(10, (v, _, _) => { v[c] = 20 * 1024; v[cPercent] = 60; }));
        var alert = Assert.Single(Run(5, (v, _, _) => { v[c] = 5 * 1024; v[cPercent] = 1; }));
        Assert.Equal(AlertLevel.Degraded, alert.Level);
        Assert.Contains("5 GB", alert.Problem);
    }

    [Fact]
    public void Sleep_does_not_join_two_short_problems_into_a_long_one()
    {
        void Slow(Dictionary<MetricKey, double> v, List<ProcessUsage> p, double t) => v[Read] = 90;
        Assert.Empty(Run(1.5, Slow));
        _pc.Sleep(TimeSpan.FromHours(8));
        Assert.Empty(Run(1.5, Slow));
    }

    [Fact]
    public void A_repeating_problem_notifies_once_in_half_an_hour()
    {
        var alerts = new List<Alert>();
        for (var i = 0; i < 2; i++) { alerts.AddRange(Run(5, (v, _, _) => v[Read] = 90)); alerts.AddRange(Run(5)); }
        Assert.Equal(2, alerts.Count(a => a.Level == AlertLevel.Degraded));
        Assert.Single(alerts, a => a.Level == AlertLevel.Degraded && a.Notify);
    }

    [Fact]
    public void A_machine_that_normally_runs_high_is_judged_by_its_own_normal()
    {
        _baseline.Ranges[Memory] = new(80, 88, 92);
        Assert.Empty(Run(30, (v, _, _) => v[Memory] = 90));
        Assert.NotEmpty(Run(30, (v, _, _) => v[Memory] = 97));
    }

    [Fact]
    public void Fixed_limits_still_work_while_normal_is_being_learned()
    {
        _baseline.Ranges.Clear();
        Assert.Contains("still being learned", Run(8, (v, _, _) => v[Memory] = 96)[^1].Problem);
    }

    [Fact]
    public void Slow_decline_over_a_week_is_reported()
    {
        var lastDay = _pc.Run(TimeSpan.FromMinutes(10), change: (_, p, _) => p.Add(new("bloat", 1, 1, 9000, 0))).ToList();
        var alert = Assert.Single(DriftCheck.Run(
        [
            new(Memory, new(30, 45, 60), new(60, 75, 85)),
            new(Cpu, new(3, 12, 45), new(4, 15, 50)), // small shift
        ], lastDay, _pc.Now));
        Assert.Equal("drift:memory-full", alert.RuleId);
        Assert.Contains("bloat", alert.Cause.Text);
    }
}
