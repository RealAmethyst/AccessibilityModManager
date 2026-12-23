using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Detection;
using AccessibilityModManager.Infrastructure.Installer;
using AccessibilityModManager.Infrastructure.Security;
using AccessibilityModManager.Infrastructure.Services;
using Serilog;

namespace AccessibilityModManager.PortableTests;

/// <summary>
/// A Proton package may leave the game program out; the manager then uses the program it
/// detected for the Steam game, as it does for a Windows release.
/// </summary>
public sealed class ProtonDetectedGameExecutableTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "amm-detected-exe-" + Guid.NewGuid().ToString("N"));
    private readonly ILogger logger = new LoggerConfiguration().CreateLogger();
    private const string Config =
        "\"UserLocalConfigStore\"\n{\n\"Software\" { \"Valve\" { \"Steam\" { \"apps\"\n{\n\"123\"\n{\n\"LaunchOptions\" \"PROTON_LOG=1 %command%\"\n}\n}\n} } }\n}\n";

    [Fact]
    public async Task APackageWithoutTheGameProgramUsesTheDetectedOne()
    {
        if (!OperatingSystem.IsLinux()) return;
        var setup = Create(gameExecutable: null, launcherPath: "Mod/Launcher.exe");

        await setup.Coordinator.InstallAsync(setup.Game, setup.Release, setup.PackagePath);

        var options = SteamLocalConfigEditor.Read(File.ReadAllText(setup.ConfigPath), "123")!;
        Assert.Contains("--amm-v1 replaceExecutable '" + Path.Combine(setup.Game.InstallPath, "Game.exe") + "' '" +
            Path.Combine(setup.Game.InstallPath, "Mod", "Launcher.exe") + "'", options);

        await setup.Coordinator.UninstallAsync(setup.Game, "amethyst");
        Assert.Equal(Config, File.ReadAllText(setup.ConfigPath));
        Assert.False(File.Exists(Path.Combine(setup.Game.InstallPath, "Mod", "Launcher.exe")));
    }

    [Fact]
    public async Task ALauncherAtTheDetectedGameProgramIsRefused()
    {
        if (!OperatingSystem.IsLinux()) return;
        // Letter case differs, as Windows paths ignore it.
        var setup = Create(gameExecutable: null, launcherPath: "game.EXE");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            setup.Coordinator.InstallAsync(setup.Game, setup.Release, setup.PackagePath));

        Assert.Contains("game's own program", error.Message);
        Assert.Equal(Config, File.ReadAllText(setup.ConfigPath));
        Assert.Equal("game", File.ReadAllText(Path.Combine(setup.Game.InstallPath, "Game.exe")));
    }

    [Fact]
    public async Task APackageNamingAnotherGameProgramIsStillRefused()
    {
        if (!OperatingSystem.IsLinux()) return;
        var setup = Create(gameExecutable: "Other.exe", launcherPath: "Mod/Launcher.exe");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            setup.Coordinator.InstallAsync(setup.Game, setup.Release, setup.PackagePath));

        Assert.Contains("differs from the detected game", error.Message);
        Assert.False(File.Exists(Path.Combine(setup.Game.InstallPath, "Mod", "Launcher.exe")));
    }

    private sealed record Setup(ProtonSteamInstallCoordinator Coordinator, GameInstall Game, ModRelease Release,
        string PackagePath, string ConfigPath);

    private Setup Create(string? gameExecutable, string launcherPath)
    {
        var gamePath = Path.Combine(root, "game");
        Directory.CreateDirectory(gamePath);
        File.WriteAllText(Path.Combine(gamePath, "Game.exe"), "game");
        var steam = Path.Combine(root, "Steam");
        var prefix = Path.Combine(steam, "steamapps", "compatdata", "123", "pfx");
        Directory.CreateDirectory(prefix);
        var proton = Path.Combine(root, "proton");
        File.WriteAllText(proton, "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(proton, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var wrapper = Path.Combine(root, "steam-proton-launch");
        File.WriteAllText(wrapper, "wrapper");
        File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var configPath = Path.Combine(root, "localconfig.vdf");
        File.WriteAllText(configPath, Config);

        var executable = gameExecutable is null ? "" : $"\"gameExecutable\":\"{gameExecutable}\",";
        var packagePath = Path.Combine(root, "mod.zip");
        using (var zip = new ZipArchive(File.Create(packagePath), ZipArchiveMode.Create))
        {
            Write(zip, "manifest.json", $$"""
                {"gameId":"example","pluginId":"amethyst","modVersion":"1.0.0","targetPlatform":"proton",
                 "protonLaunch":{"steamAppId":"123","gameDisplayName":"Example Game",{{executable}}
                     "launchMode":"replaceExecutable","launcherPath":"{{launcherPath}}"},
                 "installActions":[{"type":"copyFile","source":"Launcher.exe","target":"{{launcherPath}}"}],
                 "verify":[{"type":"fileExists","path":"{{launcherPath}}"}]}
                """);
            Write(zip, "files/Launcher.exe", "launcher");
        }
        var game = new GameInstall
        {
            // As detected on the player's computer, with the program the manager found.
            Game = new GameDefinition { GameId = "example", DisplayName = "Example Game", SteamAppId = "123", ExeName = "Game.exe" },
            PluginId = "amethyst", InstallPath = gamePath, SteamRootPath = steam, ProtonPrefixPath = prefix, IsValid = true
        };
        var release = new ModRelease
        {
            GameId = "example", PluginId = "amethyst", Version = "1.0.0", Channel = "stable",
            TargetPlatform = ReleaseTarget.Proton,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(packagePath)))
        };
        var backup = new BackupManager(logger);
        var receipts = new ReceiptStore(logger, Path.Combine(root, "receipts"));
        var engine = new InstallerEngine(backup, new InstallActionExecutor(backup, logger), new InstallVerifier(logger),
            new ManifestParser(logger), new SafeZipExtractor(logger), receipts, new DependencyChecker(logger),
            new LifecycleScriptRunner(logger),
            new DependencyAutoInstaller(new HttpClient(), new DependencyReceiptStore(logger, Path.Combine(root, "dep-receipts")), logger),
            new GameVerifier(logger), logger);
        var coordinator = new ProtonSteamInstallCoordinator(engine, receipts, new ProtonPackageInspector(logger),
            new ProtonWindowsDesktopRuntime(new HttpClient(), Path.Combine(root, "cache")),
            new ProtonVisualCppRuntime(new HttpClient(), Path.Combine(root, "cache")),
            new SteamLocalConfigStore(configPath, () => false), Path.Combine(root, "setups"), wrapper, proton, logger);
        return new Setup(coordinator, game, release, packagePath, configPath);
    }

    private static void Write(ZipArchive zip, string name, string content)
    {
        using var stream = zip.CreateEntry(name).Open();
        stream.Write(Encoding.UTF8.GetBytes(content));
    }

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }
}
