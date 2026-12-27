namespace PerfAlerts.Core;

/// <param name="Reference">Normal as first learned on this machine, then frozen.</param>
/// <param name="Recent">The same measure over the last days.</param>
public sealed record Drift(MetricKey Key, NormalRange Reference, NormalRange Recent);

/// <summary>
/// Catches slow decline that the minute-by-minute rules miss: the typical value of the last week
/// is now outside what used to be normal.
/// </summary>
public static class DriftCheck
{
    // GUESS: ignore a shift smaller than this share of the old edge.
    private const double MinimumShift = 0.2;

    public static IEnumerable<Alert> Run(IEnumerable<Drift> drifts, IReadOnlyList<Sample> lastDay, DateTimeOffset now, IReadOnlyList<Rule>? rules = null)
    {
        rules ??= DefaultRules.All;
        foreach (var drift in drifts)
        {
            if (rules.FirstOrDefault(r => r.MetricId == drift.Key.Id && r.UsesBaseline) is not { } rule) continue;
            var high = rule.Direction == BadDirection.High;
            var edge = high ? drift.Reference.High : drift.Reference.Low;
            var shift = high ? drift.Recent.Median - edge : edge - drift.Recent.Median;
            if (edge <= 0 || shift < edge * MinimumShift) continue;

            var name = Wording.Name(rule, drift.Key.Instance);
            yield return new Alert(now, "drift:" + rule.Id, drift.Key.Instance, AlertLevel.EarlyWarning, AlertLevel.Normal,
                $"Slow decline: {name}",
                $"{name} has typically been {rule.Format(drift.Recent.Median)} this week. It used to be {rule.Format(drift.Reference.Low)} to {rule.Format(drift.Reference.High)}.",
                CauseFinder.Find(rule, drift.Key.Instance, lastDay), drift.Recent.Median, Notify: true);
        }
    }
}
