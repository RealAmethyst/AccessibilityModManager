using System.Security.Cryptography;
using System.Text;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Installer;
using AccessibilityModManager.Infrastructure.Services;
using Serilog;

namespace AccessibilityModManager.PortableTests;

/// <summary>Checks a release declares in place of its Windows pre-install script.</summary>
public sealed class InstallChecksTests : IDisposable
{
    private const string Failure = "Do something about it.";
    private readonly string game = Path.Combine(Path.GetTempPath(), "amm-checks-" + Guid.NewGuid().ToString("N"));

    public InstallChecksTests()
    {
        Directory.CreateDirectory(Path.Combine(game, "exe"));
        File.WriteAllText(Path.Combine(game, "exe", "Game.exe"), "supported");
        File.WriteAllText(Path.Combine(game, "exe", "dxgi.dll"), "loader");
    }

    [Theory]
    [InlineData("requiredFile", "exe/Game.exe", "supported", true)]
    [InlineData("requiredFile", "exe/Game.exe", "other", false)]
    [InlineData("requiredFile", "exe/Missing.exe", "supported", false)]
    [InlineData("requiredFile", "exe", "supported", false)] // a folder is not the file
    [InlineData("requiredFile", "EXE/game.EXE", "supported", true)] // letter case is ignored
    [InlineData("absentOrMatches", "exe/missing.dll", "loader", true)]
    [InlineData("absentOrMatches", "missing/x.dll", null, true)]
    [InlineData("absentOrMatches", "exe/dxgi.dll", "loader", true)]
    [InlineData("absentOrMatches", "exe/dxgi.dll", "other", false)]
    [InlineData("absentOrMatches", "exe/DXGI.dll", "other", false)] // would load on Windows and in Wine
    [InlineData("absentOrMatches", "exe/dxgi.dll", null, false)]
    public async Task ChecksReadTheGameFolder(string type, string path, string? content, bool passes)
    {
        if (!OperatingSystem.IsLinux()) return;
        Assert.Equal(passes, await Passes(type, path, content, installed: null));
    }

    [Fact]
    public async Task FilesOfTheInstalledVersionAreNotAConflict()
    {
        if (!OperatingSystem.IsLinux()) return;
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "exe/dxgi.dll", "exe/Game.exe" };
        Assert.True(await Passes("absentOrMatches", "exe/dxgi.dll", "newer", installed));
        Assert.False(await Passes("requiredFile", "exe/Game.exe", "newer", installed));
    }

    [Fact]
    public async Task SeveralSpellingsOfOneNameAreRefused()
    {
        if (!OperatingSystem.IsLinux()) return;
        File.WriteAllText(Path.Combine(game, "exe", "DXGI.dll"), "another");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Passes("absentOrMatches", "exe/dxgi.dll", "loader", null));
        Assert.Contains("differ only in letter case", error.Message);
    }

    [Theory]
    [InlineData("""{"type":"requiredFile","path":"a.exe","sha256":["HASH"],"message":"m"}""", null)]
    [InlineData("""{"type":"absentOrMatches","path":"a.dll","message":"m"}""", null)]
    [InlineData("""{"type":"runThis","path":"a.exe","message":"m"}""", "type must be")]
    [InlineData("""{"type":"absentOrMatches","path":"../a.dll","message":"m"}""", "safe game-relative path")]
    [InlineData("""{"type":"requiredFile","path":"a.exe","message":"m"}""", "at least one SHA-256")]
    [InlineData("""{"type":"requiredFile","path":"a.exe","sha256":["12"],"message":"m"}""", "64-character")]
    [InlineData("""{"type":"absentOrMatches","path":"a.dll","message":" "}""", "needs a message")]
    [InlineData("", "1 to 64 checks")]
    public void ManifestRefusesUnclearChecks(string check, string? error) => AssertManifest(
        $$"""
        "preInstall":{"executable":"files/c.ps1","what":"w","why":"w","modifies":"none","linuxChecks":[{{check}}]}
        """, error);

    [Theory]
    [InlineData("preInstall", true, "admin rights")]
    [InlineData("postInstall", false, "belong to a preInstall")]
    public void ManifestRefusesChecksForScriptsThatDoMore(string hook, bool admin, string error) => AssertManifest(
        $$"""
        "{{hook}}":{"executable":"files/c.ps1","needsAdmin":{{(admin ? "true" : "false")}},"what":"w","why":"w",
          "modifies":"none","linuxChecks":[{"type":"absentOrMatches","path":"a.dll","message":"m"}]}
        """, error);

    private static void AssertManifest(string script, string? error)
    {
        var parser = new ManifestParser(new LoggerConfiguration().CreateLogger());
        var json = "{\"gameId\":\"g\",\"pluginId\":\"p\",\"modVersion\":\"1\"," +
                   script.Replace("HASH", new string('a', 64)) + "}";
        if (error is null) Assert.Single(parser.Parse(json).PreInstall!.LinuxChecks!);
        else Assert.Contains(error, Assert.Throws<InvalidOperationException>(() => parser.Parse(json)).Message);
    }

    private async Task<bool> Passes(string type, string path, string? content, IReadOnlySet<string>? installed)
    {
        var check = new InstallCheck
        {
            Type = type, Path = path, Message = Failure,
            Sha256 = content is null ? [] : [Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)))]
        };
        try
        {
            await InstallChecks.RunAsync([check], game, installed);
            return true;
        }
        catch (InvalidOperationException ex) when (ex.Message == Failure)
        {
            return false;
        }
    }

    public void Dispose() => Directory.Delete(game, recursive: true);
}
