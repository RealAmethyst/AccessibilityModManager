using System.Text.Encodings.Web;
using System.Text.Json;
using AccessibilityModManager.Core.Interfaces;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Patreon;
using AccessibilityModManager.Infrastructure.Services;
using Serilog;

namespace AccessibilityModManager.LinuxApp;

/// <summary>
/// Manager commands for callers without the window, such as a Steam plugin. Each command writes
/// JSON lines to standard output: optional progress lines, then exactly one result line.
/// Anything that needs a choice the caller cannot supply is refused with a reason.
/// </summary>
internal static class HeadlessCommand
{
    public const string Flag = "--headless";
    /// <summary>Raised when an output field changes meaning or disappears. New fields do not raise it.</summary>
    public const int ProtocolVersion = 1;

    private const int Succeeded = 0, Failed = 1, UsageError = 2;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // Read by a program, never embedded in HTML, so names and messages stay legible in logs.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<int> RunAsync(IReadOnlyList<string> args, TextWriter stdout)
    {
        var output = new Output(stdout);
        Options options;
        try { options = Options.Parse(args); }
        catch (ArgumentException ex)
        {
            output.Result(new { type = "result", ok = false, protocol = ProtocolVersion, error = ex.Message });
            return UsageError;
        }

        ILogger? logger = null;
        using var httpClient = new HttpClient();
        try
        {
            logger = ManagerLog.Create("linux-headless-");
            switch (options.Command)
            {
                case "sync-launch-options": return await SyncLaunchOptionsAsync(options, output);
                case "list-sources": return await ListSourcesAsync(httpClient, logger, output);
                case "preview-source": return await PreviewSourceAsync(options, httpClient, logger, output);
                case "add-source": return await AddSourceAsync(options, httpClient, logger, output);
                case "remove-source": return await RemoveSourceAsync(options, httpClient, logger, output);
                case "set-channel": return await SetChannelAsync(options, logger, output);
            }
            var patreonStore = new SecretServicePatreonAccountStore();
            var patreon = new PatreonService(
                new PatreonClient(httpClient, PatreonAppRegistry.Manager, logger),
                patreonStore, new PatreonEntitlementCache(), httpClient, logger);
            var patreonAvailable = true;
            try { await patreon.LoadAsync(); }
            catch (Exception ex)
            {
                patreonAvailable = false;
                logger.Warning(ex, "Couldn't load the Linux Patreon session for a headless command");
            }

            return options.Command switch
            {
                "list-mods" => await ListModsAsync(httpClient, logger, patreon, patreonAvailable, output),
                "install" or "update" =>
                    await ApplyAsync(options, install: options.Command == "install", httpClient, logger, patreon, output),
                "uninstall" => await UninstallAsync(options, httpClient, logger, patreon, output),
                _ => await PatreonAsync(options.Command, patreon, patreonStore, patreonAvailable, output)
            };
        }
        catch (Exception ex)
        {
            logger?.Error(ex, "Headless command {Command} failed", options.Command);
            output.Result(new { type = "result", ok = false, protocol = ProtocolVersion, error = ex.Message });
            return Failed;
        }
        finally { (logger as IDisposable)?.Dispose(); }
    }

