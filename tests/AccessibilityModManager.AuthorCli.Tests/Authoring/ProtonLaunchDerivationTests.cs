using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using AccessibilityModManager.Authoring.Services;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Services;
using AccessibilityModManager.PortableTests;
using AccessibilityModManager.Tests.Helpers;

namespace AccessibilityModManager.Tests.Authoring;

public sealed class ProtonLaunchDerivationTests : IDisposable
{
    private static readonly GameDefinition Game = new()
    {
        GameId = "example", DisplayName = "Example Game", SteamAppId = "123", ExeName = @"bin\Example.exe"
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "amm-proton-derivation-" + Guid.NewGuid().ToString("N"));
    private readonly string _source;

    public ProtonLaunchDerivationTests()
    {
        _source = Path.Combine(_root, "source");
        Directory.CreateDirectory(_source);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Launcher_and_bridge_become_replace_executable_settings()
    {
        WriteSpeechMod();

        var launch = ProtonLaunchDerivation.Derive(_source, Game);

        Assert.Equal("123", launch.SteamAppId);
        Assert.Equal("Example Game", launch.GameDisplayName);
        Assert.Equal("bin/Example.exe", launch.GameExecutable);
        Assert.Equal("replaceExecutable", launch.LaunchMode);
        Assert.Equal("Access/Example_Launcher.exe", launch.LauncherPath);
        Assert.Equal("Access/prism-wine", launch.BridgeDirectory);
        Assert.Empty(launch.WineDllOverrides);
        Assert.Empty(launch.WineDllProxyPaths);
        Assert.False(launch.UseInstalledWineDllProxy);
        Assert.False(launch.WineDllProxyFromDependency);
        Assert.Null(launch.WindowsDesktopRuntimeVersion);
        Assert.Null(launch.WindowsDesktopRuntimeSha512);
        Assert.Null(launch.ReloadedRoot);
        Assert.Null(launch.ReloadedModId);
    }

    [Fact]
    public void A_mod_without_wine_host_modules_has_no_bridge()
    {
        Write("Launcher.exe", TestPe.Injector(Machine.Amd64));
        Write("Mods/reader.dll", TestPe.Dll(Machine.Amd64));

        var launch = ProtonLaunchDerivation.Derive(_source, Game);

        Assert.Equal("Launcher.exe", launch.LauncherPath);
        Assert.Null(launch.BridgeDirectory);
    }

    [Fact]
    public void A_32_bit_launcher_is_accepted()
    {
        Write("Launcher.exe", TestPe.Injector(Machine.I386));

        Assert.Equal("Launcher.exe", ProtonLaunchDerivation.Derive(_source, Game).LauncherPath);
    }

    [Fact]
    public void The_linux_steam_app_id_is_the_one_the_linux_manager_compares()
    {
        Write("Launcher.exe", TestPe.Injector(Machine.Amd64));
        var game = new GameDefinition
        {
            GameId = "example", DisplayName = "Example Game", SteamAppId = "123", LinuxSteamAppId = "456",
            ExeName = "Example.exe"
        };

        Assert.Equal("456", ProtonLaunchDerivation.Derive(_source, game).SteamAppId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void A_game_without_a_steam_app_id_is_refused(string? appId)
    {
        Write("Launcher.exe", TestPe.Injector(Machine.Amd64));
        var game = new GameDefinition { GameId = "example", DisplayName = "Example Game", SteamAppId = appId, ExeName = "Example.exe" };

        var error = Assert.Throws<InvalidDataException>(() => ProtonLaunchDerivation.Derive(_source, game));
        Assert.Contains("needs a Steam app ID", error.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_game_without_a_catalog_executable_leaves_it_to_the_manager(string? exe)
    {
        Write("Launcher.exe", TestPe.Injector(Machine.Amd64));
        var game = new GameDefinition { GameId = "example", DisplayName = "Example Game", SteamAppId = "123", ExeName = exe };

        var launch = ProtonLaunchDerivation.Derive(_source, game);

        Assert.Null(launch.GameExecutable);
        Assert.Equal("Launcher.exe", launch.LauncherPath);
    }

    [Fact]
    public void A_file_at_the_game_executable_path_is_refused_whatever_its_letter_case()
    {
        Write("Launcher.exe", TestPe.Injector(Machine.Amd64));
        Write("BIN/example.EXE", TestPe.Game(Machine.Amd64));

        var error = Assert.Throws<InvalidDataException>(() => ProtonLaunchDerivation.Derive(_source, Game));
        Assert.Contains("BIN/example.EXE", error.Message);
        Assert.Contains("game's own program", error.Message);
    }

    [Fact]
    public void A_dotnet_runtime_configuration_is_refused()
    {
        Write("Launcher.exe", TestPe.Injector(Machine.Amd64));
        Write("Loader/Reloaded.Mod.Loader.runtimeconfig.json", "{}");

        var error = Assert.Throws<InvalidDataException>(() => ProtonLaunchDerivation.Derive(_source, Game));
        Assert.Contains("Loader/Reloaded.Mod.Loader.runtimeconfig.json", error.Message);
        Assert.Contains("Windows target", error.Message);
    }

    [Fact]
    public void A_mod_without_a_launcher_is_refused()
    {
        Write("version.dll", TestPe.Dll(Machine.Amd64));

        var error = Assert.Throws<InvalidDataException>(() => ProtonLaunchDerivation.Derive(_source, Game));
        Assert.Contains("exactly one launcher program", error.Message);
        Assert.Contains("Windows target", error.Message);
    }

    [Fact]
    public void A_launcher_that_only_starts_the_game_is_accepted()
    {
        // No injection: the launcher starts the game as an ordinary program.
        Write("Access/Launcher.exe", TestPe.Build(Machine.Amd64, ("KERNEL32.dll", ["CreateProcessW", "WaitForSingleObject"])));

        Assert.Equal("Access/Launcher.exe", ProtonLaunchDerivation.Derive(_source, Game).LauncherPath);
    }

    [Fact]
    public void A_program_that_cannot_start_another_program_is_refused()
    {
        Write("Tools/Helper.exe", TestPe.Game(Machine.Amd64));

        var error = Assert.Throws<InvalidDataException>(() => ProtonLaunchDerivation.Derive(_source, Game));
        Assert.Contains("Tools/Helper.exe cannot start another program", error.Message);
        Assert.Contains("Windows target", error.Message);
    }

    [Fact]
    public void More_than_one_program_is_refused_by_name()
    {
        Write("Launcher.exe", TestPe.Injector(Machine.Amd64));
        Write("Tools/.Helper.exe", TestPe.Injector(Machine.Amd64));

        var error = Assert.Throws<InvalidDataException>(() => ProtonLaunchDerivation.Derive(_source, Game));
        Assert.Contains("Launcher.exe", error.Message);
        Assert.Contains("Tools/.Helper.exe", error.Message);
    }

    [Theory]
    [InlineData("not a program")]
    [InlineData("arm64")]
    public void A_program_that_is_not_an_x64_or_x86_windows_image_is_refused(string kind)
    {
        Write("Launcher.exe", kind == "arm64"
            ? TestPe.Injector(Machine.Arm64)
            : System.Text.Encoding.UTF8.GetBytes(kind));

        var error = Assert.Throws<InvalidDataException>(() => ProtonLaunchDerivation.Derive(_source, Game));
        Assert.Contains("Launcher.exe", error.Message);
        Assert.Contains("Windows program", error.Message);
    }

    [Fact]
    public void Wine_host_modules_in_two_folders_are_refused_by_name()
    {
        Write("Launcher.exe", TestPe.Injector(Machine.Amd64));
        Write("one/prism.dll.so", "host");
        Write("two/prism_orca.dll.so", "host");

        var error = Assert.Throws<InvalidDataException>(() => ProtonLaunchDerivation.Derive(_source, Game));
        Assert.Contains("one, two", error.Message);
    }

    [Fact]
    public void Wine_host_modules_directly_in_the_mod_folder_are_refused()
    {
        Write("Launcher.exe", TestPe.Injector(Machine.Amd64));
        Write("prism.dll.so", "host");

        var error = Assert.Throws<InvalidDataException>(() => ProtonLaunchDerivation.Derive(_source, Game));
        Assert.Contains("own folder", error.Message);
    }

    [Fact]
    public void A_link_in_the_mod_folder_is_refused()
    {
        Write("Launcher.exe", TestPe.Injector(Machine.Amd64));
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        try { Directory.CreateSymbolicLink(Path.Combine(_source, "Linked"), outside); }
        // Windows creates links only with Developer Mode or administrator rights.
        catch (IOException) when (OperatingSystem.IsWindows()) { return; }

        var error = Assert.Throws<InvalidDataException>(() => ProtonLaunchDerivation.Derive(_source, Game));
        Assert.Contains("Linked is a link", error.Message);
    }

    [Fact]
    public async Task Derived_settings_build_a_package_the_manager_accepts()
    {
        WriteSpeechMod();
        var logger = TestLogger.Create();
        var output = Path.Combine(_root, "package.zip");

        await new ManifestBuilderService(logger).BuildPackageAsync(_source, Game.GameId, "amethyst", "1.0.0", [],
            output, ReleaseTarget.Proton, ProtonLaunchDerivation.Derive(_source, Game));

        await using (var stream = File.OpenRead(output))
        {
            var report = PluginPackageValidation.Validate(stream, "amethyst", Game.GameId, "1.0.0", logger);
            Assert.True(report.IsValid, string.Join(Environment.NewLine, report.Errors));
        }
        var release = new ModRelease
        {
            GameId = Game.GameId, PluginId = "amethyst", Version = "1.0.0", Channel = "stable",
            TargetPlatform = ReleaseTarget.Proton,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(output)))
        };
        using var prepared = await new ProtonPackageInspector(logger).PrepareAsync(output, release);
        var launch = prepared.Manifest.ProtonLaunch!;
        Assert.Equal("replaceExecutable", launch.LaunchMode);
        Assert.Equal("Access/Example_Launcher.exe", launch.LauncherPath);
        Assert.Equal("Access/prism-wine", launch.BridgeDirectory);
        Assert.Equal("bin/Example.exe", launch.GameExecutable);
        Assert.Contains(prepared.Manifest.Verify, rule => rule.Type == "fileExists" && rule.Path == "Access/Example_Launcher.exe");
        Assert.Contains(prepared.Manifest.Verify, rule => rule.Type == "folderExists" && rule.Path == "Access/prism-wine");
    }

    private void WriteSpeechMod()
    {
        Write("Access/Example_Launcher.exe", TestPe.Injector(Machine.Amd64));
        Write("Access/prism.dll", TestPe.Dll(Machine.Amd64));
        Write("Access/nvdaControllerClient.dll", TestPe.Dll(Machine.Amd64));
        Write("Access/prism-wine/prism.dll.so", "host");
        Write("Access/prism-wine/prism_orca.dll.so", "host");
        Write("licenses/prism.txt", "license");
    }

    private void Write(string relative, byte[] bytes)
    {
        var path = Path.Combine(_source, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private void Write(string relative, string text) => Write(relative, System.Text.Encoding.UTF8.GetBytes(text));
}
