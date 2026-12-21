using System.IO.Compression;
using System.Net;
using System.Reflection.PortableExecutable;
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
/// 32-bit games under Proton: the Windows .NET runtime is installed for the game's architecture.
/// </summary>
public sealed class ProtonX86GameTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "amm-x86-" + Guid.NewGuid().ToString("N"));
    private readonly ILogger logger = new LoggerConfiguration().CreateLogger();

    private static readonly byte[] InstallerBytes = Encoding.ASCII.GetBytes("x86 desktop runtime installer");
    private static readonly string InstallerSha512 =
        Convert.ToHexStringLower(SHA512.HashData(InstallerBytes));

    [Fact]
    public async Task X86RuntimeIsDownloadedForX86AndCheckedInProgramFilesX86()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (context, calls) = FakeProtonPrefix("123", runtimeAlreadyInstalled: false);
        var handler = new RecordingHandler(_ => InstallerBytes);
        var provisioner = new ProtonWindowsDesktopRuntime(new HttpClient(handler), Path.Combine(root, "cache"));

        Assert.True(await provisioner.EnsureAsync(context, "9.0.23", InstallerSha512, Machine.I386, default));

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/9.0.23/" +
                     "windowsdesktop-runtime-9.0.23-win-x86.exe", request.AbsoluteUri);
        var log = File.ReadAllText(calls);
        Assert.Contains("windowsdesktop-runtime-9.0.23-win-x86.exe /install /quiet /norestart", log);
        Assert.Contains("Program Files (x86)/dotnet/dotnet.exe --list-runtimes", log);
        // The x64 runtime is a different installation, listed by a different dotnet.exe.
        Assert.False(await provisioner.IsInstalledAsync(context, "9.0.23", Machine.Amd64, default));
        Assert.True(await provisioner.IsInstalledAsync(context, "9.0.23", Machine.I386, default));
        // A second request finds the runtime and downloads nothing.
        Assert.False(await provisioner.EnsureAsync(context, "9.0.23", InstallerSha512, Machine.I386, default));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task X64InstallerDigestGivenForAnX86GameIsRefusedBeforeAnythingRuns()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (context, calls) = FakeProtonPrefix("123", runtimeAlreadyInstalled: false);
        var provisioner = new ProtonWindowsDesktopRuntime(
            new HttpClient(new RecordingHandler(_ => InstallerBytes)), Path.Combine(root, "cache"));

        await Assert.ThrowsAsync<InvalidDataException>(() => provisioner.EnsureAsync(context, "9.0.20",
            ProtonWindowsDesktopRuntime.InstallerSha512, Machine.I386, default));

        Assert.DoesNotContain("/install", File.Exists(calls) ? File.ReadAllText(calls) : "");
    }

    [Fact]
    public async Task OtherArchitecturesAreRefused()
    {
        if (!OperatingSystem.IsLinux()) return;
        var (context, _) = FakeProtonPrefix("123", runtimeAlreadyInstalled: false);
        var provisioner = new ProtonWindowsDesktopRuntime(new HttpClient(), Path.Combine(root, "cache"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provisioner.EnsureAsync(context, "9.0.23", InstallerSha512, Machine.Arm64, default));
    }

    [Fact]
    public async Task X86RuntimeDigestComesFromMicrosoftsMetadataNotTheX64Pin()
    {
        var handler = new RecordingHandler(uri => Encoding.UTF8.GetBytes(ReleaseMetadata()));
        using var client = new HttpClient(handler);

        var x86 = await ProtonWindowsDesktopRuntime.ResolveAsync(client, "9.0.0", Machine.I386, default);
        var x64 = await ProtonWindowsDesktopRuntime.ResolveAsync(client, "9.0.0");

        Assert.Equal(("9.0.23", new string('b', 128)), x86);
        Assert.Equal("https://builds.dotnet.microsoft.com/dotnet/release-metadata/9.0/releases.json",
            Assert.Single(handler.Requests).AbsoluteUri);
        // x64 keeps the pinned legacy runtime without asking Microsoft.
        Assert.Equal((ProtonWindowsDesktopRuntime.Version, ProtonWindowsDesktopRuntime.InstallerSha512), x64);
    }

    [Fact]
    public async Task X86WindowsReleaseWithReloadedLoaderGetsTheX86Runtime()
    {
        if (!OperatingSystem.IsLinux()) return;
        var gameDir = Path.Combine(root, "game");
        var prefix = Path.Combine(root, "prefix");
        Directory.CreateDirectory(gameDir);
        Directory.CreateDirectory(prefix);
        File.WriteAllBytes(Path.Combine(gameDir, "FFVIII.exe"), TestPe.Game(Machine.I386));
        var package = Path.Combine(root, "windows.zip");
        using (var archive = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            Write(archive, "manifest.json", """
                {"gameId":"ff8","pluginId":"author","modVersion":"1.0.0",
                 "installActions":[
                   {"type":"copyFile","source":"dinput8.dll","target":"dinput8.dll"},
                   {"type":"copyFolder","sourceDir":"Reloaded-II","targetDir":"Reloaded-II"}]}
                """);
            WriteBinary(archive, "files/dinput8.dll", TestPe.Dll(Machine.I386));
            Write(archive, "files/Reloaded-II/Loader/X86/Reloaded.Mod.Loader.runtimeconfig.json", """
                {"runtimeOptions":{"tfm":"net9.0","rollForward":"Major",
                  "framework":{"name":"Microsoft.NETCore.App","version":"9.0.0"}}}
                """);
            Write(archive, "files/Reloaded-II/Loader/X86/Reloaded.Mod.Loader.dll", "loader");
        }
        var game = new GameInstall
        {
            Game = new GameDefinition
            {
                GameId = "ff8", DisplayName = "FF8", SteamAppId = "1026680", ExeName = "FFVIII.exe"
            },
            PluginId = "author", InstallPath = gameDir, ProtonPrefixPath = prefix
        };
        var release = new ModRelease
        {
            GameId = "ff8", PluginId = "author", Version = "1.0.0", Channel = "stable",
            TargetPlatform = ReleaseTarget.Windows,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(package)))
        };
        using var client = new HttpClient(new RecordingHandler(_ => Encoding.UTF8.GetBytes(ReleaseMetadata())));

        using var adapted = await new ProtonWindowsPackageAdapter(logger, client)
            .PrepareAsync(game, release, package, TestPe.Proton(root, "dinput8"));
        var launch = (await LocalProtonPackage.OpenAsync(adapted.Path, logger)).Manifest.ProtonLaunch!;

        Assert.Equal("dinput8=n,b", Assert.Single(launch.WineDllOverrides));
        Assert.Equal("9.0.23", launch.WindowsDesktopRuntimeVersion);
        Assert.Equal(new string('b', 128), launch.WindowsDesktopRuntimeSha512);
    }

    [Theory]
    [InlineData(Machine.I386, true)]
    [InlineData(Machine.Amd64, false)]
    public async Task X86WindowsReleaseMayStartOnlyAnX86DotNetProgram(Machine programMachine, bool accepted)
    {
        if (!OperatingSystem.IsLinux()) return;
        var gameDir = Path.Combine(root, "game");
        Directory.CreateDirectory(gameDir);
        Directory.CreateDirectory(Path.Combine(root, "prefix"));
        File.WriteAllBytes(Path.Combine(gameDir, "FFVIII.exe"), TestPe.Game(Machine.I386));
        var package = Path.Combine(root, "windows.zip");
        using (var archive = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            Write(archive, "manifest.json", """
                {"gameId":"ff8","pluginId":"author","modVersion":"1.0.0",
                 "installActions":[
                   {"type":"copyFile","source":"dinput8.dll","target":"dinput8.dll"},
                   {"type":"copyFolder","sourceDir":"Tools","targetDir":"Tools"}]}
                """);
            WriteBinary(archive, "files/dinput8.dll", TestPe.Dll(Machine.I386));
            // A .NET program with its own process: an apphost .exe beside its configuration.
            WriteBinary(archive, "files/Tools/Helper.exe", TestPe.Game(programMachine));
            Write(archive, "files/Tools/Helper.runtimeconfig.json", """
                {"runtimeOptions":{"tfm":"net9.0",
                  "framework":{"name":"Microsoft.NETCore.App","version":"9.0.0"}}}
                """);
        }
        var game = new GameInstall
        {
            Game = new GameDefinition
            {
                GameId = "ff8", DisplayName = "FF8", SteamAppId = "1026680", ExeName = "FFVIII.exe"
            },
            PluginId = "author", InstallPath = gameDir, ProtonPrefixPath = Path.Combine(root, "prefix")
        };
        var release = new ModRelease
        {
            GameId = "ff8", PluginId = "author", Version = "1.0.0", Channel = "stable",
            TargetPlatform = ReleaseTarget.Windows,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(package)))
        };
        using var client = new HttpClient(new RecordingHandler(_ => Encoding.UTF8.GetBytes(ReleaseMetadata())));
        var adapter = new ProtonWindowsPackageAdapter(logger, client);

        if (!accepted)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                adapter.PrepareAsync(game, release, package, TestPe.Proton(root, "dinput8")));
            Assert.Contains("'Tools/Helper.exe'", error.Message);
            return;
        }
        using var adapted = await adapter.PrepareAsync(game, release, package, TestPe.Proton(root, "dinput8"));
        var launch = (await LocalProtonPackage.OpenAsync(adapted.Path, logger)).Manifest.ProtonLaunch!;
        Assert.Equal("9.0.23", launch.WindowsDesktopRuntimeVersion);
        Assert.Equal(new string('b', 128), launch.WindowsDesktopRuntimeSha512);
    }

    [Fact]
    public async Task RuntimeForAnUnreadableGameExecutableIsRefused()
    {
        if (!OperatingSystem.IsLinux()) return;
        var setup = CreateX86Game();
        File.WriteAllText(Path.Combine(setup.Game.InstallPath, "FFVIII.exe"), "not a Windows program");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            setup.Coordinator.InstallAsync(setup.Game, setup.Release, setup.PackagePath));

        Assert.Contains("not a readable Windows program", error.Message);
        Assert.False(File.Exists(Path.Combine(setup.Game.InstallPath, "dinput8.dll")));
    }

    [Fact]
    public async Task ProtonPackageForAnX86GameChecksTheX86Runtime()
    {
        if (!OperatingSystem.IsLinux()) return;
        var setup = CreateX86Game();

        await setup.Coordinator.InstallAsync(setup.Game, setup.Release, setup.PackagePath);

        var options = SteamLocalConfigEditor.Read(File.ReadAllText(setup.ConfigPath), "1026680")!;
        Assert.Contains("--amm-v1 direct '" + Path.Combine(setup.Game.InstallPath, "FFVIII.exe") + "'", options);
        Assert.Contains("dinput8=n,b", options);
        Assert.Contains("Program Files (x86)/dotnet/dotnet.exe --list-runtimes", File.ReadAllText(setup.ProtonCalls));
        Assert.True(File.Exists(Path.Combine(setup.Game.InstallPath, "dinput8.dll")));

        await setup.Coordinator.UninstallAsync(setup.Game, "author");
        Assert.False(File.Exists(Path.Combine(setup.Game.InstallPath, "dinput8.dll")));
        Assert.Equal(setup.OriginalConfig, File.ReadAllText(setup.ConfigPath));
    }

    [Fact]
    public async Task X86RuntimeWithoutItsInstallerDigestIsRefused()
    {
        if (!OperatingSystem.IsLinux()) return;
        // 9.0.20 without a digest is valid for x64 packages, whose installer the manager pins.
        var setup = CreateX86Game(runtimeSha512: null, runtimeVersion: "9.0.20");

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            setup.Coordinator.InstallAsync(setup.Game, setup.Release, setup.PackagePath));

        Assert.Contains("x86 Windows Desktop Runtime", error.Message);
        Assert.False(File.Exists(Path.Combine(setup.Game.InstallPath, "dinput8.dll")));
    }

    private sealed record X86Game(ProtonSteamInstallCoordinator Coordinator, GameInstall Game,
        ModRelease Release, string PackagePath, string ConfigPath, string OriginalConfig,
        string ProtonCalls);

    /// <summary>
    /// A 32-bit game with an explicit Proton package that loads its mod through dinput8.dll beside FFVIII.exe and needs the .NET 9 runtime.
    /// </summary>
    private X86Game CreateX86Game(string? runtimeSha512 = "", string runtimeVersion = "9.0.23")
    {
        var steamRoot = Path.Combine(root, "Steam");
        var gamePath = Path.Combine(root, "FF8");
        Directory.CreateDirectory(gamePath);
        File.WriteAllBytes(Path.Combine(gamePath, "FFVIII.exe"), TestPe.Game(Machine.I386));
        var (context, calls) = FakeProtonPrefix("1026680", runtimeAlreadyInstalled: true);
        var wrapper = Path.Combine(root, "steam-proton-launch");
        File.WriteAllText(wrapper, "wrapper");
        File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var configPath = Path.Combine(root, "localconfig.vdf");
        const string config = "\"UserLocalConfigStore\"\n{\n\"Software\" { \"Valve\" { \"Steam\" { \"apps\"\n{\n\"1026680\"\n{\n\"LaunchOptions\" \"WINE_HOST_XDG_RUNTIME_DIR=/run/user/1000 %command%\"\n}\n}\n} } }\n}\n";
        File.WriteAllText(configPath, config);
        var sha512Json = runtimeSha512 is null ? ""
            : ",\"windowsDesktopRuntimeSha512\":\"" + (runtimeSha512.Length == 0 ? InstallerSha512 : runtimeSha512) + "\"";
        var packagePath = Path.Combine(root, "ff8-proton.zip");
        using (var stream = File.Create(packagePath))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            Write(zip, "manifest.json", """
                {"gameId":"ff8","pluginId":"author","modVersion":"1.0.0","targetPlatform":"proton",
                 "protonLaunch":{"steamAppId":"1026680","gameDisplayName":"FF8",
                    "gameExecutable":"FFVIII.exe","launchMode":"direct",
                    "wineDllOverrides":["dinput8=n,b"],
                    "windowsDesktopRuntimeVersion":"RUNTIME_VERSION"RUNTIME_SHA},
                 "installActions":[{"type":"copyFile","source":"dinput8.dll","target":"dinput8.dll"}],
                 "verify":[{"type":"fileExists","path":"dinput8.dll"}]}
                """.Replace("RUNTIME_VERSION", runtimeVersion)
                    .Replace("RUNTIME_SHA", sha512Json));
            WriteBinary(zip, "files/dinput8.dll", TestPe.Dll(Machine.I386));
        }
        var game = new GameInstall
        {
            Game = new GameDefinition
            {
                GameId = "ff8", DisplayName = "FF8", SteamAppId = "1026680", ExeName = "FFVIII.exe"
            },
            PluginId = "author", InstallPath = gamePath, SteamRootPath = steamRoot,
            ProtonPrefixPath = Path.Combine(context.CompatDataPath, "pfx"), IsValid = true
        };
        var release = new ModRelease
        {
            GameId = "ff8", PluginId = "author", Version = "1.0.0", Channel = "stable",
            TargetPlatform = ReleaseTarget.Proton,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(packagePath)))
        };
        var backup = new BackupManager(logger);
        var receipts = new ReceiptStore(logger, Path.Combine(root, "receipts"));
        var engine = new InstallerEngine(backup, new InstallActionExecutor(backup, logger),
            new InstallVerifier(logger), new ManifestParser(logger), new SafeZipExtractor(logger),
            receipts, new DependencyChecker(logger), new LifecycleScriptRunner(logger),
            new DependencyAutoInstaller(new HttpClient(),
                new DependencyReceiptStore(logger, Path.Combine(root, "dep-receipts")), logger),
            new GameVerifier(logger), logger);
        // The runtime is already in the prefix, so no download happens; a request would fail.
        var coordinator = new ProtonSteamInstallCoordinator(engine, receipts,
            new ProtonPackageInspector(logger),
            new ProtonWindowsDesktopRuntime(new HttpClient(new RecordingHandler(_ =>
                throw new InvalidOperationException("unexpected download"))), Path.Combine(root, "runtime-cache")),
            new ProtonVisualCppRuntime(new HttpClient(), Path.Combine(root, "runtime-cache")),
            new SteamLocalConfigStore(configPath, () => false), Path.Combine(root, "setups"),
            wrapper, context.ProtonExecutable, logger);
        return new X86Game(coordinator, game, release, packagePath, configPath, config, calls);
    }

    /// <summary>
    /// A Steam game prefix and a stand-in Proton that records its arguments. Its runtime installer
    /// creates the x86 dotnet.exe; that dotnet.exe reports .NET 9.0.23 for x86 only.
    /// </summary>
    private (ProtonContext Context, string Calls) FakeProtonPrefix(string appId, bool runtimeAlreadyInstalled)
    {
        var steam = Path.Combine(root, "Steam");
        var compat = Path.Combine(steam, "steamapps", "compatdata", appId);
        var x86Dotnet = Path.Combine(compat, "pfx", "drive_c", "Program Files (x86)", "dotnet", "dotnet.exe");
        Directory.CreateDirectory(Path.Combine(compat, "pfx"));
        if (runtimeAlreadyInstalled)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(x86Dotnet)!);
            File.WriteAllText(x86Dotnet, "stub");
        }
        // Only the x64 dotnet.exe exists for the x64 check, and it lists no runtime.
        var x64Dotnet = Path.Combine(compat, "pfx", "drive_c", "Program Files", "dotnet", "dotnet.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(x64Dotnet)!);
        File.WriteAllText(x64Dotnet, "stub");
        var calls = Path.Combine(root, "proton-calls-" + appId);
        var proton = Path.Combine(root, "proton-" + appId);
        File.WriteAllText(proton, $$"""
            #!/bin/sh
            printf '%s\n' "$*" >> '{{calls}}'
            if [ "$3" = "--list-runtimes" ]; then
              if [ "$2" = '{{x86Dotnet}}' ]; then
                printf 'Microsoft.NETCore.App 9.0.23 [C:\\Program Files (x86)\\dotnet\\shared\\Microsoft.NETCore.App]\n'
                printf 'Microsoft.WindowsDesktop.App 9.0.23 [C:\\Program Files (x86)\\dotnet\\shared\\Microsoft.WindowsDesktop.App]\n'
              fi
              exit 0
            fi
            mkdir -p '{{Path.GetDirectoryName(x86Dotnet)}}' && printf stub > '{{x86Dotnet}}'
            """ + "\n");
        File.SetUnixFileMode(proton, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return (new ProtonContext(proton, steam, compat, appId), calls);
    }

    /// <summary>Microsoft's release metadata for 9.0, reduced to the fields the manager reads.</summary>
    private static string ReleaseMetadata()
    {
        string File(string version, string rid, char hash) => $$"""
            {"name":"windowsdesktop-runtime-win-{{rid}}.exe",
             "url":"https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/{{version}}/windowsdesktop-runtime-{{version}}-win-{{rid}}.exe",
             "hash":"{{new string(hash, 128)}}"}
            """;
        string Release(string version, char x64, char x86) =>
            "{\"windowsdesktop\":{\"version\":\"" + version + "\",\"files\":[" +
            File(version, "x64", x64) + "," + File(version, "x86", x86) + "]}}";
        return "{\"releases\":[" + Release("9.0.23", 'a', 'b') + "," + Release("8.0.1", 'c', 'd') + "]}";
    }

    private sealed class RecordingHandler(Func<Uri, byte[]> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(respond(request.RequestUri!))
            });
        }
    }

    private static void Write(ZipArchive zip, string name, string content) =>
        WriteBinary(zip, name, Encoding.UTF8.GetBytes(content));

    private static void WriteBinary(ZipArchive zip, string name, byte[] content)
    {
        using var stream = zip.CreateEntry(name).Open();
        stream.Write(content);
    }

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }
}
