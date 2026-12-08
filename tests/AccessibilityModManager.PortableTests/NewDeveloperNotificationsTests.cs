using AccessibilityModManager.Infrastructure.Services;
using Serilog;

namespace AccessibilityModManager.PortableTests;

public sealed class NewDeveloperNotificationsTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "amm-developers-" + Guid.NewGuid().ToString("N"));
    private readonly ILogger logger = new LoggerConfiguration().CreateLogger();

    private static ObservedRegistry Live(params string[] ids) =>
        new(ids.Select(id => new RegistryDeveloper(id, "Name of " + id)).ToArray(), FromCache: false);

    [Fact]
    public async Task First_live_registry_is_a_silent_baseline_and_a_new_developer_is_announced_once()
    {
        var config = new ConfigService(logger, root);
        var observer = new NewDeveloperNotifications(config);
        Assert.Empty(await observer.ObserveAsync(Live("first", "second")));
        Assert.Equal(["first", "second"], (await config.LoadAsync()).KnownRegistryPluginIds);
        Assert.Equal(["Name of third joined the catalog."], await observer.ObserveAsync(Live("first", "second", "third")));
        Assert.Empty(await observer.ObserveAsync(Live("first", "second", "third")));
        Assert.Empty(await new NewDeveloperNotifications(new ConfigService(logger, root))
            .ObserveAsync(Live("first", "second", "third")));
    }

    [Fact]
    public async Task An_empty_live_registry_is_a_baseline_so_later_developers_are_announced()
    {
        var config = new ConfigService(logger, root);
        var observer = new NewDeveloperNotifications(config);
        Assert.Null((await config.LoadAsync()).KnownRegistryPluginIds);
        Assert.Empty(await observer.ObserveAsync(Live()));
        Assert.Equal(["Name of first joined the catalog."], await observer.ObserveAsync(Live("first")));
    }

    [Fact]
    public async Task A_developer_who_leaves_and_returns_is_not_announced_again()
    {
        var observer = new NewDeveloperNotifications(new ConfigService(logger, root));
        await observer.ObserveAsync(Live("stays", "leaves"));
        Assert.Empty(await observer.ObserveAsync(Live("stays")));
        Assert.Empty(await observer.ObserveAsync(Live("stays", "leaves")));
        Assert.Empty(await observer.ObserveAsync(Live("stays", "LEAVES")));
    }

    [Fact]
    public async Task A_cached_registry_neither_baselines_nor_announces()
    {
        var config = new ConfigService(logger, root);
        var observer = new NewDeveloperNotifications(config);
        Assert.Empty(await observer.ObserveAsync(Live("first") with { FromCache = true }));
        Assert.Null((await config.LoadAsync()).KnownRegistryPluginIds);
        await observer.ObserveAsync(Live("first"));
        Assert.Empty(await observer.ObserveAsync(Live("first", "second") with { FromCache = true }));
        Assert.Equal(["Name of second joined the catalog."], await observer.ObserveAsync(Live("first", "second")));
    }

    [Fact]
    public void Popup_names_what_is_new_and_lists_developers_first()
    {
        Assert.Null(NewDeveloperNotifications.Describe([], []));
        Assert.Equal(("New games", "A just added G."), NewDeveloperNotifications.Describe([], ["A just added G."]));
        Assert.Equal(("New developers", "D joined the catalog."),
            NewDeveloperNotifications.Describe(["D joined the catalog."], []));
        Assert.Equal(("New developers and games", "D joined the catalog." + Environment.NewLine + "A just added G."),
            NewDeveloperNotifications.Describe(["D joined the catalog."], ["A just added G."]));
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