    /// <summary>
    /// Installed mods with the newest update in the default channel, then every other mod in the
    /// catalog with its newest release there and, when it cannot be installed from here, why.
    /// </summary>
    private static async Task<int> ListModsAsync(HttpClient httpClient, ILogger logger,
        PatreonService patreon, bool patreonAvailable, Output output)
    {
        var channel = (await new ConfigService(logger).LoadAsync()).DefaultChannel;
        var catalog = await new LinuxCatalogService(httpClient, logger, patreon).LoadAsync();
        var mods = catalog.Mods.Where(mod => mod.InstalledVersion is not null).Select(mod =>
        {
            var update = mod.NewestUpdate(channel);
            return new
            {
                pluginId = mod.Author.Id,
                gameId = mod.Game.GameId,
                modName = mod.ModName,
                author = mod.Author.Author,
                game = mod.Game.DisplayName,
                steamAppId = mod.Game.EffectiveSteamAppId,
                installedVersion = mod.InstalledVersion,
                installedTarget = ReleaseTarget.Normalize(mod.InstalledTarget),
                // True when the installed setup lives in Steam's launch options.
                steamLaunchOptions = mod.InstalledTarget is not (ReleaseTarget.Linux or ReleaseTarget.XivLauncher),
                uninstallUnavailableReason = mod.UninstallWithoutWindowUnavailableReason(),
                update = update is null ? null : Describe(update, mod.UpdateWithoutWindowUnavailableReason(update))
            };
        }).ToArray();
        var availableMods = catalog.Mods.Where(mod => mod.InstalledVersion is null).Select(mod =>
        {
            var release = mod.NewestRelease(channel);
            return new
            {
                pluginId = mod.Author.Id,
                gameId = mod.Game.GameId,
                modName = mod.ModName,
                author = mod.Author.Author,
                game = mod.Game.DisplayName,
                steamAppId = mod.Game.EffectiveSteamAppId,
                description = mod.Game.Description,
                release = release is null ? null : Describe(release, mod.InstallWithoutWindowUnavailableReason(release)),
                // Set when there is nothing in the default channel to install.
                unavailableReason = release is null ? $"No release in the {channel} channel." : null
            };
        }).ToArray();
        output.Result(new
        {
            type = "result", ok = true, protocol = ProtocolVersion, channel, fromCache = catalog.FromCache,
            unavailableCatalogs = catalog.Unavailable,
            // Patreon releases are left out when the desktop keyring cannot be reached.
            patreonSessionAvailable = patreonAvailable, mods, availableMods
        });
        return Succeeded;
    }

    private static object Describe(ModRelease release, string? unavailableReason) => new
    {
        version = release.Version,
        target = ReleaseTarget.Normalize(release.TargetPlatform),
        targetName = ReleaseTarget.DisplayName(release.TargetPlatform),
        // True when Steam's launch options for the game change, so a caller inside Steam must supply them.
        steamLaunchOptions = ReleaseTarget.ForRuntime(release.TargetPlatform) is not (ReleaseTarget.Linux or ReleaseTarget.XivLauncher),
        notes = release.Notes,
        changelogUrl = release.ChangelogUrl,
        unavailableReason
    };

    /// <summary>
    /// Gives the caller the launch options of the installed setup again, for an install or update
    /// whose new launch text never reached Steam. Reads only the mod's setup record, so it works
    /// without the catalog, the network or the game library. A missing record means there is
    /// nothing to apply. A <c>refused</c> result is final; any other failure may be retried.
    /// </summary>
    private static Task<int> SyncLaunchOptionsAsync(Options options, Output output)
    {
        var setup = ProtonSteamSetupLookup.Load(ProtonSteamSetupLookup.DefaultRoot, options.PluginId!, options.GameId!);
        string? launchOptions = null;
        // After an uninstall the record is gone once it finished; while it remains, the mod is
        // still installed and Steam's launch text still belongs to it. Launch text that another
        // mod's record names for the same game belongs to that mod, so it is left alone too.
        if (options.After == "uninstall"
                ? setup is null && !ProtonSteamSetupLookup.AnyForApp(ProtonSteamSetupLookup.DefaultRoot, options.App!)
                : setup is not null)
        {
            try
            {
                launchOptions = options.After == "uninstall"
                    ? SteamLaunchOptionsPlan.AfterUninstall(options.LaunchOptions)
                    : setup!.Plan.ResyncFrom(options.LaunchOptions, options.After == "install");
            }
            catch (InvalidOperationException ex)
            {
                output.Result(new { type = "result", ok = false, protocol = ProtocolVersion, refused = true, error = ex.Message });
                return Task.FromResult(Failed);
            }
        }
        output.Result(new
        {
            type = "result", ok = true, protocol = ProtocolVersion, version = setup?.Version,
            steamAppId = setup?.SteamAppId ?? options.App, launchOptions
        });
        return Task.FromResult(Succeeded);
    }

    private static LinuxModEntry Find(LinuxCatalog catalog, Options options) =>
        catalog.Mods.FirstOrDefault(item => item.Author.Id == options.PluginId && item.Game.GameId == options.GameId)
        ?? throw new InvalidOperationException("This mod is not in the catalog. Refresh and try again.");

    private static LinuxModEntry FindInstalled(LinuxCatalog catalog, Options options)
    {
        var mod = Find(catalog, options);
        return mod.InstalledVersion is null
            ? throw new InvalidOperationException($"{mod.ModName} is not installed for {mod.Game.DisplayName}.")
            : mod;
    }

