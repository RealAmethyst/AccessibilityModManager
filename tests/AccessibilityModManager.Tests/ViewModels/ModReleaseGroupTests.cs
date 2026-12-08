using AccessibilityModManager.App.ViewModels;
using AccessibilityModManager.Core.Models;
using Xunit;

namespace AccessibilityModManager.Tests.ViewModels;

/// <summary>
/// The Update button beside Play, and what a card offers when the game itself was not found.
/// </summary>
public sealed class ModReleaseGroupTests
{
    private static ModRelease Release(string version) => new()
    {
        GameId = "game", PluginId = "dev", Version = version, Channel = "stable",
        PackageUrl = new Uri("https://example.invalid/" + version + ".zip"), Sha256 = new string('a', 64)
    };

    private static ModReleaseGroup Group(IReadOnlySet<ModRelease>? needSignIn = null, string? installed = "1.0.0",
        bool gameInstalled = true, bool needsSteamInstall = false, params ModRelease[] releases) => new()
    {
        PluginId = "dev", DeveloperName = "Dev", Releases = [.. releases], SelectedRelease = releases[0],
        ExplicitModName = "Mod", InstalledVersion = installed, IsGameInstalled = gameInstalled,
        NeedsSteamInstall = needsSteamInstall, ReleasesNeedingSignIn = needSignIn ?? new HashSet<ModRelease>()
    };

    [Fact]
    public void Newest_update_is_the_newest_installable_release_newer_than_the_installed_one()
    {
        var newest = Release("1.2.0");
        var middle = Release("1.1.0");
        var group = Group(new HashSet<ModRelease> { newest }, releases: [newest, middle, Release("1.0.0")]);
        Assert.Same(middle, group.NewestUpdate);
        Assert.Equal("Update Mod to 1.1.0", group.NewestUpdateButtonName);
        group.InstalledVersion = "1.1.0";
        Assert.False(group.HasNewestUpdate);
    }

    [Fact]
    public void No_update_without_an_installed_mod_or_a_found_game()
    {
        Assert.Null(Group(installed: null, releases: [Release("2.0.0")]).NewestUpdate);
        var missingGame = Group(gameInstalled: false, releases: [Release("2.0.0")]);
        Assert.Null(missingGame.NewestUpdate);
        Assert.False(missingGame.ShowUpdate);
        Assert.False(missingGame.ShowUninstall);
    }

    [Fact]
    public void A_steam_game_that_was_not_found_offers_no_install()
    {
        var group = Group(installed: null, gameInstalled: false, needsSteamInstall: true, releases: [Release("1.0.0")]);
        Assert.False(group.ShowInstall);
        Assert.True(Group(installed: null, gameInstalled: false, releases: [Release("1.0.0")]).ShowInstall);
    }
}
