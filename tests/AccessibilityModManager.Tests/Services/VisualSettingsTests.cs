using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Services;

namespace AccessibilityModManager.Tests.Services;

public sealed class VisualSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "amm-visual-" + Guid.NewGuid().ToString("N"));

    public VisualSettingsTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ConfigService Service() => new(Serilog.Core.Logger.None, _dir);
    private void Write(string json) => File.WriteAllText(Path.Combine(_dir, "config.json"), json);

    [Fact]
    public async Task Settings_saved_before_visual_settings_existed_keep_the_original_look()
    {
        Write("""{ "defaultChannel": "beta" }""");

        var config = await Service().LoadAsync();

        Assert.Equal("beta", config.DefaultChannel);
        Assert.Equal(new VisualSettings(), config.Visual);
        Assert.Equal(VisualSettings.ThemeOriginal, config.Visual!.Theme);
        Assert.Equal(100, config.Visual.TextSizePercent);
        Assert.False(config.Visual.OpenMaximized);
    }

    [Theory]
    [InlineData("""{ "theme": "sepia", "textSizePercent": 100 }""")]
    [InlineData("""{ "theme": null, "textSizePercent": 99 }""")]
    [InlineData("""{ "textSizePercent": 226 }""")]
    public async Task Unknown_or_out_of_range_values_fall_back_without_losing_other_settings(string visual)
    {
        Write($$"""{ "defaultChannel": "beta", "visual": {{visual}} }""");
        var service = Service();

        var config = await service.LoadAsync();

        Assert.Null(service.LastLoadProblem);
        Assert.Equal("beta", config.DefaultChannel);
        Assert.Equal(new VisualSettings(), config.Visual!.Normalized());
    }

    [Fact]
    public async Task Saving_visual_settings_keeps_every_other_setting()
    {
        Write("""{ "defaultChannel": "beta", "knownGameOverrides": { "game": "C:\\Games\\Game" } }""");
        var chosen = new VisualSettings
        {
            Theme = VisualSettings.ThemeHighContrastDark, TextSizePercent = 225, BoldText = true,
            StrongFocusOutline = true, LargerSpacing = true, OpenMaximized = true
        };

        await Service().UpdateAsync(config => config.Visual = chosen);
        var config = await Service().LoadAsync();

        Assert.Equal(chosen, config.Visual);
        Assert.Equal(chosen, config.Visual!.Normalized());
        Assert.Equal("beta", config.DefaultChannel);
        Assert.Equal(@"C:\Games\Game", config.KnownGameOverrides["game"]);
    }
}
