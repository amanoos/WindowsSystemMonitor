using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SystemMonitor.Collector;

internal static class Background
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", ValueName = "WindowsSystemMonitor";

    /// <summary>Closes the console window and writes messages to a log file instead.</summary>
    public static void Detach(string logPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        var append = !File.Exists(logPath) || new FileInfo(logPath).Length < 1_000_000;
        // Shared, because a second copy may briefly open the log to say that one is already running.
        var log = new StreamWriter(new FileStream(logPath, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            { AutoFlush = true };
        Console.SetOut(log);
        Console.SetError(log);
        FreeConsole();
    }

    /// <summary>
    /// Uses the per-user Run key: it needs no administrator rights, runs as the signed-in user,
    /// and shows in Task Manager's Startup apps.
    /// </summary>
    public static int Autostart(string? action)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        switch (action)
        {
            case "on":
                key.SetValue(ValueName, $"\"{Environment.ProcessPath}\" run --background");
                break;
            case "off":
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                break;
            case "status": break;
            default:
                Console.Error.WriteLine("Use: autostart on | off | status");
                return 1;
        }
        Console.WriteLine(key.GetValue(ValueName) is string command ? $"Starts at sign-in: {command}" : "Does not start at sign-in.");
        return 0;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeConsole();
}
