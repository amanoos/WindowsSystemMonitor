using Microsoft.Win32;
using PerfAlerts.Core;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace PerfAlerts.App;

public sealed class ConsoleSink : IAlertSink
{
    public Task PublishAsync(Alert alert, CancellationToken cancellationToken)
    {
        Console.WriteLine($"{alert.Timestamp.ToLocalTime():HH:mm:ss}  {alert.Title}{(alert.Notify ? "" : "  (recorded, no notification)")}");
        Console.WriteLine($"          {alert.Problem}");
        if (alert.Cause.Text.Length > 0) Console.WriteLine($"          Why ({alert.Cause.Confidence.ToString().ToLowerInvariant()}): {alert.Cause.Text}");
        return Task.CompletedTask;
    }
}

/// <summary>Windows desktop notifications.</summary>
public sealed class ToastSink : IAlertSink
{
    private const string AppId = "WindowsSystemMonitor.Alerts";
    private readonly ToastNotifier _notifier;

    public ToastSink()
    {
        // Windows drops notifications from unknown programs, so an app that isn't installed has to
        // register a name. This is the program's only change to the registry, for this user only.
        using (var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppId}"))
            key.SetValue("DisplayName", "Windows System Monitor", RegistryValueKind.ExpandString);
        _notifier = ToastNotificationManager.CreateToastNotifier(AppId);
    }

    public static void Unregister() =>
        Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\AppUserModelId\{AppId}", throwOnMissingSubKey: false);

    public Task PublishAsync(Alert alert, CancellationToken cancellationToken)
    {
        if (alert.Notify) Show(alert.Title, alert.Problem, alert.Cause.Text, $"{alert.RuleId}|{alert.Instance}");
        return Task.CompletedTask;
    }

    public void Show(string title, string problem, string reason, string tag)
    {
        var xml = ToastNotificationManager.GetTemplateContent(ToastTemplateType.ToastText04);
        var lines = xml.GetElementsByTagName("text");
        lines[0].AppendChild(xml.CreateTextNode(title));
        lines[1].AppendChild(xml.CreateTextNode(problem));
        lines[2].AppendChild(xml.CreateTextNode(reason));
        // The same tag replaces the older notification, so an early warning turns into "degraded" in place.
        _notifier.Show(new ToastNotification(xml) { Tag = ShortTag(tag), Group = "alerts" });
    }

    // Tags are limited to 64 characters, and older Windows versions to 16.
    private static string ShortTag(string tag) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(tag)))[..16];
}
