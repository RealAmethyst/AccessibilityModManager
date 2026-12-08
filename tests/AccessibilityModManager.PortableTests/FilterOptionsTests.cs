using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Services;

namespace AccessibilityModManager.PortableTests;

public sealed class FilterOptionsTests
{
    [Fact]
    public void Tags_offer_the_core_catalog_by_label_then_declared_custom_tags()
    {
        var tags = FilterOptions.Tags(["Screen-Reader", "zz-custom", "aa-custom", "ZZ-custom", " "]);
        Assert.Equal(TagCatalog.Core.Select(tag => tag.Label), tags.Take(TagCatalog.Core.Count).Select(tag => tag.Label));
        Assert.Equal(["aa-custom", "zz-custom"], tags.Skip(TagCatalog.Core.Count).Select(tag => tag.Id));
    }

    [Fact]
    public void Languages_use_names_and_label_undeclared_codes()
    {
        var languages = FilterOptions.Languages(["EN", "xx"]);
        Assert.Equal(new FilterOption("en", "English"), languages[0]);
        Assert.Equal(LanguageCatalog.All.Count + 1, languages.Count);
        Assert.Equal(new FilterOption("xx", "XX"), languages[^1]);
    }

    [Fact]
    public void Authors_are_keyed_by_plugin_id_and_sorted_by_name()
    {
        var authors = FilterOptions.Authors([new("zed", "Amethyst"), new("abc", "Buu"), new("ZED", "Amethyst")]);
        Assert.Equal([new FilterOption("zed", "Amethyst"), new FilterOption("abc", "Buu")], authors);
    }
}
