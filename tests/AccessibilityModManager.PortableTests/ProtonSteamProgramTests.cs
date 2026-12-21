using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Detection;
using AccessibilityModManager.Infrastructure.Installer;
using AccessibilityModManager.Infrastructure.Security;
using AccessibilityModManager.Infrastructure.Services;
using Serilog;

namespace AccessibilityModManager.PortableTests;

/// <summary>The program the launch wrapper looks for when Steam starts a publisher launcher.</summary>
public sealed class ProtonSteamProgramTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "amm-program-" + Guid.NewGuid().ToString("N"));
    private readonly ILogger logger = new LoggerConfiguration().CreateLogger();

    [Theory]
    [InlineData("direct", "Launcher.exe", "Launcher.exe")] // Steam starts the publisher's launcher
    [InlineData("direct", "Game.exe", "Game.exe")] // Steam starts the game itself
    [InlineData("direct", "Launcher.exe", "Game.exe", "Game.exe")] // Steam offers the game in its menu
    [InlineData("direct", null, "Game.exe")] // Steam's cache does not say
    [InlineData("direct", "Missing.exe", "Game.exe")]
    [InlineData("direct", "NotAProgram.exe", "Game.exe")]
    [InlineData("direct", "../Outside.exe", "Game.exe")]
    [InlineData("replaceExecutable", "Launcher.exe", "Game.exe")] // the mod's launcher expects the game
    public async Task WrapperLooksForTheProgramSteamStarts(
        string mode, string? steamStarts, string expected, string? menuChoice = null)
    {
        if (!OperatingSystem.IsLinux()) return;
        var steamRoot = Path.Combine(root, "Steam");
        var gamePath = Path.Combine(root, "Game");
        var prefix = Path.Combine(steamRoot, "steamapps", "compatdata", "124", "pfx");
        Directory.CreateDirectory(gamePath);
        Directory.CreateDirectory(prefix);
        File.WriteAllBytes(Path.Combine(gamePath, "Game.exe"), TestPe.Game(Machine.Amd64));
        File.WriteAllBytes(Path.Combine(gamePath, "Launcher.exe"), TestPe.Game(Machine.I386));
        File.WriteAllText(Path.Combine(gamePath, "NotAProgram.exe"), "text");
        File.WriteAllBytes(Path.Combine(root, "Outside.exe"), TestPe.Game(Machine.Amd64));
        if (steamStarts is not null) SteamAppInfoTests.WriteWindowsLaunch(steamRoot, 124, steamStarts, menuChoice);
        var wrapper = Path.Combine(root, "steam-proton-launch");
        File.WriteAllText(wrapper, "wrapper");
        File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var proton = Path.Combine(root, "proton");
        File.WriteAllText(proton, "proton");
        var configPath = Path.Combine(root, "localconfig.vdf");
        const string config = "\"UserLocalConfigStore\"\n{\n\"Software\" { \"Valve\" { \"Steam\" { \"apps\"\n{\n\"124\"\n{\n\"LaunchOptions\" \"PROTON_LOG=1 %command%\"\n}\n}\n} } }\n}\n";
        File.WriteAllText(configPath, config);

        async Task<(ModRelease Release, string Path)> PackageAsync(string version)
        {
            var path = Path.Combine(root, version + ".zip");
            using (var stream = File.Create(path))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                await using (var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open()))
                    await writer.WriteAsync("""
                        {"gameId":"game","pluginId":"author","modVersion":"VERSION","targetPlatform":"proton",
                         "protonLaunch":{"steamAppId":"124","gameDisplayName":"Game",
                            "gameExecutable":"Game.exe","launchMode":"MODE"LAUNCHER},
                         "installActions":[{"type":"copyFile","source":"Mod.exe","target":"Mod.exe"}],
                         "verify":[{"type":"fileExists","path":"Mod.exe"}]}
                        """.Replace("VERSION", version).Replace("MODE", mode)
                        .Replace("LAUNCHER", mode == "direct" ? "" : ",\"launcherPath\":\"Mod.exe\""));
                await using var file = zip.CreateEntry("files/Mod.exe").Open();
                await file.WriteAsync(TestPe.Game(Machine.Amd64));
            }
            return (new ModRelease
            {
                GameId = "game", PluginId = "author", Version = version, Channel = "stable",
                TargetPlatform = ReleaseTarget.Proton,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))
            }, path);
        }

        var game = new GameInstall
        {
            Game = new GameDefinition
            {
                GameId = "game", DisplayName = "Game", SteamAppId = "124", ExeName = "Game.exe"
            },
            PluginId = "author", InstallPath = gamePath, SteamRootPath = steamRoot,
            ProtonPrefixPath = prefix, IsValid = true
        };
        var backup = new BackupManager(logger);
        var receipts = new ReceiptStore(logger, Path.Combine(root, "direct-receipts"));
        var engine = new InstallerEngine(backup, new InstallActionExecutor(backup, logger),
            new InstallVerifier(logger), new ManifestParser(logger), new SafeZipExtractor(logger),
            receipts, new DependencyChecker(logger), new LifecycleScriptRunner(logger),
            new DependencyAutoInstaller(new HttpClient(),
                new DependencyReceiptStore(logger, Path.Combine(root, "direct-dep-receipts")), logger),
            new GameVerifier(logger), logger);
        var coordinator = new ProtonSteamInstallCoordinator(engine, receipts,
            new ProtonPackageInspector(logger),
            new ProtonWindowsDesktopRuntime(new HttpClient(), Path.Combine(root, "runtime-cache")),
            new ProtonVisualCppRuntime(new HttpClient(), Path.Combine(root, "runtime-cache")),
            new SteamLocalConfigStore(configPath, () => false), Path.Combine(root, "direct-setups"),
            wrapper, proton, logger);
        var wrapped = $"--amm-v1 {mode} '{Path.Combine(gamePath, expected)}'";

        var (release, package) = await PackageAsync("1.0.0");
        await coordinator.InstallAsync(game, release, package);
        Assert.Contains(wrapped, SteamLocalConfigEditor.Read(File.ReadAllText(configPath), "124"));

        var (update, updatePackage) = await PackageAsync("1.1.0");
        await coordinator.UpdateAsync(game, update, updatePackage);
        Assert.Contains(wrapped, SteamLocalConfigEditor.Read(File.ReadAllText(configPath), "124"));

        await coordinator.UninstallAsync(game, "author");
        Assert.Equal(config, File.ReadAllText(configPath));
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
