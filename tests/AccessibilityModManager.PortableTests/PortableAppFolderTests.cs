using AccessibilityModManager.Infrastructure.Installer;

namespace AccessibilityModManager.PortableTests;

public sealed class PortableAppFolderTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("amm-app-folder-").FullName;

    [Fact]
    public void Folder_with_other_files_gets_the_authors_folder_inside_it()
    {
        File.WriteAllText(Path.Combine(root, "holiday.jpg"), "");
        Assert.Equal(Path.Combine(root, "Pocket Accessibility"),
            PortableAppLayout.ChooseInstallFolder(root, "Pocket Accessibility", "launcher"));
    }

    [Fact]
    public void Picked_folder_is_used_as_is_without_a_name_or_when_it_is_empty_or_already_the_app()
    {
        Assert.Equal(root, PortableAppLayout.ChooseInstallFolder(root, "App", "launcher"));
        File.WriteAllText(Path.Combine(root, "launcher"), "");
        Assert.Equal(root, PortableAppLayout.ChooseInstallFolder(root, "App", "launcher"));
        Assert.Equal(root, PortableAppLayout.ChooseInstallFolder(root, null, "other"));
        var named = Directory.CreateDirectory(Path.Combine(root, "App")).FullName;
        File.WriteAllText(Path.Combine(named, "note.txt"), "");
        Assert.Equal(named + Path.DirectorySeparatorChar,
            PortableAppLayout.ChooseInstallFolder(named + Path.DirectorySeparatorChar, "app", "launcher"));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:")]
    [InlineData("App.")]
    public void Unsafe_folder_names_are_refused(string name)
    {
        File.WriteAllText(Path.Combine(root, "file"), "");
        Assert.Throws<InvalidOperationException>(() => PortableAppLayout.ChooseInstallFolder(root, name, "launcher"));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
