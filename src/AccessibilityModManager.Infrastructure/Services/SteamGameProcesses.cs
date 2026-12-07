namespace AccessibilityModManager.Infrastructure.Services;

/// <summary>
/// Finds a running Steam game by the variables Steam gives every process it launches for that
/// game. Proton reads <c>SteamAppId</c>, <c>SteamGameId</c> and <c>STEAM_COMPAT_APP_ID</c>, and
/// the game's Wine processes inherit them.
/// </summary>
public static class SteamGameProcesses
{
    public static bool IsRunning(string appId)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Steam game process detection requires Linux.");
        string[] markers = ["SteamAppId=" + appId, "SteamGameId=" + appId, "STEAM_COMPAT_APP_ID=" + appId];
        var self = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            var pid = Path.GetFileName(directory);
            if (pid == self || !pid.All(char.IsAsciiDigit)) continue;
            string environment;
            // Other users' processes are unreadable, and a process may exit while it is read.
            try { environment = File.ReadAllText(Path.Combine(directory, "environ")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (environment.Split('\0').Any(entry => markers.Contains(entry, StringComparer.Ordinal))) return true;
        }
        return false;
    }
}
