using AccessibilityModManager.Core.Interfaces;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Detection;
using AccessibilityModManager.Infrastructure.Installer;
using AccessibilityModManager.Infrastructure.Patreon;
using AccessibilityModManager.Infrastructure.Security;
using Serilog;

namespace AccessibilityModManager.Infrastructure.Services;

public sealed class LinuxModInstaller(HttpClient httpClient, ILogger logger)
{
    public static IReadOnlyList<SteamAccountConfig> FindAccounts(GameInstall game) =>
        SteamLocalConfigLocator.Find(game.SteamRootPath
            ?? throw new InvalidOperationException("Steam did not report its installation folder."));

    public static IReadOnlyList<string> FindProtonVersions(GameInstall game) =>
        FindProtonVersions(game.SteamRootPath
            ?? throw new InvalidOperationException("Steam did not report its installation folder."));

    /// <summary>
    /// Every Proton Steam can use: custom tools in compatibilitytools.d, and Valve's Proton builds,
    /// which Steam installs like games into any Steam library, not only the one inside the Steam root.
    /// </summary>
    public static IReadOnlyList<string> FindProtonVersions(string steamRoot)
    {
        string[] roots =
        [
            "/usr/share/steam/compatibilitytools.d",
            Path.Combine(steamRoot, "compatibilitytools.d"),
            .. SteamLibraries(steamRoot).Select(library => Path.Combine(library, "steamapps", "common"))
        ];
        return roots.Where(Directory.Exists)
            .SelectMany(Directory.EnumerateDirectories)
            .Select(directory => Path.Combine(directory, "proton"))
            .Where(File.Exists)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>The Steam root and every library listed in its libraryfolders.vdf, each once.</summary>
    private static IEnumerable<string> SteamLibraries(string steamRoot)
    {
        yield return steamRoot;
        var vdf = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
        List<string> listed;
        try
        {
            listed = File.Exists(vdf) ? VdfParser.ParseLibraryFolders(File.ReadAllText(vdf)) : [];
        }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(steamRoot));
        foreach (var library in listed)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(library));
            if (!string.Equals(full, root, StringComparison.Ordinal))
                yield return full;
        }
    }

    public async Task InstallAsync(LinuxModEntry mod, ModRelease release,
        SteamAccountConfig? account, string? proton, bool update,
        IDependencyHost dependencyHost, PatreonService patreon,
        string? localPackagePath = null, IProgress<ProgressInfo>? progress = null,
        ISteamLaunchOptions? launchOptions = null, CancellationToken ct = default)
    {
        var target = ReleaseTarget.ForRuntime(release.TargetPlatform);
        if (launchOptions is not null && target == ReleaseTarget.XivLauncher)
            throw new InvalidOperationException("XIVLauncher setups cannot use launch options supplied by a running Steam client.");
        var game = target == ReleaseTarget.XivLauncher ? RequireInstall(mod) :
            target == ReleaseTarget.Linux ? RequireNativeGame(mod) : RequireProtonGameWithExecutable(mod);
        var packagePath = Path.Combine(Path.GetTempPath(),
            "amm-catalog-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            var repo = new PluginRepoClient(httpClient, logger);
            if (release.Patreon is { } gate)
            {
                if (!patreon.IsCampaignOwner(gate.CampaignId) &&
                    (!await patreon.RefreshEntitlementsAsync(ct) || !patreon.IsEntitled(gate)))
                    throw new InvalidOperationException(patreon.NeedsSignInAgainFor(gate)
                        ? PatreonService.SignInAgainMessage
                        : "Your Patreon access to this release could not be confirmed.");
                if (!string.IsNullOrWhiteSpace(gate.ServerUrl))
                    await patreon.DownloadFromServerAsync(gate.ServerUrl, packagePath, progress, ct);
                else if (localPackagePath is not null)
                    File.Copy(localPackagePath, packagePath);
                else
                    throw new InvalidOperationException("Choose the Patreon package ZIP before installing.");
            }
            else if (release.PackageUrl is not null)
                await new PackageDownloader(repo, httpClient, patreon, logger)
                    .DownloadAsync(release.PackageUrl, packagePath, progress, ct);
            else
                throw new InvalidOperationException("This release has no package address.");
            if (!await repo.VerifySha256Async(packagePath, release.Sha256, ct))
                throw new InvalidDataException("The downloaded package does not match its catalog SHA-256.");
            await new PluginDirectoryClient(httpClient).RequireAvailableAsync(mod.Author.Source.IndexUrl.AbsoluteUri, ct);
            progress?.Report(new ProgressInfo
            {
                Percentage = 100,
                StatusText = target == ReleaseTarget.Linux
                    ? "Preparing the verified native package, then installing the mod."
                    : "Preparing the verified loader and speech bridge, then installing the mod."
            });
            if (target == ReleaseTarget.XivLauncher)
            {
                await CreateXivLauncherSetup().InstallAsync(game, release, packagePath,
                    account?.ConfigPath ?? throw new InvalidOperationException("Choose a Steam account."),
                    update, dependencyHost, progress, ct);
                return;
            }
            if (target == ReleaseTarget.Linux)
            {
                var installer = CreateInstallerEngine();
                if (update)
                    await installer.UpdateAsync(game, release, packagePath, dependencyHost: dependencyHost, ct: ct);
                else
                    await installer.InstallAsync(game, release, packagePath, dependencyHost: dependencyHost, ct: ct);
                return;
            }

            var coordinator = CreateCoordinator(account ?? throw new InvalidOperationException("Choose a Steam account."),
                proton ?? throw new InvalidOperationException("Choose a Proton version."));
            if (target == ReleaseTarget.Windows)
            {
                if (update)
                    await coordinator.UpdateCompatibleWindowsReleaseAsync(game, release, packagePath, ct, dependencyHost, launchOptions);
                else
                    await coordinator.InstallCompatibleWindowsReleaseAsync(game, release, packagePath, ct, dependencyHost, launchOptions);
            }
            else if (update)
                await coordinator.UpdateAsync(game, release, packagePath, ct, dependencyHost, launchOptions);
            else
                await coordinator.InstallAsync(game, release, packagePath, ct, dependencyHost, launchOptions);
        }
        finally
        {
            if (File.Exists(packagePath)) File.Delete(packagePath);
        }
    }

    /// <summary>Returns the Steam setup outcome for a Proton mod, or null for other targets.</summary>
    public async Task<ProtonUninstallResult?> UninstallAsync(LinuxModEntry mod, SteamAccountConfig? account,
        string? proton, CancellationToken ct = default, ISteamLaunchOptions? launchOptions = null)
    {
        if (mod.InstalledTarget == ReleaseTarget.XivLauncher)
        {
            if (launchOptions is not null)
                throw new InvalidOperationException("XIVLauncher setups cannot use launch options supplied by a running Steam client.");
            await CreateXivLauncherSetup().UninstallAsync(RequireInstall(mod), ct);
            return null;
        }
        if (mod.InstalledTarget == ReleaseTarget.Linux)
        {
            await CreateInstallerEngine().UninstallAsync(RequireNativeGame(mod), mod.Author.Id, ct: ct);
            return null;
        }
        if (mod.OwnSetup is null)
            throw new InvalidOperationException("The installed mod has no verified Steam setup record. It was left untouched.");
        return await CreateCoordinator(account ?? throw new InvalidOperationException("Choose a Steam account."), proton)
            .UninstallAsync(RequireProtonGame(mod), mod.Author.Id, ct, launchOptions);
    }

    public Task CompleteInterruptedAsync(LinuxModEntry mod, SteamAccountConfig account, string proton,
        CancellationToken ct = default) =>
        CreateCoordinator(account, proton).CompleteInterruptedInstallAsync(RequireProtonGame(mod), mod.Author.Id, ct);

    private static GameInstall RequireProtonGameWithExecutable(LinuxModEntry mod)
    {
        return SteamGameExecutableResolver.Resolve(RequireProtonGame(mod));
    }

    private static GameInstall RequireInstall(LinuxModEntry mod) => mod.Install ??
        throw new InvalidOperationException($"{mod.Game.DisplayName} was not detected. Choose its game folder first.");

    private static GameInstall RequireNativeGame(LinuxModEntry mod)
    {
        var game = RequireInstall(mod);
        if (string.IsNullOrWhiteSpace(game.Game.LinuxExeName))
            throw new InvalidOperationException("This native Linux game needs a declared Linux executable in its catalog.");
        var executable = PathSafety.CombineContained(game.InstallPath,
            game.Game.LinuxExeName.Replace('\\', '/'));
        if (!File.Exists(executable))
            throw new InvalidOperationException("The declared native Linux game executable was not found.");
        return game;
    }

    private static GameInstall RequireProtonGame(LinuxModEntry mod)
    {
        var game = RequireInstall(mod);
        if (game.ProtonPrefixPath is null)
            throw new InvalidOperationException("The game's Proton prefix is missing. Launch it once from Steam first.");
        return game;
    }

    public XivLauncherSetup CreateXivLauncherSetup() => new(CreateInstallerEngine(), new ReceiptStore(logger),
        httpClient, logger, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AccessibilityModManager", "xivlauncher-setups"),
        configureFrontend: steamRoot => XivLauncherFrontendInstaller.EnsureInstalled(steamRoot));

    /// <summary>Uninstall passes no Proton: it never runs one.</summary>
    private ProtonSteamInstallCoordinator CreateCoordinator(SteamAccountConfig account, string? proton)
    {
        var receipts = new ReceiptStore(logger);
        var installer = CreateInstallerEngine(receipts);
        var dataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AccessibilityModManager");
        return new ProtonSteamInstallCoordinator(installer, receipts,
            new ProtonPackageInspector(logger),
            new ProtonWindowsDesktopRuntime(httpClient, Path.Combine(dataRoot, "downloads")),
            new ProtonVisualCppRuntime(httpClient, Path.Combine(dataRoot, "downloads")),
            new SteamLocalConfigStore(account.ConfigPath), Path.Combine(dataRoot, "proton-setups"),
            Path.Combine(AppContext.BaseDirectory, "steam-proton-launch"), proton, logger);
    }

    private InstallerEngine CreateInstallerEngine(ReceiptStore? receipts = null)
    {
        var backup = new BackupManager(logger);
        return new InstallerEngine(backup, new InstallActionExecutor(backup, logger),
            new InstallVerifier(logger), new ManifestParser(logger), new SafeZipExtractor(logger),
            receipts ?? new ReceiptStore(logger), new DependencyChecker(logger),
            new LifecycleScriptRunner(logger),
            new DependencyAutoInstaller(httpClient, new DependencyReceiptStore(logger), logger),
            new GameVerifier(logger), logger);
    }
}