    private static LinuxModEntry FindNotInstalled(LinuxCatalog catalog, Options options)
    {
        var mod = Find(catalog, options);
        return mod.InstalledVersion is not null
            ? throw new InvalidOperationException($"{mod.ModName} is already installed for {mod.Game.DisplayName}.")
            : mod;
    }

    /// <summary>Installs a mod, or updates an installed one, to the named version.</summary>
    private static async Task<int> ApplyAsync(Options options, bool install, HttpClient httpClient, ILogger logger,
        PatreonService patreon, Output output)
    {
        var action = install ? "Install" : "Update";
        if (options.LaunchOptions is not null && !SteamShutdownService.IsSteamRunning())
            throw new InvalidOperationException(
                $"Steam is not running, so it cannot apply launch options. {action} without --launch-options.");
        var channel = (await new ConfigService(logger).LoadAsync()).DefaultChannel;
        var catalog = await new LinuxCatalogService(httpClient, logger, patreon).LoadAsync();
        var mod = install ? FindNotInstalled(catalog, options) : FindInstalled(catalog, options);
        var release = mod.Releases
            .Where(item => VersionComparer.Instance.Compare(item.Version, options.Version) == 0)
            .OrderBy(item => install || mod.CanUpdateTo(item) ? 0 : 1)
            .ThenBy(item => item.Channel == mod.EffectiveChannel(channel) ? 0 : 1)
            .ThenBy(item => ReleaseTarget.ForRuntime(item.TargetPlatform) == ReleaseTarget.Proton ? 0 : 1)
            .FirstOrDefault()
            ?? throw new InvalidOperationException($"Version {options.Version} is no longer in the catalog. Refresh and try again.");
        if (!install && VersionComparer.Instance.Compare(release.Version, mod.InstalledVersion) <= 0)
            throw new InvalidOperationException($"Version {release.Version} is not newer than the installed version {mod.InstalledVersion}.");
        if ((install ? mod.InstallWithoutWindowUnavailableReason(release) : mod.UpdateWithoutWindowUnavailableReason(release))
            is { } reason)
            throw new InvalidOperationException(reason);

        var (account, proton, launchOptions) = ReleaseTarget.ForRuntime(release.TargetPlatform) != ReleaseTarget.Linux
            ? ChooseSteamSetup(options, mod) : (null, null, null);

        var dependencies = new DependencyHost(options.AcceptDependencies, output, logger);
        try
        {
            await new LinuxModInstaller(httpClient, logger).InstallAsync(mod, release, account, proton,
                update: !install, dependencies, patreon, progress: new DownloadProgress(output),
                launchOptions: launchOptions);
        }
        catch (OperationCanceledException) when (dependencies.Declined is not null)
        {
            output.Result(new
            {
                type = "result", ok = false, protocol = ProtocolVersion,
                error = $"The {action.ToLowerInvariant()} needs these dependencies installed first. Confirm, then try again.",
                dependencyConfirmation = dependencies.Declined.Items.Select(item => new
                {
                    id = item.Dependency.Id, kind = item.KindLabel, downloadUrl = item.DownloadUrl
                }).ToArray()
            });
            return Failed;
        }
        catch (OperationCanceledException) when (dependencies.Manual is not null)
        {
            output.Result(new
            {
                type = "result", ok = false, protocol = ProtocolVersion,
                error = $"Install {dependencies.Manual.DependencyId} yourself, then try again. " +
                        $"Download page: {dependencies.Manual.DownloadUrl}",
                manualDependency = new
                {
                    id = dependencies.Manual.DependencyId, downloadUrl = dependencies.Manual.DownloadUrl
                }
            });
            return Failed;
        }
        logger.Information("Headless {Action} installed {PluginId}/{GameId} {Version}; Steam launch options {Change}",
            action.ToLowerInvariant(), mod.Author.Id, mod.Game.GameId, release.Version,
            launchOptions?.Requested is null ? "unchanged" : "to be applied by the caller");
        output.Result(new
        {
            type = "result", ok = true, protocol = ProtocolVersion, version = release.Version,
            // Null when Steam's launch options already match. Otherwise the caller must give Steam this value.
            launchOptions = launchOptions?.Requested
        });
        return Succeeded;
    }

