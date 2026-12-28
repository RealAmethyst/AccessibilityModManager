using System.Diagnostics;
using AccessibilityModManager.Core.Models;

namespace AccessibilityModManager.Infrastructure.Services;

/// <summary>Start information for a game the manager starts itself rather than through Steam.</summary>
public static class DirectGameLaunch
{
    public static ProcessStartInfo Create(GameDefinition game, string executable, string installPath, bool useShellExecute)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = installPath,
            UseShellExecute = useShellExecute
        };
        // One item per argument, so a value containing spaces or quotes stays one argument.
        foreach (var argument in game.LaunchArguments) start.ArgumentList.Add(argument);
        return start;
    }
}
