using System.Text.Json;
using AccessibilityModManager.Infrastructure.Security;

namespace AccessibilityModManager.Infrastructure.Services;

/// <summary>Reads verified Steam setup ownership records by Steam game, across catalog game IDs.</summary>
public static class ProtonSteamSetupLookup
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>The manager's own setup records, under its data folder.</summary>
    public static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccessibilityModManager", "proton-setups");

    /// <summary>The verified record of one mod's setup, or null when there is none.</summary>
    public static ProtonSteamSetupState? Load(string setupRoot, string pluginId, string gameId)
    {
        var path = PathSafety.CombineContained(setupRoot, pluginId, gameId + ".json");
        if (!File.Exists(path)) return null;
        PathSafety.EnsureNoReparseTraversal(setupRoot, path, "Proton setup record");
        var wrapped = AtomicJson.TryReadWrapped(File.ReadAllText(path));
        if (wrapped is not { HashValid: true })
            throw new InvalidDataException($"Proton setup record '{path}' is damaged. It was left untouched for recovery.");
        var state = JsonSerializer.Deserialize<ProtonSteamSetupState>(wrapped.Payload, JsonOptions)
            ?? throw new InvalidDataException($"Proton setup record '{path}' has no data.");
        return state.PluginId == pluginId && state.GameId == gameId ? state
            : throw new InvalidDataException($"Proton setup record '{path}' names another mod.");
    }

    /// <summary>True when any verified setup record names the Steam game, whichever mod owns it.</summary>
    public static bool AnyForApp(string setupRoot, string steamAppId)
    {
        if (!Directory.Exists(setupRoot)) return false;
        foreach (var path in Directory.EnumerateDirectories(setupRoot)
                     .SelectMany(plugin => Directory.EnumerateFiles(plugin, "*.json")))
        {
            PathSafety.EnsureNoReparseTraversal(setupRoot, path, "Proton setup record");
            var wrapped = AtomicJson.TryReadWrapped(File.ReadAllText(path));
            if (wrapped is not { HashValid: true })
                throw new InvalidDataException($"Proton setup record '{path}' is damaged. It was left untouched for recovery.");
            var state = JsonSerializer.Deserialize<ProtonSteamSetupState>(wrapped.Payload, JsonOptions);
            if (state?.SteamAppId == steamAppId) return true;
        }
        return false;
    }

    public static IReadOnlyList<ProtonSteamSetupState> Find(string setupRoot,
        string steamAppId, string installPath)
    {
        if (!Directory.Exists(setupRoot)) return [];
        var owners = new List<ProtonSteamSetupState>();
        // Records are stored as <plugin>/<game>.json; other files are not ownership records.
        foreach (var path in Directory.EnumerateDirectories(setupRoot)
                     .SelectMany(plugin => Directory.EnumerateFiles(plugin, "*.json")))
        {
            PathSafety.EnsureNoReparseTraversal(setupRoot, path, "Proton setup record");
            var wrapped = AtomicJson.TryReadWrapped(File.ReadAllText(path));
            if (wrapped is not { HashValid: true })
                throw new InvalidDataException($"Proton setup record '{path}' is damaged. It was left untouched for recovery.");
            var state = JsonSerializer.Deserialize<ProtonSteamSetupState>(wrapped.Payload, JsonOptions)
                ?? throw new InvalidDataException($"Proton setup record '{path}' has no data.");
            if (state.SteamAppId == steamAppId && state.InstallPath == installPath)
                owners.Add(state);
        }
        return owners;
    }
}
