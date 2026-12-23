using System.Reflection.PortableExecutable;
using System.Text.Json;
using AccessibilityModManager.Core.Interfaces;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Detection;
using AccessibilityModManager.Infrastructure.Installer;
using AccessibilityModManager.Infrastructure.Security;
using Serilog;

namespace AccessibilityModManager.Infrastructure.Services;

/// <summary>
/// Keeps the package receipt and Steam launch-option ownership linked. Steam must be closed
/// before its settings file is changed; an update may instead hand the new launch options to a
/// running Steam client. An interrupted setup keeps its record so it can be completed or removed.
/// </summary>
public sealed class ProtonSteamInstallCoordinator(
    IInstallerEngine installer,
    IReceiptStore receipts,
    ProtonPackageInspector packageInspector,
    ProtonWindowsDesktopRuntime runtime,
    ProtonVisualCppRuntime visualCppRuntime,
    SteamLocalConfigStore steamConfig,
    string setupRoot,
    string wrapperPath,
    string? protonExecutable,
    ILogger logger)
{
    /// <summary>The selected Proton. Uninstall never runs Proton, so only changes that do require it.</summary>
    private string Proton => protonExecutable ?? throw new InvalidOperationException("Choose a Proton version.");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public async Task InstallCompatibleWindowsReleaseAsync(
        GameInstall game, ModRelease release, string packagePath, CancellationToken ct = default,
        IDependencyHost? dependencyHost = null, ISteamLaunchOptions? launchOptions = null)
    {
        using var adapted = await new ProtonWindowsPackageAdapter(logger)
            .PrepareAsync(game, release, packagePath, Proton, ct);
        await InstallAsync(game, adapted.Release, adapted.Path, ct, dependencyHost, launchOptions);
    }

    public async Task UpdateCompatibleWindowsReleaseAsync(
        GameInstall game, ModRelease release, string packagePath, CancellationToken ct = default,
        IDependencyHost? dependencyHost = null, ISteamLaunchOptions? launchOptions = null)
    {
        // Files this mod added earlier are not part of the game when its launch is re-analyzed.
        var receipt = await receipts.LoadAsync(game.Game.GameId, release.PluginId);
        var modFiles = (receipt?.Changes ?? [])
            .Where(change => change.Type == ChangeType.Added)
            .Select(change => change.RelativePath.Replace('\\', '/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var adapted = await new ProtonWindowsPackageAdapter(logger)
            .PrepareAsync(game, release, packagePath, Proton, ct, modFiles);
        await UpdateAsync(game, adapted.Release, adapted.Path, ct, dependencyHost, launchOptions);
    }

    /// <summary>
    /// Installs the mod and its launch text. As with <see cref="UpdateAsync"/>, a running Steam
    /// client can supply <paramref name="launchOptions"/> and apply the result itself.
    /// </summary>
    public async Task InstallAsync(
        GameInstall game, ModRelease release, string packagePath, CancellationToken ct = default,
        IDependencyHost? dependencyHost = null, ISteamLaunchOptions? launchOptions = null)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Proton Steam setup requires Linux.");
        EnsureGame(game, release);
        LinuxDependencySupport.EnsureSupported(game.Game);
        var steamLaunchOptions = launchOptions ?? steamConfig;
        steamLaunchOptions.EnsureWritable();
        if (!File.Exists(wrapperPath) ||
            (File.GetUnixFileMode(wrapperPath) &
             (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
            throw new InvalidOperationException("The Linux Steam launch wrapper is missing or is not executable.");
        if (!File.Exists(Proton))
            throw new InvalidOperationException("The selected Proton executable is missing.");
        // Parse the account settings before installing any Windows runtime in the prefix.
        await steamLaunchOptions.ReadLaunchOptionsAsync(game.Game.EffectiveSteamAppId!, ct);
        using var gameLock = LockGame(game, release.PluginId);
        var setupPath = SetupPath(game.Game.GameId, release.PluginId);
        if (File.Exists(setupPath))
            throw new InvalidOperationException("A Proton setup record already exists. Complete or uninstall it before another install.");
        var otherOwner = ProtonSteamSetupLookup.Find(setupRoot, game.Game.EffectiveSteamAppId!, game.InstallPath)
            .FirstOrDefault(state => state.GameId != game.Game.GameId || state.PluginId != release.PluginId);
        if (otherOwner is not null)
            throw new InvalidOperationException(
                $"Steam game {game.Game.EffectiveSteamAppId} already has a mod launch setup owned by " +
                $"{otherOwner.PluginId}/{otherOwner.GameId}. Resolve that installation before adding another setup.");
        if (await receipts.LoadAsync(game.Game.GameId, release.PluginId) is not null)
            throw new InvalidOperationException("This mod already has an install receipt. Use update or uninstall.");

        using var package = await packageInspector.PrepareAsync(packagePath, release, ct);
        var launch = package.Manifest.ProtonLaunch!;
        EnsureMatchesGame(launch, game.Game.EffectiveSteamAppId, game,
            "The package's Steam App ID or game executable differs from the detected game.");
        if (launch.UseInstalledWineDllProxy) VerifyPreinstalledProxy(game, launch);
        if (launch.WindowsDesktopRuntimeVersion is not null)
        {
            var compatPath = Path.GetDirectoryName(game.ProtonPrefixPath!)!;
            await EnsureDesktopRuntimeAsync(game, launch, new ProtonContext(Proton, game.SteamRootPath!,
                compatPath, game.Game.EffectiveSteamAppId!), ct);
        }
        if (package.RequiredVisualCppRuntimes != VisualCppArchitecture.None)
        {
            var compatPath = Path.GetDirectoryName(game.ProtonPrefixPath!)!;
            await visualCppRuntime.EnsureAsync(new ProtonContext(Proton, game.SteamRootPath!,
                compatPath, game.Game.EffectiveSteamAppId!), package.RequiredVisualCppRuntimes, ct);
        }

        var installed = false;
        try
        {
            await installer.InstallAsync(game, release, package.Path,
                dependencyHost: dependencyHost, ct: ct);
            installed = true;
            VerifyProxiesPresent(game, launch);

            var steamProgram = SteamStartedProgram(game, launch);
            var plan = await steamLaunchOptions.PlanAsync(game.Game.EffectiveSteamAppId!, wrapperPath,
                steamProgram, game.InstallPath, launch, ct);
            var reloadedFiles = launch.ReloadedRoot is null
                ? new List<OwnedProtonConfigFile>()
                : ProtonReloadedConfig.Plan(game, launch).ToList();
            var state = new ProtonSteamSetupState(
                game.Game.GameId, release.PluginId, release.Version, game.InstallPath,
                game.Game.EffectiveSteamAppId!, game.ProtonPrefixPath!, plan, reloadedFiles);
            await SaveStateAsync(setupPath, state);
            ProtonReloadedConfig.Apply(game, state.ReloadedFiles);
            await steamLaunchOptions.InstallAsync(game.Game.EffectiveSteamAppId!, plan, ct);
            logger.Information("Proton Steam setup complete for {PluginId}/{GameId}",
                release.PluginId, game.Game.GameId);
        }
        catch
        {
            if (installed && !File.Exists(setupPath))
            {
                // Before a setup record exists, Steam has not been changed. Restore package files.
                await installer.UninstallAsync(game, release.PluginId, ct: CancellationToken.None);
            }
            // After the setup record is saved, keep both it and the file receipt. Steam may
            // have changed; uninstall can inspect the exact current value and recover safely.
            throw;
        }
    }

    /// <summary>
    /// Updates the mod and its launch text. By default the launch options are changed in the
    /// account's settings file, which needs Steam closed; a running Steam client can supply
    /// <paramref name="launchOptions"/> instead and apply the result itself.
    /// </summary>
    public async Task UpdateAsync(
        GameInstall game, ModRelease release, string packagePath, CancellationToken ct = default,
        IDependencyHost? dependencyHost = null, ISteamLaunchOptions? launchOptions = null)
    {
        EnsureGame(game, release);
        LinuxDependencySupport.EnsureSupported(game.Game);
        var steamLaunchOptions = launchOptions ?? steamConfig;
        steamLaunchOptions.EnsureWritable();
        using var gameLock = LockGame(game, release.PluginId);
        var state = await LoadStateAsync(game, release.PluginId);
        if (await receipts.LoadAsync(game.Game.GameId, release.PluginId) is null)
            throw new InvalidOperationException("The Proton setup record exists but its mod receipt is missing.");
        var current = await steamLaunchOptions.ReadLaunchOptionsAsync(state.SteamAppId, ct);

        using var package = await packageInspector.PrepareAsync(packagePath, release, ct);
        var launch = package.Manifest.ProtonLaunch!;
        EnsureMatchesGame(launch, state.SteamAppId, game,
            "The update targets a different Steam game or executable.");
        if (launch.UseInstalledWineDllProxy) VerifyPreinstalledProxy(game, launch);
        var steamProgram = SteamStartedProgram(game, launch);
        // The new release may start differently. Keep the user's own options and replace only
        // the manager's text, which also restores it if the user removed it.
        var userOptions = state.Plan.UserOptions(current);
        SteamLaunchOptionsPlan.RequireCommandMarker(userOptions);
        var nextReloadedFiles = launch.ReloadedRoot is null
            ? []
            : ProtonReloadedConfig.Plan(game, launch);
        if (nextReloadedFiles.Count > 0 &&
            (nextReloadedFiles.Count != state.ReloadedFiles.Count ||
             nextReloadedFiles.Where((file, index) =>
                 file.Path != state.ReloadedFiles[index].Path ||
                 file.InstalledBase64 != state.ReloadedFiles[index].InstalledBase64).Any()))
            throw new InvalidOperationException("This update changes Reloaded II prefix setup. Uninstall and install it fresh.");

        if (launch.WindowsDesktopRuntimeVersion is not null)
        {
            var compatPath = Path.GetDirectoryName(game.ProtonPrefixPath!)!;
            await EnsureDesktopRuntimeAsync(game, launch, new ProtonContext(Proton, game.SteamRootPath!,
                compatPath, state.SteamAppId), ct);
        }
        if (package.RequiredVisualCppRuntimes != VisualCppArchitecture.None)
        {
            var compatPath = Path.GetDirectoryName(game.ProtonPrefixPath!)!;
            await visualCppRuntime.EnsureAsync(new ProtonContext(Proton, game.SteamRootPath!,
                compatPath, state.SteamAppId), package.RequiredVisualCppRuntimes, ct);
        }
        var reloadedFiles = state.ReloadedFiles;
        var releasesReloadedFiles = nextReloadedFiles.Count == 0 && reloadedFiles.Count > 0;
        if (releasesReloadedFiles)
        {
            // The release's own launcher now owns its loader configuration, as on Windows. Restore
            // the manager's files first so the update's copy of them is an ordinary package file.
            var recovered = ProtonReloadedConfig.Restore(game, reloadedFiles, RecoveryDirectory(game, release.PluginId));
            foreach (var copy in recovered)
                logger.Information("Saved a changed launcher config before restoring it: {Path}", copy);
        }
        try
        {
            await installer.UpdateAsync(game, release, package.Path,
                dependencyHost: dependencyHost, ct: ct);
        }
        catch
        {
            if (releasesReloadedFiles) ProtonReloadedConfig.Apply(game, reloadedFiles);
            throw;
        }
        if (releasesReloadedFiles) reloadedFiles = [];
        VerifyProxiesPresent(game, launch);
        var nextPlan = SteamLaunchOptionsPlan.Create(userOptions, wrapperPath, steamProgram,
            game.InstallPath, launch) with
        {
            AppWasPresent = state.Plan.AppWasPresent || userOptions is not null
        };
        // Save first: if Steam's write fails, uninstall still recognizes the older manager text.
        await SaveStateAsync(SetupPath(game.Game.GameId, release.PluginId),
            state with { Version = release.Version, Plan = nextPlan, ReloadedFiles = reloadedFiles });
        if (nextPlan.Installed != current)
            await steamLaunchOptions.ReplaceAsync(state.SteamAppId, current, nextPlan.Installed, ct);
        logger.Information("Proton mod updated to {Version} for {PluginId}/{GameId}",
            release.Version, release.PluginId, game.Game.GameId);
    }

    public async Task CompleteInterruptedInstallAsync(
        GameInstall game, string pluginId, CancellationToken ct = default)
    {
        steamConfig.EnsureSteamClosed();
        using var gameLock = LockGame(game, pluginId);
        var state = await LoadStateAsync(game, pluginId);
        if (await receipts.LoadAsync(game.Game.GameId, pluginId) is null)
            throw new InvalidOperationException("Proton setup record exists but the mod's install receipt is missing.");
        ProtonReloadedConfig.Apply(game, state.ReloadedFiles);
        var current = await steamConfig.ReadLaunchOptionsAsync(state.SteamAppId, ct);
        if (current == state.Plan.Installed) return;
        if (!IsPrevious(current, state.Plan))
            throw new InvalidOperationException("Steam launch options changed during the interrupted setup. Review them before continuing.");
        await steamConfig.InstallAsync(state.SteamAppId, state.Plan, ct);
    }

    /// <summary>
    /// Removes the mod even when Steam's launch option or a launcher-owned config changed after
    /// install. Only the manager's own launch text is removed; changed config files are kept
    /// in a recovery folder before the pre-install state is restored. As with
    /// <see cref="UpdateAsync"/>, a running Steam client can supply
    /// <paramref name="steamLaunchOptions"/> and apply the result itself.
    /// </summary>
    public async Task<ProtonUninstallResult> UninstallAsync(GameInstall game, string pluginId,
        CancellationToken ct = default, ISteamLaunchOptions? steamLaunchOptions = null)
    {
        var steam = steamLaunchOptions ?? steamConfig;
        steam.EnsureWritable();
        using var gameLock = LockGame(game, pluginId);
        var state = await LoadStateAsync(game, pluginId);
        var current = await steam.ReadLaunchOptionsAsync(state.SteamAppId, ct);
        LaunchOptionsOutcome launchOptions;
        if (current == state.Plan.Installed)
        {
            await steam.RestoreAsync(state.SteamAppId, state.Plan, ct);
            launchOptions = LaunchOptionsOutcome.Restored;
        }
        else if (IsPrevious(current, state.Plan))
        {
            launchOptions = LaunchOptionsOutcome.Restored;
        }
        else if (current is not null && state.Plan.WithoutManagerText(current) is { } removal)
        {
            await steam.RestoreAsync(state.SteamAppId, removal, ct);
            launchOptions = LaunchOptionsOutcome.ManagerTextRemoved;
            logger.Information("Removed only the manager's launch text from edited Steam options for {AppId}",
                state.SteamAppId);
        }
        else if (current is not null && SteamLaunchOptionsPlan.ContainsManagerText(current))
        {
            launchOptions = LaunchOptionsOutcome.ManualFixNeeded;
            logger.Warning("Steam launch options for {AppId} name the manager's wrapper in an unexpected form; left unchanged",
                state.SteamAppId);
        }
        else
        {
            launchOptions = LaunchOptionsOutcome.LeftUnchanged;
            logger.Warning("Steam launch options for {AppId} no longer contain the manager's text; left unchanged",
                state.SteamAppId);
        }

        var recovered = ProtonReloadedConfig.Restore(game, state.ReloadedFiles,
            RecoveryDirectory(game, pluginId));
        foreach (var copy in recovered)
            logger.Information("Saved a changed launcher config before restoring it: {Path}", copy);
        if (await receipts.LoadAsync(game.Game.GameId, pluginId) is not null)
            await installer.UninstallAsync(game, pluginId, ct: ct);
        File.Delete(SetupPath(game.Game.GameId, pluginId));
        return new ProtonUninstallResult(launchOptions, recovered);
    }

    /// <summary>
    /// Installs the package's Windows Desktop Runtime for the game's architecture. The runtime
    /// loads into the game process (a Reloaded II loader, for example), so a 32-bit game needs
    /// the x86 runtime. A game executable that is not a readable Windows program keeps the
    /// earlier x64 behavior. Only the legacy x64 9.0.20 runtime has a built-in installer digest.
    /// </summary>
    private async Task EnsureDesktopRuntimeAsync(GameInstall game, ProtonLaunchConfig launch,
        ProtonContext context, CancellationToken ct)
    {
        var gameExe = PathSafety.CombineContained(game.InstallPath, game.Game.ExeName!.Replace('\\', '/'));
        var architecture = PeImage.Read(gameExe)?.Machine ?? Machine.Amd64;
        var sha512 = launch.WindowsDesktopRuntimeSha512 ?? (architecture == Machine.Amd64
            ? ProtonWindowsDesktopRuntime.InstallerSha512
            : throw new InvalidDataException(
                "This package needs the x86 Windows Desktop Runtime but does not name its official installer SHA-512."));
        await runtime.EnsureAsync(context, launch.WindowsDesktopRuntimeVersion!, sha512, architecture, ct);
    }

    /// <summary>
    /// The package must be for this Steam game. A package that names no game program uses the one
    /// detected for the game, as a Windows release does; its launcher must not be that program.
    /// </summary>
    private static void EnsureMatchesGame(ProtonLaunchConfig launch, string? steamAppId, GameInstall game,
        string mismatch)
    {
        var gameExecutable = game.Game.ExeName!.Replace('\\', '/');
        if (launch.SteamAppId != steamAppId ||
            launch.GameExecutable is { } packaged && packaged != gameExecutable)
            throw new InvalidDataException(mismatch);
        if (launch.LauncherPath is { } launcher && launcher.Equals(gameExecutable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"The package's launcher {launcher} is the game's own program. A mod must not replace the game's program.");
    }

    private static void EnsureGame(GameInstall game, ModRelease release)
    {
        if (!OperatingSystem.IsLinux() || ReleaseTarget.Normalize(release.TargetPlatform) != ReleaseTarget.Proton ||
            game.Game.GameId != release.GameId || game.PluginId != release.PluginId ||
            string.IsNullOrWhiteSpace(game.Game.EffectiveSteamAppId) || !game.Game.EffectiveSteamAppId.All(char.IsAsciiDigit) ||
            string.IsNullOrWhiteSpace(game.Game.ExeName) ||
            string.IsNullOrWhiteSpace(game.SteamRootPath) || !Directory.Exists(game.SteamRootPath) ||
            string.IsNullOrWhiteSpace(game.ProtonPrefixPath) || !Directory.Exists(game.ProtonPrefixPath))
            throw new InvalidOperationException("Proton setup needs a detected Steam game, its prefix, and a matching Proton release.");
    }

    /// <summary>
    /// The program the launch wrapper looks for in Steam's command. It is normally the game
    /// executable, but Steam can start a publisher launcher that then starts the game. When no
    /// launch entry in Steam's app cache names the game executable, and one Windows program in
    /// the game folder is the default, that program is the one.
    /// Only "direct" setups use it: they leave Steam's command as it is, and the game inherits
    /// their environment from the launcher. A replacing launcher is given the path of the program
    /// it replaces and expects the game itself, so it keeps the game executable.
    /// </summary>
    private string SteamStartedProgram(GameInstall game, ProtonLaunchConfig launch)
    {
        var catalogExe = game.Game.ExeName!.Replace('\\', '/');
        var gameExe = PathSafety.CombineContained(game.InstallPath, catalogExe);
        if (launch.LaunchMode != "direct" || game.SteamRootPath is null) return gameExe;
        var started = SteamAppInfo.LaunchExecutable(
            game.SteamRootPath, game.Game.EffectiveSteamAppId!, unlessListed: catalogExe);
        if (started is null || started.Split('/').Any(part => part is "" or "." or "..")) return gameExe;
        var path = PathSafety.CombineContained(game.InstallPath, started);
        if (PeImage.Read(path) is null) return gameExe;
        logger.Information("Steam starts {Program} for {GameId}, not {GameExecutable}; the launch setup follows Steam",
            started, game.Game.GameId, game.Game.ExeName);
        return path;
    }

    /// <summary>Checks a loader that was beside the game before the mod; the mod never owns it.</summary>
    private static void VerifyPreinstalledProxy(GameInstall game, ProtonLaunchConfig launch)
    {
        if (launch.WineDllProxyFromDependency)
            throw new InvalidDataException("A Wine proxy cannot be both preinstalled and dependency-owned.");
        if (launch.LaunchMode != "direct" || launch.WineDllOverrides.Count != 1 ||
            game.Game.ExeName is null)
            throw new InvalidDataException("An installed Wine proxy needs one direct loader override.");
        var finding = ProtonLoaderDetector.Detect(game.InstallPath, game.Game.ExeName);
        if (finding is null || !WineDllProxy.SameOverride(finding.DllOverride, launch.WineDllOverrides[0]))
            throw new InvalidOperationException(
                "The existing supported loader proxy is missing or no longer matches the game executable.");
        var requestedProxy = WineDllProxy.PathFor(launch, launch.WineDllOverrides[0]);
        if (!requestedProxy.Equals(finding.ProxyPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The installed Wine proxy path differs from the recognized loader.");
    }

    /// <summary>Each native-first DLL must exist after install with the game's architecture.</summary>
    private static void VerifyProxiesPresent(GameInstall game, ProtonLaunchConfig launch)
    {
        var gameExe = PathSafety.CombineContained(game.InstallPath, game.Game.ExeName!.Replace('\\', '/'));
        var machine = PeImage.Read(gameExe)?.Machine;
        foreach (var rule in launch.WineDllOverrides)
        {
            if (!rule.Split('=', 2)[1].StartsWith('n')) continue;
            var relative = WineDllProxy.PathFor(launch, rule);
            var proxy = PathSafety.CombineContained(game.InstallPath, relative);
            PathSafety.EnsureNoReparseTraversal(game.InstallPath, proxy, "loader DLL");
            if (machine is null || PeImage.Read(proxy)?.Machine != machine)
                throw new InvalidOperationException(
                    $"The loader DLL '{relative}' is missing or does not match the game's architecture.");
        }
    }

    /// <summary>
    /// Recovery copies live beside the setup records, never among them: every JSON file under the
    /// setup folder is read as an ownership record.
    /// </summary>
    private string RecoveryDirectory(GameInstall game, string pluginId)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(setupRoot));
        return PathSafety.CombineContained(root + "-recovery", pluginId,
            game.Game.GameId + "-" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'"));
    }

    private static bool IsPrevious(string? current, SteamLaunchOptionsPlan plan) =>
        plan.WasPresent ? current == plan.Previous : current is null;

    private string SetupPath(string gameId, string pluginId) =>
        PathSafety.CombineContained(setupRoot, pluginId, gameId + ".json");

    private FileStream LockGame(GameInstall game, string pluginId)
    {
        Directory.CreateDirectory(setupRoot);
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(setupRoot,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var lockPath = PathSafety.CombineContained(setupRoot, pluginId + "-" + game.Game.GameId + ".lock");
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException("Another Proton setup for this game is already running.", ex);
        }
    }

    private static async Task SaveStateAsync(string path, ProtonSteamSetupState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var payload = JsonSerializer.Serialize(state, JsonOptions);
        await AtomicJson.WriteWrappedAsync(path, payload);
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private async Task<ProtonSteamSetupState> LoadStateAsync(GameInstall game, string pluginId)
    {
        var path = SetupPath(game.Game.GameId, pluginId);
        if (!File.Exists(path))
            throw new InvalidOperationException("No Proton setup record exists for this mod.");
        var wrapped = AtomicJson.TryReadWrapped(await File.ReadAllTextAsync(path));
        if (wrapped is not { HashValid: true })
            throw new InvalidDataException("Proton setup record is damaged. It was left untouched for recovery.");
        var state = JsonSerializer.Deserialize<ProtonSteamSetupState>(wrapped.Payload, JsonOptions)
            ?? throw new InvalidDataException("Proton setup record has no data.");
        if (state.GameId != game.Game.GameId || state.PluginId != pluginId ||
            state.SteamAppId != game.Game.EffectiveSteamAppId || state.InstallPath != game.InstallPath ||
            state.ProtonPrefixPath != game.ProtonPrefixPath)
            throw new InvalidDataException("Proton setup record belongs to a different game installation.");
        return state;
    }
}

public enum LaunchOptionsOutcome
{
    Restored,
    ManagerTextRemoved,
    LeftUnchanged,
    /// <summary>The option still names the wrapper, but not in a form the manager can remove.</summary>
    ManualFixNeeded
}

public sealed record ProtonUninstallResult(
    LaunchOptionsOutcome LaunchOptions, IReadOnlyList<string> RecoveredFiles);

public sealed record ProtonSteamSetupState(
    string GameId, string PluginId, string Version, string InstallPath,
    string SteamAppId, string ProtonPrefixPath, SteamLaunchOptionsPlan Plan,
    List<OwnedProtonConfigFile> ReloadedFiles);
