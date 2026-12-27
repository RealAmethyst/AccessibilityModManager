namespace AccessibilityModManager.Core.Models;

/// <summary>The words that name a mod in a list, before its status.</summary>
public static class ModListTitle
{
    /// <summary>
    /// "Mod by Developer for Game", or just the game when the author gave the mod the same name.
    /// A null developer leaves that part out, for lists that belong to one developer.
    /// </summary>
    public static string For(string modName, string? developer, string game) =>
        string.Equals(modName.Trim(), game.Trim(), StringComparison.OrdinalIgnoreCase) ? game
        : developer is null ? $"{modName} for {game}"
        : $"{modName} by {developer} for {game}";
}