    /// <summary>
    /// The Steam account, Proton and live launch options for a change to a Steam game's setup.
    /// An uninstall runs no Proton, so it chooses none.
    /// </summary>
    private static (SteamAccountConfig, string?, SteamClientLaunchOptions?) ChooseSteamSetup(Options options,
        LinuxModEntry mod, bool needsProton = true)
    {
        var account = Choose(LinuxModInstaller.FindAccounts(mod.Install!), options.SteamAccount,
            item => item.AccountId, "No Steam account settings file was found.",
            "Steam account", "Several Steam accounts have settings here");
        // Without a choice, use the Proton that last ran this game's prefix, so the manager never
        // runs the prefix under another version.
        var proton = !needsProton ? null : Choose(LinuxModInstaller.FindProtonVersions(mod.Install!),
            options.Proton ?? LastProtonIfInstalled(mod),
            item => item, "No Proton executable was found. Install Proton in Steam first.",
            "Proton version", "Several Proton versions are installed. Choose the one Steam uses for this game");
        var launchOptions = options.LaunchOptions is null ? null
            : new SteamClientLaunchOptions(mod.Game.EffectiveSteamAppId!, options.LaunchOptions);
        return (account, proton, launchOptions);
    }

    /// <summary>Uninstalls a mod. Installed files and Steam's launch text are restored as in the window.</summary>
    private static async Task<int> UninstallAsync(Options options, HttpClient httpClient, ILogger logger,
        PatreonService patreon, Output output)
    {
        if (options.LaunchOptions is not null && !SteamShutdownService.IsSteamRunning())
            throw new InvalidOperationException(
                "Steam is not running, so it cannot apply launch options. Uninstall without --launch-options.");
        var catalog = await new LinuxCatalogService(httpClient, logger, patreon).LoadAsync();
        var mod = FindInstalled(catalog, options);
        if (mod.UninstallWithoutWindowUnavailableReason() is { } reason) throw new InvalidOperationException(reason);
        var (account, proton, launchOptions) = mod.InstalledTarget != ReleaseTarget.Linux
            ? ChooseSteamSetup(options, mod, needsProton: false) : (null, null, null);
        var result = await new LinuxModInstaller(httpClient, logger).UninstallAsync(mod, account, proton,
            launchOptions: launchOptions);
        logger.Information("Headless uninstall removed {PluginId}/{GameId}; launch options {Outcome}",
            mod.Author.Id, mod.Game.GameId, result?.LaunchOptions.ToString() ?? "not used");
        output.Result(new
        {
            type = "result", ok = true, protocol = ProtocolVersion,
            // restored, managerTextRemoved, leftUnchanged or manualFixNeeded; null for a native Linux mod.
            launchOptionsOutcome = result is null ? null : JsonNamingPolicy.CamelCase.ConvertName(result.LaunchOptions.ToString()),
            // Null when Steam's launch options already match. Otherwise the caller must give Steam this value.
            launchOptions = launchOptions?.Requested,
            recoveredFiles = result?.RecoveredFiles.Count ?? 0
        });
        return Succeeded;
    }

    /// <summary>
    /// The public source directory merged with the user's own sources, as the manager's Sources
    /// list shows them. A directory that cannot be reached still lists the saved sources.
    /// </summary>
    private static async Task<int> ListSourcesAsync(HttpClient httpClient, ILogger logger, Output output)
    {
        var config = await new ConfigService(logger).LoadAsync();
        IReadOnlyList<PluginDirectoryEntry> listings = [];
        string? directoryError = null;
        try { listings = await new PluginDirectoryClient(httpClient).ListAsync(); }
        catch (Exception ex)
        {
            logger.Warning(ex, "Couldn't load the source directory for a headless command");
            directoryError = CatalogRefusedException.SpeakableReason(ex);
        }
        var sources = SourceListItem.Build(listings, UserPluginSourceValidation.Accept(config.UserPluginSources).Accepted)
            .Select(item => new
            {
                pluginId = item.PluginId,
                displayName = item.DisplayName,
                indexUrl = item.IndexUrl,
                added = item.IsAdded,
                // Null for a saved source no longer in the public directory.
                gitHubLogin = item.Listing?.GitHubLogin,
                gameCount = item.Listing?.Games.Count,
                host = new Uri(item.IndexUrl).Host
            }).ToArray();
        output.Result(new { type = "result", ok = true, protocol = ProtocolVersion, directoryError, sources });
        return Succeeded;
    }

