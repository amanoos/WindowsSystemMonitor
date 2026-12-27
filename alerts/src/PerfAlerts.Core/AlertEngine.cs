namespace PerfAlerts.Core;

/// <summary>GUESS: starting values, like the rules.</summary>
public sealed record EngineOptions
{
    /// <summary>Share of samples in the window that must breach. Below 1 so one good sample doesn't restart the clock.</summary>
    public double BreachShare { get; init; } = 0.8;

    /// <summary>How long a problem must stay away before it counts as cleared.</summary>
    public TimeSpan ClearAfter { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>Don't show the same problem at the same level again within this time.</summary>
    public TimeSpan RepeatAfter { get; init; } = TimeSpan.FromMinutes(30);
}

/// <summary>
/// Turns samples into alerts. It takes the time from the samples, never from the clock,
/// so hours of history can be replayed in a test. Not thread-safe.
/// </summary>
public sealed class AlertEngine(IBaseline baseline, IReadOnlyList<Rule>? rules = null, EngineOptions? options = null)
{
    private static readonly TimeSpan CauseWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TrendWindow = TimeSpan.FromMinutes(10);

    private readonly IReadOnlyList<Rule> _rules = rules ?? DefaultRules.All;
    private readonly EngineOptions _options = options ?? new();
    private readonly Dictionary<(string RuleId, string Instance), RuleState> _states = [];
    private readonly List<Sample> _recent = [];
    private readonly List<DateTimeOffset> _times = [];

    private sealed record Point(DateTimeOffset Time, double Value, AlertLevel Breach);

    private sealed class RuleState(Rule rule, string instance)
    {
        public Rule Rule { get; } = rule;
        public string GroupKey { get; } = rule.GroupKey(instance);
        public List<Point> Points { get; } = [];
        public AlertLevel Level { get; set; }
        public DateTimeOffset? QuietSince { get; set; }
        public Dictionary<AlertLevel, DateTimeOffset> LastNotified { get; } = [];
        /// <summary>The user has been shown this problem and not yet its all-clear.</summary>
        public bool Announced { get; set; }
    }

    public IReadOnlyList<Alert> Process(Sample sample)
    {
        Remember(sample, out var accepted);
        if (!accepted) return [];

        var changes = new List<Alert>();
        foreach (var rule in _rules)
        {
            // Include instances that have gone missing, so their open alerts can clear.
            var instances = sample.Values.Keys.Where(k => k.Id == rule.MetricId).Select(k => k.Instance)
                .Union(_states.Keys.Where(k => k.RuleId == rule.Id).Select(k => k.Instance)).ToList();
            foreach (var instance in instances)
            {
                var judged = sample.Values.TryGetValue(new(rule.MetricId, instance), out var value)
                    && double.IsFinite(value)
                    && (rule.AppliesTo?.Invoke(sample, instance) ?? true);
                if (Evaluate(rule, instance, judged ? value : null, sample) is { } alert) changes.Add(alert);
            }
        }
        // The worst goes first, so a shared notification describes the worst problem.
        return [.. changes.OrderByDescending(c => c.Level).Select(ApplyNotificationPolicy)];
    }

    private void Remember(Sample sample, out bool accepted)
    {
        accepted = _times.Count == 0 || sample.Timestamp > _times[^1];
        if (!accepted) return; // duplicate or out of order

        // A long silence means sleep or a stopped collector. What came before says nothing about now.
        var maxGap = TimeSpan.FromTicks(Math.Max(TimeSpan.FromMinutes(1).Ticks, sample.Interval.Ticks * 3));
        if (_times.Count > 0 && sample.Timestamp - _times[^1] > maxGap)
        {
            _recent.Clear();
            _times.Clear();
            foreach (var state in _states.Values) { state.Points.Clear(); state.QuietSince = null; }
        }
        _recent.Add(sample);
        _recent.RemoveAll(s => s.Timestamp < sample.Timestamp - CauseWindow);
        _times.Add(sample.Timestamp);
        _times.RemoveAll(t => t < sample.Timestamp - TimeSpan.FromHours(1));
    }

