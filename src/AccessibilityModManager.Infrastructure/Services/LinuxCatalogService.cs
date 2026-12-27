using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Detection;
using AccessibilityModManager.Infrastructure.Installer;
using AccessibilityModManager.Infrastructure.Patreon;
using AccessibilityModManager.Infrastructure.Security;
using Serilog;

namespace AccessibilityModManager.Infrastructure.Services;

public sealed record LinuxAuthorEntry(CatalogSource Source, PluginRepoIndex? Index)
{
    public string Id => Source.PluginId;
    public string Author => Index?.Author?.DisplayName ?? Source.RegistryEntry?.Author ??
        Source.UserDisplayName ?? Id;
    public string Description => Index?.Author?.Bio ?? Source.RegistryEntry?.Description ?? "";
    public Uri? Website => Uri.TryCreate(Index?.Author?.WebsiteUrl, UriKind.Absolute, out var website)
        ? website : Source.RegistryEntry?.Website;
    public IReadOnlyDictionary<string, Uri> Links
    {
        get
        {
            var links = new Dictionary<string, Uri>(Source.RegistryEntry?.Links ?? []);
            Add("Discord", Index?.Author?.DiscordUrl);
            Add("Patreon", Index?.Author?.PatreonUrl);
            Add("GitHub", Index?.Author?.GitHubUrl);
            Add("Donate", Index?.Author?.DonationUrl);
            return links;

            void Add(string label, string? value)
            {
                if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
                    links[label] = uri;
            }
        }
    }
}

