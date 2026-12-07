using AccessibilityModManager.Core.Models;

namespace AccessibilityModManager.Infrastructure.Services;

/// <summary>Where a Proton update reads and changes one game's Steam launch options.</summary>
public interface ISteamLaunchOptions
{
    /// <summary>Throws when the launch options cannot be changed safely right now.</summary>
    void EnsureWritable();

    Task<string?> ReadLaunchOptionsAsync(string appId, CancellationToken ct = default);

    /// <summary>Plans adding the mod's launch text to the game's current launch options.</summary>
    Task<SteamLaunchOptionsPlan> PlanAsync(string appId, string wrapperPath, string gameExecutable,
        string gameDirectory, ProtonLaunchConfig launch, CancellationToken ct = default);

    /// <summary>Applies a plan made by <see cref="PlanAsync"/>, only if the options are still its previous value.</summary>
    Task InstallAsync(string appId, SteamLaunchOptionsPlan plan, CancellationToken ct = default);

    /// <summary>Replaces the launch option only if it still has the <paramref name="expected"/> value.</summary>
    Task ReplaceAsync(string appId, string? expected, string replacement, CancellationToken ct = default);

    /// <summary>Puts back the plan's previous value, only if the options are still its installed value.</summary>
    Task RestoreAsync(string appId, SteamLaunchOptionsPlan plan, CancellationToken ct = default);
}

/// <summary>
/// Launch options held by a running Steam client. A caller inside Steam reads the game's live
/// value and applies <see cref="Requested"/> through Steam afterward, so Steam saves the change
/// itself instead of overwriting an edited <c>localconfig.vdf</c> when it exits.
/// </summary>
public sealed class SteamClientLaunchOptions(string appId, string current,
    Func<string, bool>? gameIsRunning = null) : ISteamLaunchOptions
{
    private readonly Func<string, bool> _gameIsRunning = gameIsRunning ?? SteamGameProcesses.IsRunning;

    /// <summary>The value Steam must be given, or null when the update left the options unchanged.</summary>
    public string? Requested { get; private set; }

    /// <summary>
    /// With Steam open, a closed Steam no longer implies a closed game, so the game is checked
    /// directly before its files or Proton prefix change.
    /// </summary>
    public void EnsureWritable()
    {
        if (_gameIsRunning(appId))
            throw new InvalidOperationException("Close the game before changing its mods.");
    }

    public Task<string?> ReadLaunchOptionsAsync(string requestedAppId, CancellationToken ct = default)
    {
        RequireApp(requestedAppId);
        return Task.FromResult<string?>(current);
    }

    /// <summary>
    /// Steam's own settings call creates the game's settings block when it needs one, so the plan
    /// never asks the manager to create or remove that block.
    /// </summary>
    public Task<SteamLaunchOptionsPlan> PlanAsync(string requestedAppId, string wrapperPath, string gameExecutable,
        string gameDirectory, ProtonLaunchConfig launch, CancellationToken ct = default)
    {
        RequireApp(requestedAppId);
        return Task.FromResult(SteamLaunchOptionsPlan.Create(current, wrapperPath, gameExecutable, gameDirectory, launch)
            with { AppWasPresent = true });
    }

    public Task InstallAsync(string requestedAppId, SteamLaunchOptionsPlan plan, CancellationToken ct = default) =>
        ReplaceAsync(requestedAppId, plan.Previous, plan.Installed, ct);

    /// <summary>Steam has no separate "no options" value, so a value that was absent becomes empty.</summary>
    public Task RestoreAsync(string requestedAppId, SteamLaunchOptionsPlan plan, CancellationToken ct = default) =>
        ReplaceAsync(requestedAppId, plan.Installed, plan.WasPresent ? plan.Previous : string.Empty, ct);

    public Task ReplaceAsync(string requestedAppId, string? expected, string replacement,
        CancellationToken ct = default)
    {
        RequireApp(requestedAppId);
        if (!string.Equals(expected, current, StringComparison.Ordinal))
            throw new InvalidOperationException("Steam settings changed during setup. The manager left them untouched.");
        Requested = replacement;
        return Task.CompletedTask;
    }

    private void RequireApp(string requestedAppId)
    {
        if (requestedAppId != appId)
            throw new InvalidOperationException(
                $"Steam's launch options were supplied for app {appId}, but the update targets app {requestedAppId}.");
    }
}
