using System.Diagnostics;
using System.Text.Json;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Services;

namespace AccessibilityModManager.PortableTests;

public sealed class DirectGameLaunchTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public void CatalogWithoutArguments_StartsProgramAsBefore()
    {
        var game = JsonSerializer.Deserialize<GameDefinition>("""{"gameId":"g","displayName":"G","exeName":"g.exe"}""", Json)!;
        var start = DirectGameLaunch.Create(game, "/games/g", "/games", useShellExecute: true);
        Assert.Empty(start.ArgumentList);
        Assert.Equal("/games/g", start.FileName);
        Assert.Equal("/games", start.WorkingDirectory);
        Assert.True(start.UseShellExecute);
    }

    [Fact]
    public async Task StartedProgram_ReceivesEachArgumentUnchanged()
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory("amm-launch-").FullName;
        try
        {
            var program = Path.Combine(directory, "launcher");
            await File.WriteAllTextAsync(program, "#!/bin/sh\nfor a in \"$@\"; do printf '%s\\n' \"$a\"; done > received\n");
            File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var game = JsonSerializer.Deserialize<GameDefinition>(
                """{"gameId":"g","displayName":"G","launchArguments":["--play","fire red","$(id); \"x\""]}""", Json)!;
            using var process = Process.Start(DirectGameLaunch.Create(game, program, directory, useShellExecute: false))!;
            await process.WaitForExitAsync();
            Assert.Equal(["--play", "fire red", "$(id); \"x\""], await File.ReadAllLinesAsync(Path.Combine(directory, "received")));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
