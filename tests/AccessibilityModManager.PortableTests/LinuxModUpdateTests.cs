using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Services;

namespace AccessibilityModManager.PortableTests;

public sealed class LinuxModUpdateTests
{
    private static readonly GameDefinition Game = new()
    {
        GameId = "example", DisplayName = "Example Game", SteamAppId = "123", ExeName = "Game.exe"
    };

    [Fact]
    public void NewestUpdateTakesTheNewestNewerReleaseForTheInstalledSetupAndChannel()
    {
        var mod = ProtonMod("1.0", ownSetup: true,
            Release("0.9", ReleaseTarget.Proton),
            Release("1.1", ReleaseTarget.Proton),
            Release("1.2", ReleaseTarget.Windows),
            Release("1.2", ReleaseTarget.Proton),
            Release("1.4", ReleaseTarget.Linux),
            Release("1.3", ReleaseTarget.Proton, channel: "beta"));

        var stable = mod.NewestUpdate("stable");
        Assert.NotNull(stable);
        Assert.Equal("1.2", stable.Version);
        Assert.Equal(ReleaseTarget.Proton, stable.TargetPlatform);
        Assert.Equal("1.3", mod.NewestUpdate("beta")?.Version);
    }

    [Fact]
    public void NoUpdateWhenNothingNewerFitsOrTheModIsNotInstalled()
    {
        Assert.Null(ProtonMod("1.1", ownSetup: true,
            Release("1.1", ReleaseTarget.Proton), Release("1.0", ReleaseTarget.Proton),
            Release("2.0", ReleaseTarget.Linux)).NewestUpdate("stable"));
        Assert.Null(ProtonMod(null, ownSetup: false, Release("2.0", ReleaseTarget.Proton)).NewestUpdate("stable"));
    }

    [Fact]
    public void UpdateWithoutTheWindowIsRefusedWhenItNeedsAChoiceOrASetupRecord()
    {
        var ready = ProtonMod("1.0", ownSetup: true, Release("1.1", ReleaseTarget.Proton));
        Assert.True(ready.CanUpdateTo(ready.Releases[0]));
        Assert.Null(ready.UpdateWithoutWindowUnavailableReason(ready.Releases[0]));

        var noRecord = ProtonMod("1.0", ownSetup: false, Release("1.1", ReleaseTarget.Proton));
        Assert.False(noRecord.CanUpdateTo(noRecord.Releases[0]));
        Assert.Equal("The installed mod has no verified Steam setup record.",
            noRecord.UpdateWithoutWindowUnavailableReason(noRecord.Releases[0]));

        var localPatreon = ProtonMod("1.0", ownSetup: true, Release("1.1", ReleaseTarget.Proton,
            patreon: new PatreonGate { CampaignId = "1", TierIds = ["2"] }));
        Assert.True(localPatreon.CanUpdateTo(localPatreon.Releases[0]));
        Assert.Contains("Patreon release's ZIP",
            localPatreon.UpdateWithoutWindowUnavailableReason(localPatreon.Releases[0]));

        var serverPatreon = ProtonMod("1.0", ownSetup: true, Release("1.1", ReleaseTarget.Proton,
            patreon: new PatreonGate { CampaignId = "1", TierIds = ["2"], ServerUrl = "https://example.org/download" }));
        Assert.Null(serverPatreon.UpdateWithoutWindowUnavailableReason(serverPatreon.Releases[0]));

        var otherSetup = ProtonMod("1.0", ownSetup: true, Release("1.1", ReleaseTarget.Linux));
        Assert.Equal("This release uses a different setup from the installed mod.",
            otherSetup.UpdateWithoutWindowUnavailableReason(otherSetup.Releases[0]));
    }

