using System.Text.Json;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Security;

namespace AccessibilityModManager.Infrastructure.Services;

/// <summary>
/// What one pass over an index found: trust violations (the manager refuses the whole index),
/// and releases that are merely unobtainable (the manager drops them one by one; an author must
/// fix them). <see cref="Index"/> is the CLEANED index — unobtainable releases already removed.
/// </summary>
public sealed record IndexValidationReport(
    PluginRepoIndex Index,
    IReadOnlyList<string> TrustErrors,
    IReadOnlyList<string> UnobtainableReleases)
{
    /// <summary>
    /// Faults an AUTHOR must fix that a reader deliberately tolerates.
    ///
    /// <para>A third severity exists because the other two are both wrong for this class of problem.
    /// A trust error refuses the whole index, and applying that to something already published would
    /// blank every user's catalog the moment a manager tightened — the constraint this project
    /// records as "manager-side validation may only be tightened behind a scheme bump". Dropping the
    /// item silently, the way an unobtainable release is dropped, would hide the fault from the one
    /// person who can fix it.</para>
    ///
    /// <para>So: the AuthorTool refuses to publish these, and a manager reading an index that already
    /// contains one still shows the catalog. Where the fault actually bites — installing a game whose
    /// dependency list is ambiguous — the engine refuses with a message naming it.</para>
    /// </summary>
    public IReadOnlyList<string> AuthoringProblems { get; init; } = [];

    /// <summary>
    /// Everything that must stop a PUBLISH — all three severities, because the author is the one
    /// person who can fix any of them.
    ///
    /// <para>It lives here rather than being assembled at the call site so that "which severities
    /// block publishing" is one decision with one test. Composed in the AuthorTool's view model it
    /// was a line nothing could reach: dropping a severity from it left every test passing.</para>
    /// </summary>
    public IReadOnlyList<string> PublishBlockers =>
        [.. TrustErrors, .. UnobtainableReleases, .. AuthoringProblems];
}

