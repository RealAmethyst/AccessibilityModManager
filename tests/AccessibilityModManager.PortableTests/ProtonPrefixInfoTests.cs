using AccessibilityModManager.Infrastructure.Services;

namespace AccessibilityModManager.PortableTests;

public sealed class ProtonPrefixInfoTests : IDisposable
{
    private readonly string compatData = Path.Combine(Path.GetTempPath(), "amm-compat-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void LastProtonComesFromTheFontsLineProtonWrote()
    {
        Directory.CreateDirectory(Path.Combine(compatData, "pfx"));
        // The first lines of a config_info written by proton-cachyos 11.0.
        File.WriteAllText(Path.Combine(compatData, "config_info"),
            "CachyOS-11.0-100\n/usr/share/steam/compatibilitytools.d/proton-cachyos-slr/files/share/fonts/\n" +
            "/usr/share/steam/compatibilitytools.d/proton-cachyos-slr/files/lib/\n/home/user/.local/share/Steam\n");

        Assert.Equal("/usr/share/steam/compatibilitytools.d/proton-cachyos-slr/proton",
            ProtonPrefixInfo.LastProton(Path.Combine(compatData, "pfx")));
        Assert.Equal("/usr/share/steam/compatibilitytools.d/proton-cachyos-slr/proton",
            ProtonPrefixInfo.LastProton(Path.Combine(compatData, "pfx") + "/"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("CachyOS-11.0-100\n")]
    [InlineData("CachyOS-11.0-100\n/usr/share/steam/compatibilitytools.d/proton-cachyos-slr/files/lib/\n")]
    [InlineData("CachyOS-11.0-100\nrelative/files/share/fonts/\n")]
    public void UnreadableOrUnexpectedConfigInfoGivesNoProton(string? content)
    {
        Directory.CreateDirectory(Path.Combine(compatData, "pfx"));
        if (content is not null) File.WriteAllText(Path.Combine(compatData, "config_info"), content);

        Assert.Null(ProtonPrefixInfo.LastProton(Path.Combine(compatData, "pfx")));
    }

    public void Dispose()
    {
        if (Directory.Exists(compatData)) Directory.Delete(compatData, true);
    }
}
