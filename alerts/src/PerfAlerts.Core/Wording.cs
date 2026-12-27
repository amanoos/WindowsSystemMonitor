namespace PerfAlerts.Core;

internal static class Wording
{
    public static string Title(Rule rule, string instance, AlertLevel level) => level switch
    {
        AlertLevel.Degraded => $"Degraded: {Name(rule, instance)}",
        AlertLevel.EarlyWarning => $"Early warning: {Name(rule, instance)}",
        _ => $"Back to normal: {Name(rule, instance)}",
    };

    public static string Problem(Rule rule, string instance, AlertLevel level, double? value, NormalRange? normal, bool climbing)
    {
        var name = Name(rule, instance);
        if (value is not { } v) return $"{name} is no longer a problem.";
        if (level == AlertLevel.Normal) return $"{name} is {rule.Format(v)}.";
        var text = climbing ? $"{name} is {rule.Format(v)} and climbing steadily." : $"{name} is {rule.Format(v)}.";
        if (!rule.UsesBaseline) return text;
        return normal is null
            ? $"{text} Your normal range is still being learned."
            : $"{text} Normal is {rule.Format(normal.Low)} to {rule.Format(normal.High)}.";
    }

    public static string Name(Rule rule, string instance) =>
        instance.Length == 0 ? rule.Name : $"{rule.Name} ({instance})";
}
