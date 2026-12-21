using AccessibilityModManager.Infrastructure.Services;

namespace AccessibilityModManager.PortableTests;

public sealed class ProtonVersionDiscoveryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "amm-proton-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void FindsProtonInEverySteamLibrary()
    {
        var steam = Path.Combine(root, "steam");
        var library = Path.Combine(root, "games");
        var inRoot = AddProton(Path.Combine(steam, "steamapps", "common", "Proton - Experimental"));
        var inLibrary = AddProton(Path.Combine(library, "steamapps", "common", "Proton 11.0"));
        var custom = AddProton(Path.Combine(steam, "compatibilitytools.d", "GE-Proton10-1"));
        WriteLibraryFolders(steam, steam, library);

        var found = LinuxModInstaller.FindProtonVersions(steam);

        Assert.Contains(inRoot, found);
        Assert.Contains(inLibrary, found);
        Assert.Contains(custom, found);
        Assert.Equal(found.Count, found.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void LibraryListedTwiceOrMissingIsHarmless()
    {
        var steam = Path.Combine(root, "steam");
        var proton = AddProton(Path.Combine(steam, "steamapps", "common", "Proton 10.0"));
        WriteLibraryFolders(steam, steam + "/", Path.Combine(root, "unplugged-drive"));

        Assert.Equal([proton], LinuxModInstaller.FindProtonVersions(steam));
    }

    [Fact]
    public void WithoutLibraryFoldersOnlyTheRootIsSearched()
    {
        var steam = Path.Combine(root, "steam");
        var proton = AddProton(Path.Combine(steam, "steamapps", "common", "Proton 9.0"));

        Assert.Equal([proton], LinuxModInstaller.FindProtonVersions(steam));
    }

    private static string AddProton(string directory)
    {
        Directory.CreateDirectory(directory);
        var script = Path.Combine(directory, "proton");
        File.WriteAllText(script, "#!/usr/bin/env python3\n");
        return script;
    }

    private static void WriteLibraryFolders(string steam, params string[] libraries)
    {
        Directory.CreateDirectory(Path.Combine(steam, "steamapps"));
        var entries = libraries.Select((path, index) =>
            $"\t\"{index}\"\n\t{{\n\t\t\"path\"\t\t\"{path}\"\n\t}}\n");
        File.WriteAllText(Path.Combine(steam, "steamapps", "libraryfolders.vdf"),
            "\"libraryfolders\"\n{\n" + string.Concat(entries) + "}\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }
}