    /// <summary>Checks a source and gives the notice to confirm. Nothing is saved.</summary>
    private static async Task<int> PreviewSourceAsync(Options options, HttpClient httpClient, ILogger logger, Output output)
    {
        await new PluginDirectoryClient(httpClient).RequireAvailableAsync(options.Url!);
        var preview = (await new UserSourceChanges(httpClient, logger).PrepareAsync(options.Url!)).Preview;
        output.Result(preview.CanAdd
            ? new
            {
                type = "result", ok = true, protocol = ProtocolVersion, pluginId = preview.PluginId,
                displayName = preview.DisplayName, indexUrl = preview.IndexUrl, gameCount = preview.GameCount,
                warning = UserSourceChanges.TrustWarning(preview)
            }
            : new { type = "result", ok = false, protocol = ProtocolVersion, error = "That source wasn't added. " + preview.Refusal });
        return preview.CanAdd ? Succeeded : Failed;
    }

    /// <summary>Adds a source the user confirmed, checking it again first.</summary>
    private static async Task<int> AddSourceAsync(Options options, HttpClient httpClient, ILogger logger, Output output)
    {
        await new PluginDirectoryClient(httpClient).RequireAvailableAsync(options.Url!);
        var changes = new UserSourceChanges(httpClient, logger);
        var addition = await changes.PrepareAsync(options.Url!);
        if (!addition.Preview.CanAdd)
            throw new InvalidOperationException("That source wasn't added. " + addition.Preview.Refusal);
        // The developer the user confirmed in the preview must be the one saved now.
        if (options.PluginId is { } confirmed && addition.Preview.PluginId != confirmed)
            throw new InvalidOperationException(
                "That source wasn't added because it changed since you confirmed it. Choose it again to review it.");
        if (!await changes.CommitAsync(addition))
            throw new InvalidOperationException("That source wasn't added because its developer id is now in use.");
        logger.Information("Headless command added source {PluginId}", addition.Preview.PluginId);
        output.Result(new { type = "result", ok = true, protocol = ProtocolVersion, displayName = addition.Preview.DisplayName });
        return Succeeded;
    }

    private static async Task<int> RemoveSourceAsync(Options options, HttpClient httpClient, ILogger logger, Output output)
    {
        await new UserSourceChanges(httpClient, logger).RemoveAsync(options.PluginId!);
        logger.Information("Headless command removed source {PluginId}", options.PluginId);
        output.Result(new { type = "result", ok = true, protocol = ProtocolVersion });
        return Succeeded;
    }

    private static async Task<int> SetChannelAsync(Options options, ILogger logger, Output output)
    {
        await new ConfigService(logger).UpdateAsync(config => config.DefaultChannel = options.Channel!);
        output.Result(new { type = "result", ok = true, protocol = ProtocolVersion, channel = options.Channel });
        return Succeeded;
    }

    /// <summary>
    /// Patreon sign-in state, sign-in, sign-out and refresh. Sign-in writes an <c>open-url</c>
    /// line with Patreon's authorize page for the caller to show, then waits for Patreon to
    /// redirect back to the manager on this computer.
    /// </summary>
    private static async Task<int> PatreonAsync(string command, PatreonService patreon,
        SecretServicePatreonAccountStore store, bool sessionAvailable, Output output)
    {
        if (!sessionAvailable && command != "patreon-status")
            throw new InvalidOperationException("The desktop password store could not be reached, so Patreon is unavailable here.");
        bool? confirmed = null;
        switch (command)
        {
            case "patreon-sign-in":
                if (patreon.IsSignedIn) break;
                await patreon.SignInAsync(CancellationToken.None,
                    new MessageProgress(output),
                    openAuthorizePage: url => output.OpenUrl(url));
                confirmed = await patreon.RefreshEntitlementsAsync(CancellationToken.None);
                break;
            case "patreon-sign-out":
                if (patreon.IsSignedIn) await patreon.SignOutAsync(revokeOnPatreon: true, CancellationToken.None);
                break;
            case "patreon-refresh":
                confirmed = patreon.IsSignedIn && await patreon.RefreshEntitlementsAsync(CancellationToken.None);
                break;
        }
        var account = patreon.CurrentAccount;
        output.Result(new
        {
            type = "result", ok = true, protocol = ProtocolVersion, sessionAvailable,
            signedIn = account is not null,
            name = account is null ? null : account.FullName ?? account.Email,
            // The sign-in lasts only until the user logs out, because the login keyring was locked.
            sessionOnly = account is not null && store.IsSessionOnly,
            // After sign-in or refresh: whether Patreon confirmed the account and its memberships.
            confirmed
        });
        return Succeeded;
    }

