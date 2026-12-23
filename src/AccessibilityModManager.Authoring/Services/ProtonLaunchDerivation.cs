using System.Reflection.PortableExecutable;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Services;

namespace AccessibilityModManager.Authoring.Services;

/// <summary>
/// Derives the Steam launch settings of a Proton package built from a plain mod folder, using
/// only the folder's files and the game's catalog entry. The mod must bring exactly one Windows
/// launcher, which Steam starts in place of the game (<c>replaceExecutable</c>) and which must
/// import a process-creation call to start it; Prism's Wine
/// host modules, when present, set the bridge directory. Anything these rules cannot decide is
/// refused, so a package never guesses how its game starts.
/// </summary>
public static class ProtonLaunchDerivation
{
    public static ProtonLaunchConfig Derive(string sourceFolder, GameDefinition game)
    {
        // The Linux manager compares the package with the app ID it uses on Linux.
        var steamAppId = game.GetSteamAppId(linux: true);
        if (string.IsNullOrWhiteSpace(steamAppId))
            throw new InvalidDataException(
                $"{game.DisplayName} needs a Steam app ID in its catalog entry before a Proton release " +
                "can be built from mod files. Add it on the game page, then save the release again.");
        // Without a catalog executable the package names none, and the Linux manager uses the
        // program it detects for the Steam game, as for a Windows release.
        var gameExecutable = string.IsNullOrWhiteSpace(game.ExeName) ? null : game.ExeName.Replace('\\', '/');
        var files = ModFiles(sourceFolder);

        if (gameExecutable is not null &&
            files.FirstOrDefault(file => file.Equals(gameExecutable, StringComparison.OrdinalIgnoreCase)) is { } clash)
            throw new InvalidDataException(
                $"The mod files contain {clash}, which is the game's own program. A mod must not replace the game's program. " +
                "Remove that file or give the mod's launcher a different name.");

        if (files.FirstOrDefault(file => file.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)) is { } runtime)
            throw new InvalidDataException(
                $"The mod files contain {runtime}, so the mod needs the .NET runtime set up in the game's Proton prefix. " +
                "Publish it with the Windows target, which the Linux manager converts automatically, or upload a prepared manager ZIP.");

        var launchers = files.Where(file => file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var launcher in launchers)
        {
            var image = PeImage.Read(Path.Combine(sourceFolder, launcher));
            if (image?.Machine is not (Machine.Amd64 or Machine.I386))
                throw new InvalidDataException(
                    $"{launcher} is not a readable 64-bit or 32-bit Windows program. Replace it with the built launcher, or remove it.");
            // Steam starts the launcher in the game's place, so it must be able to start the game.
            if (!ProtonLaunchAnalyzer.StartsProcess(image))
                throw new InvalidDataException(
                    $"{launcher} cannot start another program, so it cannot start the game in its place. " +
                    "Mods that load through a DLL beside the game publish with the Windows target, which the Linux manager converts automatically.");
        }
        if (launchers.Count == 0)
            throw new InvalidDataException(
                "A Proton release built from mod files needs exactly one launcher program that Steam starts in the game's place. " +
                "Mods that load through a DLL beside the game publish with the Windows target, which the Linux manager converts automatically.");
        if (launchers.Count > 1)
            throw new InvalidDataException(
                $"The mod files contain more than one program: {string.Join(", ", launchers)}. " +
                "A Proton release built from mod files needs exactly one launcher program. Remove the others or upload a prepared manager ZIP.");

        var bridges = files.Where(file => file.EndsWith(".dll.so", StringComparison.OrdinalIgnoreCase))
            .Select(file => file.Contains('/') ? file[..file.LastIndexOf('/')] : "")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (bridges.Contains(""))
            throw new InvalidDataException(
                "Prism's Wine host modules, the files ending in .dll.so, sit directly in the mod folder. Put them in their own folder, such as prism-wine.");
        if (bridges.Count > 1)
            throw new InvalidDataException(
                $"Prism's Wine host modules, the files ending in .dll.so, are in more than one folder: {string.Join(", ", bridges)}. " +
                "Keep them together in one folder.");

        return new ProtonLaunchConfig
        {
            SteamAppId = steamAppId,
            GameDisplayName = game.DisplayName,
            GameExecutable = gameExecutable,
            LaunchMode = "replaceExecutable",
            LauncherPath = launchers[0],
            BridgeDirectory = bridges.SingleOrDefault()
        };
    }

    /// <summary>
    /// Every file below the folder as a relative path with forward slashes, hidden files included,
    /// as the package builder copies them. A link could make the package differ from what was checked.
    /// </summary>
    private static List<string> ModFiles(string sourceFolder)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false
        };
        var files = new List<string>();
        foreach (var entry in new DirectoryInfo(sourceFolder).EnumerateFileSystemInfos("*", options))
        {
            var relative = Path.GetRelativePath(sourceFolder, entry.FullName).Replace('\\', '/');
            if (entry.LinkTarget is not null)
                throw new InvalidDataException(
                    $"{relative} is a link. Replace it with the real file or folder, then build the release again.");
            if (entry is FileInfo) files.Add(relative);
        }
        files.Sort(StringComparer.Ordinal);
        return files;
    }
}