    private Alert? Evaluate(Rule rule, string instance, double? value, Sample sample)
    {
        if (!_states.TryGetValue((rule.Id, instance), out var state))
            _states[(rule.Id, instance)] = state = new(rule, instance);

        var now = sample.Timestamp;
        var normal = rule.UsesBaseline ? baseline.Get(new(rule.MetricId, instance), sample.Activity) : null;
        var factor = sample.Activity is Activities.Building or Activities.Ripping ? rule.BusyActivityFactor : 1;
        var warningWindow = rule.WarningAfter * factor;
        var degradedWindow = rule.DegradedAfter * factor;

        var target = AlertLevel.Normal;
        var climbing = false;
        if (value is { } v)
        {
            state.Points.Add(new(now, v, BreachOf(rule, normal, v)));
            var keep = new[] { rule.WarningAfter * rule.BusyActivityFactor, rule.DegradedAfter * rule.BusyActivityFactor, TrendWindow }.Max();
            state.Points.RemoveAll(p => p.Time < now - keep - sample.Interval);

            if (Sustained(state, now, degradedWindow, AlertLevel.Degraded)) target = AlertLevel.Degraded;
            else if (Sustained(state, now, warningWindow, AlertLevel.EarlyWarning)) target = AlertLevel.EarlyWarning;
            else if (ClimbingToLimit(rule, normal, state, now)) { target = AlertLevel.EarlyWarning; climbing = true; }
        }

        var window = target == AlertLevel.Degraded ? degradedWindow : warningWindow;
        if (target > state.Level)
        {
            var shown = climbing ? value!.Value : state.Points.Where(p => p.Time >= now - window).Average(p => p.Value);
            return Change(target, shown);
        }
        if (state.Level == AlertLevel.Normal) return null;

        // The value has to stay below the current level for a while before stepping down, or it would flap.
        var stillHolding = value is not null && (state.Points[^1].Breach >= state.Level || target >= state.Level);
        if (stillHolding) { state.QuietSince = null; return null; }
        state.QuietSince ??= now;
        if (now - state.QuietSince < _options.ClearAfter) return null;

        // Better but still not good: step down to a warning instead of giving the all-clear.
        var stillWarning = state.Level == AlertLevel.Degraded
            && Share(state, now - _options.ClearAfter, AlertLevel.EarlyWarning) >= _options.BreachShare;
        return Change(stillWarning ? AlertLevel.EarlyWarning : AlertLevel.Normal, value);

        Alert Change(AlertLevel to, double? shown)
        {
            var from = state.Level;
            state.Level = to;
            state.QuietSince = null;
            // Look only at the time the problem was there, or the healthy minutes before it water down the evidence.
            var evidence = _recent.Where(s => s.Timestamp >= now - window).ToList();
            var cause = to == AlertLevel.Normal ? new Cause("", Confidence.Unknown) : CauseFinder.Find(rule, instance, evidence);
            return new Alert(now, rule.Id, instance, to, from, Wording.Title(rule, instance, to),
                Wording.Problem(rule, instance, to, shown, normal, climbing), cause, shown, Notify: true);
        }
    }

    private static AlertLevel BreachOf(Rule rule, NormalRange? normal, double value)
    {
        // Flip "low is bad" metrics so there is one comparison.
        var sign = rule.Direction == BadDirection.High ? 1 : -1;
        var bad = value * sign;
        var warning = rule.WarningLimit * sign;
        var degraded = rule.DegradedLimit * sign;
        if (normal is not null)
        {
            var edge = (sign > 0 ? normal.High : normal.Low) * sign;
            warning = Math.Max(warning, edge);
            // A machine that normally runs past the limit has to be clearly beyond its own normal.
            // Percentages stop at 98, or a machine that is often at 97% could never be degraded.
            var beyond = edge + Math.Abs(edge - normal.Median * sign) * 0.5;
            if (sign > 0 && rule.Unit == "%") beyond = Math.Min(beyond, 98);
            degraded = Math.Max(degraded, beyond);
        }
        return bad >= degraded ? AlertLevel.Degraded : bad >= warning ? AlertLevel.EarlyWarning : AlertLevel.Normal;
    }

