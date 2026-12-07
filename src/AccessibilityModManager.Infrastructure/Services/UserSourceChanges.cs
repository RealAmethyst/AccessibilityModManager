using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Security;
using Serilog;

namespace AccessibilityModManager.Infrastructure.Services;

/// <summary>A checked candidate source and the registry and installs it was checked against.</summary>
public sealed record SourceAddition(SourcePreview Preview, IReadOnlyList<PluginEntry> RegistryPlugins,
    IReadOnlyList<string> InstalledPluginIds);

/// <summary>
/// Adds and removes the user's own sources: the steps every manager front end takes around the
/// confirmation it shows, so each one checks, warns and saves the same way.
/// </summary>
public sealed class UserSourceChanges(HttpClient httpClient, ILogger logger)
{
    /// <summary>Fetches and checks the source. Nothing is saved.</summary>
    public async Task<SourceAddition> PrepareAsync(string address, CancellationToken ct = default)
    {
        var config = await new ConfigService(logger).LoadAsync();
        var registry = (await new PluginRegistryClient(httpClient, logger,
            new RegistrySignatureVerifier(RegistryTrustKey.PublicKeyPem, logger))
            .FetchRegistryAsync(new Uri(config.PluginRegistryUrl), ct)).Value;
        var installed = await new ReceiptStore(logger).InstalledPluginIdsAsync();
        var preview = await new UserSourceAdder(new PluginRepoClient(httpClient, logger), logger)
            .PreviewAsync(address, registry.Plugins, config.UserPluginSources,
                installed, config.KnownPluginAddresses, ct);
        return new SourceAddition(preview, registry.Plugins, installed);
    }

    /// <summary>The notice the user confirms before a source is added.</summary>
    public static string TrustWarning(SourcePreview preview) =>
        $"{preview.DisplayName} offers {preview.GameCount} mods.\n\n" +
        "Anyone can publish a source. This source has not been reviewed by Amethyst. " +
        "If you later install one of its mods, it can put files in game folders and run " +
        "supported setup steps with your user account's permissions. Adding the source " +
        "installs nothing now. Only add it if you trust its author.\n\n" +
        $"Developer: {preview.DisplayName}\nDeveloper id: {preview.PluginId}\n" +
        $"Address: {preview.IndexUrl}";

    /// <summary>
    /// Saves a confirmed source. False when its developer id came into use after the check.
    /// </summary>
    public async Task<bool> CommitAsync(SourceAddition addition)
    {
        var preview = addition.Preview;
        if (!preview.CanAdd) throw new InvalidOperationException(preview.Refusal);
        var committed = false;
        await new ConfigService(logger).UpdateAsync(current =>
        {
            if (CatalogSourceResolver.CanAdd(addition.RegistryPlugins, current.UserPluginSources,
                    addition.InstalledPluginIds, preview.PluginId, preview.IndexUrl,
                    current.KnownPluginAddresses) is not null) return;
            current.UserPluginSources.Add(UserSourceAdder.Accept(preview, DateTimeOffset.UtcNow));
            current.KnownPluginGameIds.Remove(UserPluginSource.AcceptanceKey(preview.PluginId, preview.IndexUrl));
            current.KnownPluginAddresses[preview.PluginId] = preview.IndexUrl;
            committed = true;
        });
        return committed;
    }

    /// <summary>Removes the source. Installed mods stay installed.</summary>
    public Task RemoveAsync(string pluginId) =>
        new ConfigService(logger).UpdateAsync(config =>
            config.UserPluginSources.RemoveAll(item =>
                string.Equals(SafeId.Canonical(item.PluginId), SafeId.Canonical(pluginId),
                    StringComparison.OrdinalIgnoreCase)));
}