    /// <summary>
    /// The Proton that last ran the game's prefix, or null when the prefix does not say. Refuses
    /// when that Proton is not among the installed ones, rather than run the prefix under another.
    /// </summary>
    private static string? LastProtonIfInstalled(LinuxModEntry mod)
    {
        if (mod.Install?.ProtonPrefixPath is not { } prefix || ProtonPrefixInfo.LastProton(prefix) is not { } last)
            return null;
        return LinuxModInstaller.FindProtonVersions(mod.Install).Contains(last, StringComparer.Ordinal) ? last
            : throw new InvalidOperationException(
                $"{mod.Game.DisplayName} last ran with {Path.GetDirectoryName(last)}, which the manager cannot find. " +
                "Choose the Proton version in the Accessibility Mod Manager.");
    }

    private static T Choose<T>(IReadOnlyList<T> available, string? requested, Func<T, string> key,
        string noneMessage, string optionName, string severalMessage) where T : class
    {
        if (available.Count == 0) throw new InvalidOperationException(noneMessage);
        if (requested is not null)
            return available.FirstOrDefault(item => key(item) == requested) ??
                throw new InvalidOperationException($"The {optionName} {requested} was not found.");
        if (available.Count == 1) return available[0];
        throw new InvalidOperationException(severalMessage + ": " + string.Join(", ", available.Select(key)) + ".");
    }

    private sealed record Options(string Command, IReadOnlyDictionary<string, string> Values, bool AcceptDependencies)
    {
        public string? PluginId => Values.GetValueOrDefault("--plugin");
        public string? GameId => Values.GetValueOrDefault("--game");
        public string? Version => Values.GetValueOrDefault("--version");
        public string? SteamAccount => Values.GetValueOrDefault("--steam-account");
        public string? Proton => Values.GetValueOrDefault("--proton");
        public string? LaunchOptions => Values.GetValueOrDefault("--launch-options");
        public string? After => Values.GetValueOrDefault("--after");
        public string? Url => Values.GetValueOrDefault("--url");
        public string? Channel => Values.GetValueOrDefault("--channel");
        public string? App => Values.GetValueOrDefault("--app");

        private const string Usage =
            "Usage: --headless COMMAND. Commands: list-mods; install|update --plugin ID --game ID --version VERSION " +
            "[--steam-account ID] [--proton PATH] [--launch-options TEXT] [--accept-dependencies]; " +
            "uninstall --plugin ID --game ID [--steam-account ID] [--proton PATH] [--launch-options TEXT]; " +
            "sync-launch-options --plugin ID --game ID --launch-options TEXT --after install|update|uninstall [--app ID]; " +
            "list-sources; preview-source --url URL; add-source --url URL [--plugin ID]; remove-source --plugin ID; " +
            "set-channel --channel stable|beta; patreon-status; patreon-sign-in; patreon-sign-out; patreon-refresh.";

        private static readonly string[] Change = ["--plugin", "--game", "--version"];
        private static readonly string[] ChangeOptional = ["--steam-account", "--proton", "--launch-options", "--accept-dependencies"];

        private static readonly string[] Setup = ["--steam-account", "--proton", "--launch-options"];

        /// <summary>Each command's required and optional arguments.</summary>
        private static readonly Dictionary<string, (string[] Required, string[] Optional)> Commands = new()
        {
            ["list-mods"] = ([], []),
            ["install"] = (Change, ChangeOptional),
            ["update"] = (Change, ChangeOptional),
            ["uninstall"] = (["--plugin", "--game"], Setup),
            ["sync-launch-options"] = (["--plugin", "--game", "--launch-options", "--after"], ["--app"]),
            ["list-sources"] = ([], []),
            ["preview-source"] = (["--url"], []),
            ["add-source"] = (["--url"], ["--plugin"]),
            ["remove-source"] = (["--plugin"], []),
            ["set-channel"] = (["--channel"], []),
            ["patreon-status"] = ([], []),
            ["patreon-sign-in"] = ([], []),
            ["patreon-sign-out"] = ([], []),
            ["patreon-refresh"] = ([], []),
        };

