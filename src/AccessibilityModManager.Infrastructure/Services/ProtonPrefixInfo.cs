namespace AccessibilityModManager.Infrastructure.Services;

/// <summary>
/// Reads which Proton last ran a prefix. Proton writes <c>config_info</c> beside the prefix on
/// every launch whose setup changed; its second line is that Proton's
/// <c>files/share/fonts/</c> directory (Proton 11.0 <c>proton</c>, <c>prefix_info</c>).
/// </summary>
public static class ProtonPrefixInfo
{
    private const string FontsSuffix = "/files/share/fonts/";

    /// <summary>The <c>proton</c> program that last ran the prefix, or null when that cannot be read.</summary>
    public static string? LastProton(string protonPrefixPath)
    {
        var compatData = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(protonPrefixPath));
        if (compatData is null) return null;
        string[] lines;
        try { lines = File.ReadAllLines(Path.Combine(compatData, "config_info")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        if (lines.Length < 2 || !lines[1].EndsWith(FontsSuffix, StringComparison.Ordinal)) return null;
        var protonDirectory = lines[1][..^FontsSuffix.Length];
        return Path.IsPathFullyQualified(protonDirectory) ? Path.Combine(protonDirectory, "proton") : null;
    }
}