/// <summary>
/// THE index validation — one implementation shared by the manager's fetch path and the
/// AuthorTool's checks, so what the author's green tick approves is exactly what every user's
/// manager will accept (audit finding 38: the old author-side check validated almost nothing).
/// Two severities by design: identity spoofing and non-https URLs are TRUST errors (nothing in
/// the index can be believed); an unobtainable release (a Patreon gate with no server and no
/// numeric post, or no package source at all) is an authoring mistake that costs that release
/// only.
/// </summary>
public static class PluginIndexValidation
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>
    /// Deserializes and validates <paramref name="json"/> as the index for the plugin the signed
    /// registry names <paramref name="pluginId"/>. Throws only on JSON that doesn't parse at all
    /// (<see cref="JsonException"/>) or deserializes to null (<see cref="InvalidOperationException"/>);
    /// every other problem lands in the report.
    /// </summary>
    public static IndexValidationReport Validate(string pluginId, string json)
    {
        var index = JsonSerializer.Deserialize<PluginRepoIndex>(json, JsonOptions)
            ?? throw new InvalidOperationException($"Repo index for plugin '{pluginId}' deserialized to null");

        var trustErrors = new List<string>();
        var unobtainable = new List<string>();
        var authoring = new List<string>();

        // Identity binding: the unsigned index must declare exactly the identity the SIGNED
        // registry entry promised — including case. Case-insensitive acceptance would let two
        // spellings of one id flow into receipts and refcounts, whose comparisons are exact.
        if (!string.Equals(index.PluginId, pluginId, StringComparison.Ordinal))
        {
            trustErrors.Add(
                $"Plugin index identity mismatch: the registry entry '{pluginId}' served an index claiming " +
                $"to be '{index.PluginId}' (ids must match exactly, including case). Refusing it.");
        }

        // Ids become folder names — they must be safe single segments (no separators, no '..').
        foreach (var game in index.Games)
        {
            CollectIdError(trustErrors, game.GameId, $"plugin '{pluginId}' game id");
            if (game.LinuxSteamAppId is { } linuxSteamId &&
                (string.IsNullOrWhiteSpace(linuxSteamId) || !linuxSteamId.All(char.IsAsciiDigit)))
                authoring.Add($"Game '{game.GameId}' has an invalid Linux Steam App ID. Use digits only or leave it empty.");
            foreach (var dep in game.Dependencies)
            {
                CollectIdError(trustErrors, dep.Id, $"plugin '{pluginId}' dependency id");
                try { DependencyTargeting.Validate(dep); }
                catch (InvalidOperationException ex) { authoring.Add(ex.Message); }
            }

            // One id, one dependency. Installing the same thing into two places is legitimate —
            // Pokemon TCG Live needs MelonLoader beside both the game and its updater, which are
            // separate executables in separate folders — but the two entries cannot share a NAME.
            // The id keys the refcount receipt and the post-install re-check, which looks up the
            // first entry with that id whichever one was just installed, so the second is
            // unreachable. Live, that made every install of the TCG mod fail while blaming a check
            // rule that was correct.
            //
            // Compared case-insensitively because dependency ids become folder and receipt names on
            // Windows, where two spellings are one thing.
            foreach (var duplicate in game.Dependencies
                         .GroupBy(d => d.Id, StringComparer.OrdinalIgnoreCase)
                         .Where(g => g.Count() > 1)
                         .Select(g => g.Key))
            {
                authoring.Add(
                    $"Game '{game.GameId}' uses the dependency name '{duplicate}' for more than one entry. " +
                    "Only the first can ever be installed or checked. If the same thing needs installing " +
                    "in two places, give each entry its own id and a check path matching where it goes.");
            }
        }

        foreach (var (gameId, releases) in index.ReleasesByGameId)
        {
            CollectIdError(trustErrors, gameId, $"plugin '{pluginId}' release game id");
            var dropped = new List<ModRelease>();
            foreach (var release in releases)
            {
                try
                {
                    ReleaseTarget.Normalize(release.TargetPlatform);
                    ReleasePackages.Validate(release);
                }
                catch (InvalidOperationException ex)
                {
                    unobtainable.Add(
                        $"Release {pluginId}/{gameId}/{release.Version} has invalid package settings: {ex.Message}");
                    dropped.Add(release);
                    continue;
                }
                if (!string.Equals(release.PluginId, pluginId, StringComparison.Ordinal))
                {
                    trustErrors.Add(
                        $"Release {gameId}/{release.Version} in plugin '{pluginId}' claims plugin id " +
                        $"'{release.PluginId}' (ids must match exactly, including case). Refusing the index.");
                }
                if (!string.Equals(release.GameId, gameId, StringComparison.Ordinal))
                {
                    trustErrors.Add(
                        $"Release {release.Version} filed under game '{gameId}' in plugin '{pluginId}' claims " +
                        $"game id '{release.GameId}' (ids must match exactly, including case). Refusing the index.");
                }

                // A Patreon gate is validated whenever it is PRESENT — the install flow treats
                // any non-null gate as gated, even alongside a packageUrl, so a gate must be
                // usable: an https author server, or a numeric post id for the manual browser
                // path. A gate with neither would send users to a picker with nothing to pick.
                if (release.Patreon is not null)
                {
                    var hasServer = !string.IsNullOrWhiteSpace(release.Patreon.ServerUrl);
                    if (hasServer)
                        CollectHttpsError(trustErrors, release.Patreon.ServerUrl!,
                            $"plugin '{pluginId}' game '{gameId}' Patreon server URL");

                    // A gated download sends the patron's Patreon token, so its server must be the
                    // download service. A gated Linux package's URL becomes its server URL
                    // (ReleasePackages.ForPlatform), so it is held to the same rule. Only this
                    // release is lost: the rest of the index is still trustworthy.
                    var foreignServer = new[] { release.Patreon.ServerUrl, release.LinuxPackage?.PackageUrl?.AbsoluteUri }
                        .FirstOrDefault(url => !string.IsNullOrWhiteSpace(url) &&
                                               Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                                               uri.Scheme == Uri.UriSchemeHttps &&
                                               !PatreonDownloadServer.IsTrusted(uri));
                    if (foreignServer is not null)
                    {
                        unobtainable.Add(
                            $"Release {pluginId}/{gameId}/{release.Version}: " + PatreonDownloadServer.Describe(foreignServer));
                        dropped.Add(release);
                        continue;
                    }
                    var hasPost = !string.IsNullOrWhiteSpace(release.Patreon.PostId) &&
                                  release.Patreon.PostId!.All(char.IsAsciiDigit);
                    if (!hasServer && !hasPost)
                    {
                        unobtainable.Add(
                            $"Release {pluginId}/{gameId}/{release.Version} is Patreon-gated but has neither a " +
                            "server URL nor a numeric post id — no user could obtain the file.");
                        dropped.Add(release);
                        continue;
                    }
                }

                // The SHA256 is a hard gate at install time: the manager computes a 64-character
                // lowercase hex digest and compares it exactly. A release whose recorded hash
                // isn't even that SHAPE can never install — the user downloads the whole package
                // only to be turned away — so it's unobtainable in the same sense as a missing
                // URL, and it goes the same way: dropped per release here, fatal for an author.
                if (!IsSha256Shaped(release.Sha256))
                {
                    unobtainable.Add(
                        $"Release {pluginId}/{gameId}/{release.Version} has sha256 '{release.Sha256}', which " +
                        "isn't a 64-character hex fingerprint — no download could ever match it.");
                    dropped.Add(release);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(release.Version) || string.IsNullOrWhiteSpace(release.Channel))
                {
                    unobtainable.Add(
                        $"A release under {pluginId}/{gameId} has no version or no channel — the manager " +
                        "can't offer or record it.");
                    dropped.Add(release);
                    continue;
                }

                if (release.PackageUrl is null)
                {
                    if (release.Patreon is null)
                    {
                        unobtainable.Add(
                            $"Release {pluginId}/{gameId}/{release.Version} has neither a public packageUrl " +
                            "nor a Patreon gate — no user could obtain the file.");
                        dropped.Add(release);
                    }
                    continue;
                }
                CollectHttpsError(trustErrors, release.PackageUrl,
                    $"plugin '{pluginId}' game '{gameId}' package URL");
            }

            foreach (var release in dropped)
                releases.Remove(release);
        }

        return new IndexValidationReport(index, trustErrors, unobtainable)
        {
            AuthoringProblems = authoring
        };
    }

    /// <summary>
    /// Exactly what <c>Convert.ToHexStringLower(SHA256…)</c> produces, which is what every hash
    /// comparison in the engine is against. Case is tolerated here — the comparisons are
    /// case-insensitive — but length and alphabet are not.
    /// </summary>
    private static bool IsSha256Shaped(string? sha256) =>
        sha256 is { Length: 64 } && sha256.All(char.IsAsciiHexDigit);

    private static void CollectIdError(List<string> errors, string? id, string description)
    {
        try { PathSafety.EnsureSafeId(id, description); }
        catch (InvalidOperationException ex) { errors.Add(ex.Message); }
    }

    private static void CollectHttpsError(List<string> errors, string url, string description)
    {
        try { UrlValidator.RequireHttps(url, description); }
        catch (Exception ex) { errors.Add(ex.Message); }
    }

    private static void CollectHttpsError(List<string> errors, Uri url, string description)
    {
        try { UrlValidator.RequireHttps(url, description); }
        catch (Exception ex) { errors.Add(ex.Message); }
    }
}
