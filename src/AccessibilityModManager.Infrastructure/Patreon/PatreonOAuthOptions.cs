namespace AccessibilityModManager.Infrastructure.Patreon;

/// <summary>
/// Per-app OAuth configuration. The manager and the AuthorTool both use the same
/// <see cref="PatreonClient"/> code paths but with different client IDs / scopes / loopback
/// ports — keeping them as a config struct lets each project plug in its own values without
/// duplicating the protocol code.
/// </summary>
public sealed record PatreonOAuthOptions(
    string ClientId,
    int LoopbackPort,
    IReadOnlyList<string> Scopes)
{
    /// <summary>The exact redirect URI we register on Patreon and pass on every authorize request.</summary>
    public string RedirectUri => $"http://127.0.0.1:{LoopbackPort}/callback";
}

/// <summary>
/// Constants for the two Patreon OAuth apps registered for this project. See
/// PATREON_OAUTH_REGISTRATION.md for the registration walkthrough.
/// </summary>
public static class PatreonAppRegistry
{
    /// <summary>
    /// Manager (patron-side) sign-in. Reads tier membership AND the user's own campaign list
    /// so the manager can detect when the signed-in user is the creator of a gated release's
    /// campaign — that triggers the local-file install path instead of trying to download
    /// (Patreon returns no URL to creators viewing their own paid posts).
    /// </summary>
    /// <para>
    /// <c>identity.memberships</c> makes Patreon report the user's memberships in every campaign.
    /// Without it, Patreon reports only the membership in the campaign that owns this client, and
    /// no other creator's gate could ever be confirmed.
    /// </para>
    public static readonly PatreonOAuthOptions Manager = new(
        ClientId: "z1RFuf723vUD-8o3crPxNOmxQqNBV0Hvp80neWGHHQPqlBEjC_T1evXyeEeCZc2x",
        LoopbackPort: 53682,
        Scopes: new[] { "identity", "identity[email]", "campaigns", MembershipsScope });

    /// <summary>The scope that lets Patreon report memberships in other creators' campaigns.</summary>
    public const string MembershipsScope = "identity.memberships";

    /// <summary>
    /// The campaign that owns the manager's client. A session authorized without
    /// <see cref="MembershipsScope"/> still sees its membership in this campaign, so its gates are
    /// decided as before; only other campaigns need the session to sign in again. Every
    /// first-party gate in the published catalog names this campaign, and those gates have worked
    /// for patrons with the older scope set.
    /// </summary>
    public const string ManagerClientCampaignId = "15651313";

    /// <summary>
    /// AuthorTool (creator-side) sign-in. Identity + campaigns so the tool can fetch the
    /// author's own tier list, plus <c>campaigns.posts</c> so it can read a post by id when
    /// the author pastes a URL during release validation. Bare <c>campaigns</c> is
    /// insufficient — Patreon's v2 API rejects <c>/posts/{id}</c> without the dotted child
    /// scope.
    /// </summary>
    public static readonly PatreonOAuthOptions Author = new(
        ClientId: "xsYebNVhUQpzifnzKp7zLbChbYRY5fRbGM2Fr2JzByLVorIHNvqe4ap9rAApfZTP",
        LoopbackPort: 53683,
        Scopes: new[] { "identity", "identity[email]", "campaigns", "campaigns.posts" });
}
