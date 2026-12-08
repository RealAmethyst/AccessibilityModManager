using System.Security;

namespace AccessibilityModManager.Infrastructure.Security;

/// <summary>
/// The only servers that may receive a patron's Patreon access token. A gate's server URL comes
/// from a plugin index, which any author or user-added source controls, so the index must not be
/// able to choose where the token goes. These are the Accessibility Mods download service's own
/// hosts; they check entitlement themselves and never pass the token on. The list is fixed in the
/// manager rather than configurable, because a setting could be changed to send the token anywhere.
/// </summary>
public static class PatreonDownloadServer
{
    public const string ServiceDescription = "accessibilitymods.com";

    private static readonly string[] Hosts = ["accessibilitymods.com", "downloads.accessibilitymods.com"];

    public static bool IsTrusted(Uri url) =>
        url.IsAbsoluteUri &&
        url.Scheme == Uri.UriSchemeHttps &&
        url.IsDefaultPort &&
        string.IsNullOrEmpty(url.UserInfo) &&
        Hosts.Contains(url.IdnHost, StringComparer.OrdinalIgnoreCase);

    public static bool IsTrusted(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && IsTrusted(uri);

    /// <summary>Throws unless <paramref name="url"/> is one of the download service's own addresses.</summary>
    public static void RequireTrusted(string url)
    {
        if (!IsTrusted(url))
            throw new SecurityException(Describe(url));
    }

    /// <summary>Why a gate's server is refused, naming the host but never a path or query.</summary>
    public static string Describe(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? $"This Patreon release downloads from {uri.Host}. The manager sends your Patreon sign-in only to {ServiceDescription}."
            : $"This Patreon release has an invalid download address. The manager sends your Patreon sign-in only to {ServiceDescription}.";
}
