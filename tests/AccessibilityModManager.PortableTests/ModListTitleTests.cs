using AccessibilityModManager.Core.Models;

namespace AccessibilityModManager.PortableTests;

public sealed class ModListTitleTests
{
    [Theory]
    [InlineData("Blind Access", "Amethyst", "Final Fantasy VII", "Blind Access by Amethyst for Final Fantasy VII")]
    [InlineData("Blind Access", null, "Final Fantasy VII", "Blind Access for Final Fantasy VII")]
    [InlineData("Pokémon Silver", "Lethal Lawnmower", "Pokémon Silver", "Pokémon Silver")]
    [InlineData("pokémon silver ", null, "Pokémon Silver", "Pokémon Silver")]
    public void Names_the_game_once_when_the_mod_has_the_same_name(string mod, string? developer, string game, string expected) =>
        Assert.Equal(expected, ModListTitle.For(mod, developer, game));
}