        public static Options Parse(IReadOnlyList<string> args)
        {
            if (args.Count == 0 || !Commands.TryGetValue(args[0], out var shape)) throw new ArgumentException(Usage);
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var acceptDependencies = false;
            for (var i = 1; i < args.Count; i++)
            {
                if (args[i] == "--accept-dependencies" && shape.Optional.Contains(args[i]) && !acceptDependencies)
                {
                    acceptDependencies = true;
                    continue;
                }
                if (!(shape.Required.Contains(args[i]) || shape.Optional.Contains(args[i])) ||
                    i + 1 >= args.Count || !values.TryAdd(args[i], args[i + 1]))
                    throw new ArgumentException($"Unexpected argument {args[i]}. " + Usage);
                i++;
            }
            var options = new Options(args[0], values, acceptDependencies);
            var valid = shape.Required.All(values.ContainsKey) &&
                        options.After is null or "install" or "update" or "uninstall" &&
                        options.Channel is null or "stable" or "beta" &&
                        // After an uninstall the setup record is gone, so the caller names the game.
                        (options.After != "uninstall" || options.App is { Length: > 0 } app && app.All(char.IsAsciiDigit));
            return valid ? options : throw new ArgumentException(Usage);
        }
    }

    /// <summary>Writes whole JSON lines; progress may arrive from other threads.</summary>
    private sealed class Output(TextWriter writer)
    {
        private readonly Lock gate = new();

        public void Progress(string text, double? percent = null) =>
            Write(new { type = "progress", text, percent });

        /// <summary>A page the caller should show the user, such as Patreon's sign-in page.</summary>
        public void OpenUrl(string url) => Write(new { type = "open-url", url });

        /// <summary>The final line. Every result object starts with <c>type = "result"</c>.</summary>
        public void Result(object result) => Write(result);

        private void Write(object value)
        {
            var line = JsonSerializer.Serialize(value, JsonOptions);
            lock (gate)
            {
                writer.WriteLine(line);
                writer.Flush();
            }
        }
    }

    /// <summary>Reports each message synchronously, so none can follow the result line.</summary>
    private sealed class MessageProgress(Output output) : IProgress<string>
    {
        public void Report(string value) => output.Progress(value);
    }

    /// <summary>Reports progress synchronously, in order, at most once per ten percent of a download.</summary>
    private sealed class DownloadProgress(Output output) : IProgress<ProgressInfo>
    {
        private int lastBucket = -1;

        public void Report(ProgressInfo value)
        {
            if (value.StatusText.StartsWith("Preparing the verified", StringComparison.Ordinal))
            {
                output.Progress(value.StatusText, value.Percentage);
                return;
            }
            var bucket = (int)(value.Percentage / 10);
            if (bucket == lastBucket) return;
            var restarted = bucket < lastBucket;
            lastBucket = bucket;
            output.Progress(restarted ? value.StatusText : $"Downloading package, {Math.Min(bucket * 10, 100)} percent.", Math.Min(bucket * 10, 100));
        }
    }

    /// <summary>
    /// Confirms automatic dependency downloads only when the caller already has the user's consent,
    /// and never waits for a manual install: the caller shows the details and runs the update again.
    /// </summary>
    private sealed class DependencyHost(bool accept, Output output, ILogger logger) : IDependencyHost
    {
        public DependencyInstallPrompt? Declined { get; private set; }
        public DependencyManualPrompt? Manual { get; private set; }

        public Task<bool> ConfirmDependencyInstallAsync(DependencyInstallPrompt prompt, CancellationToken ct)
        {
            if (!accept) Declined = prompt;
            return Task.FromResult(accept);
        }

        public Task<bool> AwaitManualDependencyAsync(DependencyManualPrompt prompt, CancellationToken ct)
        {
            Manual = prompt;
            return Task.FromResult(false);
        }

        public void OnDependencyStarting(string dependencyId, string kind, string displayName) =>
            output.Progress($"Installing {displayName} ({kind}).");

        public void OnDependencyOutputLine(string line) => logger.Information("Dependency installer: {Line}", line);

        public void OnDependencyFinished(string dependencyId, bool succeeded) =>
            output.Progress(succeeded
                ? $"Installed dependency {dependencyId}."
                : $"Dependency {dependencyId} could not be installed.");
    }
}