public sealed record LinuxModEntry(
    LinuxAuthorEntry Author, GameDefinition Game, IReadOnlyList<ModRelease> Releases,
    GameInstall? Install, string? InstalledVersion, string? InstalledTarget,
    ProtonSteamSetupState? OwnSetup, ProtonSteamSetupState? OtherSetup)
{
    public string ModName => !string.IsNullOrWhiteSpace(Game.ModName) ? Game.ModName! :
        Releases.Select(release => release.PackageUrl)
            .FirstOrDefault(url => url is not null && url.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            ?.Segments.ElementAtOrDefault(2)?.TrimEnd('/') ?? "mod";

    public string Status => Install is null ? "Game not detected" :
        OtherSetup is { } other && other.PluginId == Author.Id
            ? $"v{other.Version} installed in an earlier local setup" :
        OtherSetup is not null ? $"v{OtherSetup.Version} installed from another author" :
        InstalledVersion is null ? "Not installed" : $"v{InstalledVersion} installed";

    public override string ToString() =>
        $"{ModName} by {Author.Author} for {Game.DisplayName}, {Status}";

    /// <summary>
    /// Patreon releases listed only so the user learns to sign in again: the session cannot yet
    /// check them (<see cref="PatreonService.NeedsSignInAgainFor"/>).
    /// </summary>
    public IReadOnlySet<ModRelease> ReleasesNeedingPatreonSignIn { get; init; } = new HashSet<ModRelease>();

    /// <summary>
    /// A game the catalog identifies by Steam app ID. It is found through Steam only; the manager
    /// never asks for its folder.
    /// </summary>
    public bool IsSteamGame => !string.IsNullOrWhiteSpace(Game.EffectiveSteamAppId);

    /// <summary>True when the release replaces the installed mod in the same kind of setup.</summary>
    public bool CanUpdateTo(ModRelease release) =>
        MatchesInstalledTarget(release) &&
        (InstalledTarget is ReleaseTarget.Linux or ReleaseTarget.XivLauncher || OwnSetup is not null);

    /// <summary>
    /// <paramref name="preferred"/> when the mod has releases in it, otherwise the channel of its
    /// newest release, as the manager's channel list selects.
    /// </summary>
    public string EffectiveChannel(string preferred) =>
        Releases.Any(release => release.Channel == preferred) ? preferred :
        Releases.OrderByDescending(release => release.Version, VersionComparer.Instance)
            .Select(release => release.Channel).FirstOrDefault() ?? preferred;

    /// <summary>
    /// The newest release in the <see cref="EffectiveChannel"/> that is newer than the installed version
    /// and fits the installed setup, preferring a Proton package over a Windows one of the same version.
    /// A release awaiting a new Patreon sign-in is not an update: the user may not be entitled to it,
    /// and counting it would hide an installable update and announce one that may never arrive.
    /// </summary>
    public ModRelease? NewestUpdate(string channel) => InstalledVersion is null ? null :
        Releases.Where(release => release.Channel == EffectiveChannel(channel) && MatchesInstalledTarget(release) &&
                                  !ReleasesNeedingPatreonSignIn.Contains(release) &&
                                  VersionComparer.Instance.Compare(release.Version, InstalledVersion) > 0)
            .OrderByDescending(release => release.Version, VersionComparer.Instance)
            .ThenBy(release => ReleaseTarget.ForRuntime(release.TargetPlatform) == ReleaseTarget.Proton ? 0 : 1)
            .FirstOrDefault();

    /// <summary>
    /// The newest release in the <see cref="EffectiveChannel"/>, preferring a Proton package over a Windows
    /// one of the same version, as the manager's version list does. A release awaiting a new Patreon
    /// sign-in is chosen only when the channel has nothing else, so its reason is shown instead of
    /// an empty choice.
    /// </summary>
    public ModRelease? NewestRelease(string channel) =>
        Releases.Where(release => release.Channel == EffectiveChannel(channel))
            .OrderBy(release => ReleasesNeedingPatreonSignIn.Contains(release) ? 1 : 0)
            .ThenByDescending(release => release.Version, VersionComparer.Instance)
            .ThenBy(release => ReleaseTarget.ForRuntime(release.TargetPlatform) == ReleaseTarget.Proton ? 0 : 1)
            .FirstOrDefault();

    /// <summary>
    /// Why the release cannot be installed without the manager's window, or null when it can. The
    /// window is needed to choose a game folder or a local Patreon ZIP, or to close Steam for an
    /// XIVLauncher setup.
    /// </summary>
    public string? InstallWithoutWindowUnavailableReason(ModRelease release)
    {
        if (InstalledVersion is not null) return "This mod is already installed.";
        if (Install is null) return "The game was not found on this computer.";
        if (InstallUnavailableReason(release) is { } reason) return reason;
        return WindowOnlyReason(release);
    }

    /// <summary>
    /// The release to install straight after the manager installs the game itself, or null when the
    /// game is already here, the manager cannot install it, or the release needs another step first.
    /// </summary>
    public ModRelease? ReleaseToInstallWithGame(string channel) =>
        Install is null && InstalledVersion is null && NativeGameInstaller.Available(Game).Count > 0 &&
        !string.IsNullOrWhiteSpace(Game.LinuxExeName) && NewestRelease(channel) is { } release &&
        ReleaseTarget.ForRuntime(release.TargetPlatform) == ReleaseTarget.Linux &&
        !ReleasesNeedingPatreonSignIn.Contains(release) && WindowOnlyReason(release) is null ? release : null;

    /// <summary>
    /// Why the mod cannot be uninstalled without the manager's window, or null when it can. An
    /// XIVLauncher setup needs Steam closed, which only the window arranges.
    /// </summary>
    public string? UninstallWithoutWindowUnavailableReason()
    {
        if (InstalledVersion is null) return "This mod is not installed.";
        if (InstalledTarget == ReleaseTarget.XivLauncher)
            return "Remove XIVLauncher mods from the Accessibility Mod Manager, which closes Steam while it changes them.";
        if (Install is null) return "The game was not found on this computer.";
        if (InstalledTarget != ReleaseTarget.Linux && OwnSetup is null)
            return "The installed mod has no verified Steam setup record. It was left untouched.";
        return null;
    }

    /// <summary>
    /// Why the update cannot run without the manager's window, or null when it can: the window
    /// is needed to choose a local Patreon ZIP or to close Steam for an XIVLauncher setup.
    /// </summary>
    public string? UpdateWithoutWindowUnavailableReason(ModRelease release)
    {
        if (!MatchesInstalledTarget(release)) return "This release uses a different setup from the installed mod.";
        if (InstallUnavailableReason(release) is { } reason) return reason;
        if (!CanUpdateTo(release)) return "The installed mod has no verified Steam setup record.";
        return WindowOnlyReason(release);
    }

    private static string? WindowOnlyReason(ModRelease release)
    {
        if (ReleaseTarget.ForRuntime(release.TargetPlatform) == ReleaseTarget.XivLauncher)
            return "Set up XIVLauncher mods from the Accessibility Mod Manager, which closes Steam while it changes them.";
        if (release.Patreon is { } gate && string.IsNullOrWhiteSpace(gate.ServerUrl))
            return "Choose this Patreon release's ZIP in the Accessibility Mod Manager.";
        return null;
    }

    private bool MatchesInstalledTarget(ModRelease release) =>
        ReleaseTarget.Normalize(InstalledTarget) ==
        (ReleaseTarget.ForRuntime(release.TargetPlatform) is ReleaseTarget.Linux or ReleaseTarget.XivLauncher
            ? ReleaseTarget.ForRuntime(release.TargetPlatform) : ReleaseTarget.Proton);

    /// <summary>Why the release cannot be installed or updated here, or null when it can.</summary>
    public string? InstallUnavailableReason(ModRelease release)
    {
        if (ReleasesNeedingPatreonSignIn.Contains(release)) return PatreonService.SignInAgainMessage;
        if (Install is null) return IsSteamGame
            ? "Install this game through Steam to install the mod."
            : "Choose the game's installation folder first.";
        var target = ReleaseTarget.ForRuntime(release.TargetPlatform);
        if (target == ReleaseTarget.XivLauncher)
        {
            if (OwnSetup is not null || OtherSetup is not null)
                return "Remove the existing Proton launch setup before installing XIVLauncher.";
            if (!Game.Dependencies.Any(d => d.Fix?.Xlm is not null))
                return "The author needs to add the XIVLauncher on Linux (XLM) dependency.";
            try { _ = XivLauncherPaths.Resolve(Install); return null; }
            catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException) { return ex.Message; }
        }
        if (target == ReleaseTarget.Windows && Game.Dependencies.Any(d => d.Fix?.Xlm is not null))
            return "Choose an XIVLauncher on Linux release. This Windows package uses a different launcher setup.";
        if (target == ReleaseTarget.Linux)
        {
            if (string.IsNullOrWhiteSpace(Game.LinuxExeName))
                return "This catalog has no native Linux executable for the game.";
            var executable = PathSafety.CombineContained(Install.InstallPath,
                Game.LinuxExeName.Replace('\\', '/'));
            return File.Exists(executable) ? null : "The native Linux executable is missing from this game folder.";
        }
        if (string.IsNullOrWhiteSpace(Game.EffectiveSteamAppId) || Install.SteamRootPath is null)
            return "This Windows release needs a game detected through Steam for Proton setup.";
        if (Install.ProtonPrefixPath is null)
            return "Launch the game once through Steam with Proton, then refresh Mods.";
        if (OtherSetup is not null)
            return OtherSetup.PluginId == Author.Id
                ? "An earlier local installation of this mod already owns the Steam setup. " +
                  "Keep using Steam Play; its ownership must be migrated before an update."
                : "Another author owns this game's Steam mod setup.";
        return null;
    }
}