    private bool Sustained(RuleState state, DateTimeOffset now, TimeSpan window, AlertLevel level)
    {
        // The newest sample must breach too, and the points must reach back over the whole window.
        if (state.Points[^1].Breach < level || state.Points[0].Time > now - window) return false;

        // Metrics that are only judged now and then need enough readings to mean something.
        var judged = state.Points.Count(p => p.Time >= now - window);
        var possible = _times.Count(t => t >= now - window);
        return judged * 2 >= possible && Share(state, now - window, level) >= _options.BreachShare;
    }

    private static double Share(RuleState state, DateTimeOffset since, AlertLevel level)
    {
        var points = state.Points.Where(p => p.Time >= since).ToList();
        return points.Count == 0 ? 0 : points.Count(p => p.Breach >= level) / (double)points.Count;
    }

    /// <summary>A steady climb, such as a memory leak, that reaches the degraded limit soon.</summary>
    private static bool ClimbingToLimit(Rule rule, NormalRange? normal, RuleState state, DateTimeOffset now)
    {
        if (rule.WarnIfReachingLimitWithin is not { } horizon || state.Points[0].Time > now - TrendWindow) return false;
        var points = state.Points.Where(p => p.Time >= now - TrendWindow).ToList();
        if (points.Count < 10) return false;

        // It has to be above the usual range already. Filling up from idle is normal use.
        if (points[^1].Value < (normal?.High ?? rule.WarningLimit * 0.8)) return false;

        var x = points.Select(p => (p.Time - now).TotalMinutes).ToList();
        var y = points.Select(p => p.Value).ToList();
        double meanX = x.Average(), meanY = y.Average();
        var sxx = x.Sum(a => (a - meanX) * (a - meanX));
        var syy = y.Sum(b => (b - meanY) * (b - meanY));
        var sxy = x.Zip(y, (a, b) => (a - meanX) * (b - meanY)).Sum();
        if (sxx == 0 || syy == 0) return false;
        var slope = sxy / sxx;
        var straightness = sxy * sxy / (sxx * syy); // R squared: 1 is a perfect line
        return slope > 0 && straightness > 0.9 && points[^1].Value + slope * horizon.TotalMinutes >= rule.DegradedLimit;
    }

    private Alert ApplyNotificationPolicy(Alert alert)
    {
        var state = _states[(alert.RuleId, alert.Instance)];
        var siblings = _states.Values.Where(s => s != state && s.GroupKey == state.GroupKey).ToList();

        if (alert.Level == AlertLevel.Normal)
        {
            // Nobody needs an all-clear for something they were never told about.
            var announced = state.Announced;
            state.Announced = false;
            if (!announced) return alert with { Notify = false };

            // The same problem is still open under another rule, so leave the all-clear to that one.
            if (siblings.FirstOrDefault(s => s.Level > AlertLevel.Normal) is not { } open) return alert;
            open.Announced = true;
            return alert with { Notify = false };
        }
        if (alert.Level < alert.PreviousLevel) return alert with { Notify = false };

        var alreadyShown = siblings.Any(s => s.Announced && s.Level >= alert.Level)
            || _states.Values.Any(s => s.Rule.Id == alert.Cause.RelatedRuleId && s.Announced && s.Level >= alert.Level);
        var repeat = state.LastNotified.Any(n => n.Key >= alert.Level && alert.Timestamp - n.Value < _options.RepeatAfter);
        if (alreadyShown || repeat) return alert with { Notify = false };

        state.LastNotified[alert.Level] = alert.Timestamp;
        state.Announced = true;
        return alert;
    }
}