    [Fact]
    public void InstallWithoutTheWindowNeedsTheGameAndNoChoice()
    {
        var ready = ProtonMod(null, ownSetup: false, Release("1.0", ReleaseTarget.Proton), Release("1.1", ReleaseTarget.Windows),
            Release("1.1", ReleaseTarget.Proton), Release("1.2", ReleaseTarget.Proton, channel: "beta"));
        var newest = ready.NewestRelease("stable");
        Assert.NotNull(newest);
        Assert.Equal("1.1", newest.Version);
        Assert.Equal(ReleaseTarget.Proton, newest.TargetPlatform);
        Assert.Null(ready.InstallWithoutWindowUnavailableReason(newest));
        // A mod without releases in the preferred channel offers its newest release's channel.
        Assert.Equal("1.2", ready.NewestRelease("nightly")?.Version);
        var stableOnly = ProtonMod(null, ownSetup: false, Release("1.0", ReleaseTarget.Proton));
        Assert.Equal("stable", stableOnly.EffectiveChannel("beta"));
        Assert.Equal("1.0", stableOnly.NewestRelease("beta")?.Version);

        var installed = ProtonMod("1.0", ownSetup: true, Release("1.1", ReleaseTarget.Proton));
        Assert.Equal("This mod is already installed.", installed.InstallWithoutWindowUnavailableReason(installed.Releases[0]));

        var missingGame = ready with { Install = null };
        Assert.Equal("The game was not found on this computer.", missingGame.InstallWithoutWindowUnavailableReason(newest));

        var localPatreon = ProtonMod(null, ownSetup: false, Release("1.1", ReleaseTarget.Proton,
            patreon: new PatreonGate { CampaignId = "1", TierIds = ["2"] }));
        Assert.Contains("Patreon release's ZIP", localPatreon.InstallWithoutWindowUnavailableReason(localPatreon.Releases[0]));
    }

    [Fact]
    public void AGameTheManagerInstallsIsFollowedByItsModOnlyWhenNothingElseIsNeeded()
    {
        var installer = new Dependency
        {
            Id = "game", Type = "system", IsGameInstaller = true, TargetPlatforms = [ReleaseTarget.Linux],
            Fix = new DependencyFix
            {
                DownloadUrl = "https://example.org/game.zip",
                AutoInstall = new ExtractAppAutoInstall { Sha256 = new string('0', 64) }
            }
        };
        GameDefinition Portable(params Dependency[] dependencies) => new()
        {
            GameId = Game.GameId, DisplayName = Game.DisplayName, ExeName = "Game.exe", LinuxExeName = "Game",
            Dependencies = [.. dependencies]
        };
        var game = Portable(installer);
        var native = Release("1.0", ReleaseTarget.Linux);
        LinuxModEntry Missing(GameDefinition definition, params ModRelease[] releases) =>
            ProtonMod(null, ownSetup: false, releases) with { Game = definition, Install = null };

        Assert.Same(native, Missing(game, native).ReleaseToInstallWithGame("stable"));
        // Already here, or nothing the manager can install.
        Assert.Null((ProtonMod(null, ownSetup: false, native) with { Game = game }).ReleaseToInstallWithGame("stable"));
        Assert.Null(Missing(Portable(), native).ReleaseToInstallWithGame("stable"));
        // Needs Steam setup, a new Patreon sign-in or a ZIP the user chooses.
        Assert.Null(Missing(game, Release("1.0", ReleaseTarget.Proton)).ReleaseToInstallWithGame("stable"));
        Assert.Null((Missing(game, native) with { ReleasesNeedingPatreonSignIn = new HashSet<ModRelease> { native } })
            .ReleaseToInstallWithGame("stable"));
        Assert.Null(Missing(game, Release("1.0", ReleaseTarget.Linux,
            patreon: new PatreonGate { CampaignId = "1", TierIds = ["2"] })).ReleaseToInstallWithGame("stable"));
    }

    private static ModRelease Release(string version, string target, string channel = "stable",
        PatreonGate? patreon = null) => new()
    {
        GameId = Game.GameId, PluginId = "amethyst", Version = version, Channel = channel,
        TargetPlatform = target, Sha256 = new string('0', 64), Patreon = patreon,
        PackageUrl = patreon is null ? new Uri("https://example.org/mod.zip") : null
    };

    private static LinuxModEntry ProtonMod(string? installedVersion, bool ownSetup, params ModRelease[] releases)
    {
        var author = new LinuxAuthorEntry(CatalogSource.FromUserSource(new UserPluginSource
        {
            PluginId = "amethyst", IndexUrl = "https://example.org/index.json"
        }), null);
        var install = new GameInstall
        {
            Game = Game, PluginId = "amethyst", InstallPath = "/games/example", IsValid = true,
            SteamRootPath = "/steam", ProtonPrefixPath = "/steam/steamapps/compatdata/123/pfx"
        };
        var setup = ownSetup
            ? new ProtonSteamSetupState(Game.GameId, "amethyst", installedVersion ?? "1.0", install.InstallPath,
                "123", install.ProtonPrefixPath, new SteamLaunchOptionsPlan("", "%command%"), [])
            : null;
        return new LinuxModEntry(author, Game, releases, install, installedVersion,
            installedVersion is null ? null : ReleaseTarget.Proton, setup, null);
    }
}
