using System.Text.Json;
using AccessibilityModManager.LinuxApp;
using Xunit;

namespace AccessibilityModManager.LinuxApp.Tests;

public sealed class HeadlessCommandTests
{
    [Theory]
    [InlineData("")]
    [InlineData("install")]
    [InlineData("list-updates")]
    [InlineData("list-mods --plugin amethyst")]
    [InlineData("install --plugin amethyst --game example")]
    [InlineData("update --plugin amethyst --game example")]
    [InlineData("update --plugin amethyst --game example --version 1.1 --proton")]
    [InlineData("update --plugin a --plugin b --game example --version 1.1")]
    [InlineData("update --plugin amethyst --game example --version 1.1 --force")]
    [InlineData("sync-launch-options --plugin amethyst --game example")]
    [InlineData("sync-launch-options --plugin amethyst --game example --launch-options x --version 1.1 --after install")]
    [InlineData("sync-launch-options --plugin amethyst --game example --launch-options x")]
    [InlineData("sync-launch-options --plugin amethyst --game example --launch-options x --after later")]
    [InlineData("update --plugin amethyst --game example --version 1.1 --after update")]
    [InlineData("set-channel --channel nightly")]
    [InlineData("uninstall --plugin amethyst")]
    [InlineData("sync-launch-options --plugin amethyst --game example --launch-options x --after uninstall")]
    [InlineData("sync-launch-options --plugin amethyst --game example --launch-options x --after uninstall --app abc")]
    [InlineData("uninstall --plugin amethyst --game example --version 1.1")]
    [InlineData("add-source")]
    [InlineData("remove-source --url https://example.org/index.json")]
    [InlineData("patreon-sign-in --plugin amethyst")]
    [InlineData("update --plugin amethyst --game example --version 1.1 --accept-dependencies --accept-dependencies")]
    public async Task InvalidArgumentsWriteOneUsageResultWithoutDoingAnything(string arguments)
    {
        var args = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        using var stdout = new StringWriter();

        var exit = await HeadlessCommand.RunAsync(args, stdout);

        Assert.Equal(2, exit);
        var line = Assert.Single(stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        using var result = JsonDocument.Parse(line);
        Assert.Equal("result", result.RootElement.GetProperty("type").GetString());
        Assert.False(result.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(HeadlessCommand.ProtocolVersion, result.RootElement.GetProperty("protocol").GetInt32());
        Assert.Contains("Usage:", result.RootElement.GetProperty("error").GetString());
    }
}