public sealed record LinuxCatalog(
    IReadOnlyList<LinuxModEntry> Mods, IReadOnlyList<LinuxAuthorEntry> Authors,
    IReadOnlyList<UserPluginSource> UserSources,
    IReadOnlyList<string> Unavailable, bool FromCache, IReadOnlyList<ObservedPluginGames> Observations,
    ObservedRegistry Registry);

public sealed class LinuxCatalogService(HttpClient httpClient, ILogger logger,
    PatreonService? patreon = null)
{
    public async Task<LinuxCatalog> LoadAsync(CancellationToken ct = default)
    {
        var config = await new ConfigService(logger).LoadAsync();
        var registry = await new PluginRegistryClient(httpClient, logger,
            new RegistrySignatureVerifier(RegistryTrustKey.PublicKeyPem, logger))
            .FetchRegistryAsync(new Uri(config.PluginRegistryUrl), ct);
        var repoClient = new PluginRepoClient(httpClient, logger);
        var detector = new SteamDetector(new GameVerifier(logger), logger);
        var receipts = new ReceiptStore(logger);
        var setupRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AccessibilityModManager", "proton-setups");
        var installedPluginIds = await receipts.InstalledPluginIdsAsync();
        var observations = new List<ObservedPluginGames>();
        var mods = new List<LinuxModEntry>();
        var authors = new List<LinuxAuthorEntry>();
        var unavailable = new List<string>();
        var fromCache = registry.FromCache;
        var accepted = UserPluginSourceValidation.Accept(config.UserPluginSources);
        var resolution = CatalogSourceResolver.Resolve(registry.Value.Plugins, accepted.Accepted);
        unavailable.AddRange(accepted.Rejected.Select(item => item.Describe + ": " + item.Reason));
        unavailable.AddRange(resolution.Refused.Select(item => item.Describe + ": " + item.Reason));

        foreach (var source in resolution.Sources)
        {
            try
            {
                var fetched = await repoClient.FetchPluginIndexAsync(source, ct);
                fromCache |= fetched.FromCache;
                var index = fetched.Value;
                var author = new LinuxAuthorEntry(source, index);
                authors.Add(author);
                if (!fetched.FromCache && fetched.LiveRejectionReason is null &&
                    (source.IsUserAdded || installedPluginIds.Contains(source.PluginId)))
                    observations.Add(new(UserPluginSource.AcceptanceKey(source.PluginId, source.IndexUrl.AbsoluteUri),
                        author.Author, index.Games));
                var steamGames = index.Games.Where(game => !string.IsNullOrWhiteSpace(game.EffectiveSteamAppId)).ToArray();
                var installs = await detector.DetectInstalledGamesAsync(steamGames, source.PluginId, ct);
                var installByGame = installs.ToDictionary(install => install.Game.GameId);
                foreach (var game in index.Games)
                {
                    if (!index.ReleasesByGameId.TryGetValue(game.GameId, out var allReleases)) continue;
                    var releases = allReleases.Select(release => ReleasePackages.ForPlatform(release, linux: true)).Where(release =>
                            (release.PackageUrl is not null ||
                             release.Patreon is { } gate && patreon is not null &&
                             (patreon.IsCampaignOwner(gate.CampaignId) || patreon.IsEntitled(gate) ||
                              patreon.NeedsSignInAgainFor(gate))) &&
                            ReleaseTarget.Normalize(release.TargetPlatform) is
                                ReleaseTarget.Windows or ReleaseTarget.Proton or ReleaseTarget.Linux or ReleaseTarget.WindowsLinux or ReleaseTarget.XivLauncher)
                        .OrderByDescending(release => release.Version, VersionComparer.Instance)
                        .ToArray();
                    if (releases.Length == 0) continue;
                    installByGame.TryGetValue(game.GameId, out var install);
                    if (install is null && config.KnownGameOverrides.TryGetValue(game.GameId, out var overridePath) &&
                        new GameVerifier(logger).VerifyInstallPath(game, overridePath))
                        install = new GameInstall
                        {
                            Game = game, PluginId = source.PluginId,
                            InstallPath = overridePath, IsValid = true
                        };
                    if (install is null && game.LinuxExeName is { } nativeExe &&
                        NativeGameInstaller.Available(game).Count > 0 &&
                        config.InstalledEmulators.TryGetValue("linux:" + nativeExe, out var emulatorPath) &&
                        File.Exists(PathSafety.CombineContained(emulatorPath, nativeExe)) &&
                        new GameVerifier(logger).VerifyInstallPath(game, emulatorPath))
                        install = new GameInstall { Game = game, PluginId = source.PluginId, InstallPath = emulatorPath, IsValid = true };
                    var receipt = await receipts.LoadAsync(game.GameId, source.PluginId);
                    var setups = install is null || string.IsNullOrWhiteSpace(game.EffectiveSteamAppId)
                        ? [] : ProtonSteamSetupLookup.Find(setupRoot, game.EffectiveSteamAppId, install.InstallPath);
                    var ownSetup = setups.FirstOrDefault(state =>
                        state.GameId == game.GameId && state.PluginId == source.PluginId);
                    var otherSetup = setups.FirstOrDefault(state =>
                        state.GameId != game.GameId || state.PluginId != source.PluginId);
                    if (receipt is null && ownSetup is null && otherSetup?.PluginId == source.PluginId)
                        receipt = await receipts.LoadAsync(otherSetup.GameId, source.PluginId);
                    mods.Add(new LinuxModEntry(author, game, releases, install,
                        receipt?.InstalledVersion, receipt?.TargetPlatform, ownSetup, otherSetup)
                    {
                        ReleasesNeedingPatreonSignIn = releases
                            .Where(release => release.Patreon is { } gate && patreon?.NeedsSignInAgainFor(gate) == true)
                            .ToHashSet()
                    });
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.Warning(ex, "Could not load catalog for {PluginId}", source.PluginId);
                unavailable.Add(source.PluginId);
                if (source.RegistryEntry is not null)
                    authors.Add(new LinuxAuthorEntry(source, null));
            }
        }

        logger.Information("Linux catalog prepared {ModCount} available mods from {AuthorCount} authors; {RefusedCount} catalogs unavailable",
            mods.Count, authors.Count, unavailable.Count);
        return new LinuxCatalog(
            mods.OrderBy(mod => mod.ModName, StringComparer.CurrentCultureIgnoreCase).ToArray(),
            authors.OrderBy(author => author.Author, StringComparer.CurrentCultureIgnoreCase).ToArray(),
            accepted.Accepted,
            unavailable, fromCache, observations,
            new ObservedRegistry(registry.Value.Plugins.Select(plugin => new RegistryDeveloper(plugin.Id,
                authors.FirstOrDefault(author => author.Id == plugin.Id)?.Author ??
                (string.IsNullOrWhiteSpace(plugin.Author) ? plugin.Id : plugin.Author))).ToArray(),
                registry.FromCache));
    }
}
