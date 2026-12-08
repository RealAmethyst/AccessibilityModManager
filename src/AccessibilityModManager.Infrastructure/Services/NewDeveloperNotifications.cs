using AccessibilityModManager.Core.Interfaces;

namespace AccessibilityModManager.Infrastructure.Services;

/// <summary>A developer listed in the signed registry, with the name the manager shows for them.</summary>
public sealed record RegistryDeveloper(string PluginId, string Name);

/// <summary>The developers one registry fetch listed, and whether that fetch was a cached copy.</summary>
public sealed record ObservedRegistry(IReadOnlyList<RegistryDeveloper> Developers, bool FromCache);

public sealed class NewDeveloperNotifications(IConfigService config)
{
    /// <summary>
    /// Records the developers the live registry lists and returns one message per developer it has
    /// never listed before. A cached registry says nothing about who joined, so it changes nothing.
    /// </summary>
    public async Task<IReadOnlyList<string>> ObserveAsync(ObservedRegistry registry)
    {
        if (registry.FromCache) return [];
        var messages = new List<string>();
        await config.UpdateAsync(state =>
        {
            if (state.KnownRegistryPluginIds is null)
            {
                // First live registry establishes the baseline without a flood of popups.
                state.KnownRegistryPluginIds = registry.Developers.Select(developer => developer.PluginId)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                return;
            }
            // Ids of developers who left stay recorded, so a return is not announced as a new arrival.
            var seen = new HashSet<string>(state.KnownRegistryPluginIds, StringComparer.OrdinalIgnoreCase);
            foreach (var developer in registry.Developers)
                if (seen.Add(developer.PluginId)) messages.Add($"{developer.Name} joined the catalog.");
            state.KnownRegistryPluginIds = seen.ToList();
        });
        return messages;
    }

    /// <summary>
    /// The popup for one refresh's catalog news, developers first, or null when there is none.
    /// </summary>
    public static (string Title, string Message)? Describe(
        IReadOnlyList<string> developers, IReadOnlyList<string> games)
    {
        var title = (developers.Count > 0, games.Count > 0) switch
        {
            (true, true) => "New developers and games",
            (true, false) => "New developers",
            (false, true) => "New games",
            _ => null
        };
        return title is null ? null : (title, string.Join(Environment.NewLine, developers.Concat(games)));
    }
}
