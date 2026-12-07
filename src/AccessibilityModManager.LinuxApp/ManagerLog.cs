using Serilog;

namespace AccessibilityModManager.LinuxApp;

internal static class ManagerLog
{
    /// <summary>A daily log in the manager's data folder. Each process kind keeps its own file prefix.</summary>
    public static ILogger Create(string filePrefix)
    {
        var logs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AccessibilityModManager", "logs");
        Directory.CreateDirectory(logs);
        return new LoggerConfiguration().MinimumLevel.Information()
            .WriteTo.File(Path.Combine(logs, filePrefix + ".log"), rollingInterval: RollingInterval.Day)
            .CreateLogger();
    }
}
