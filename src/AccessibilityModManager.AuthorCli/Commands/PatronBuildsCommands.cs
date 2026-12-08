using System.CommandLine;
using AccessibilityModManager.AuthorCli.Console;
using AccessibilityModManager.Authoring.Services;
using AccessibilityModManager.Authoring.Workflows;
using Microsoft.Extensions.DependencyInjection;

namespace AccessibilityModManager.AuthorCli.Commands;

/// <summary>
/// Patron builds from private GitHub releases: the service sign-in, catalog proof and repository
/// connection. A game's audience is set with <c>game patron-access</c>, and publication uses
/// <c>release publish --asset-destination github-private</c>.
/// </summary>
public static class PatronBuildsCommands
{
    public static Command Create(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var writer = services.GetRequiredService<OutcomeWriter>();
        var console = services.GetRequiredService<ICliConsole>();
        // Resolved when a command runs, so an invalid staging address affects only these commands.
        IPatronBuildsWorkflow Workflow()
        {
            NoticeServiceOrigin(services, console);
            return services.GetRequiredService<IPatronBuildsWorkflow>();
        }

        var group = new Command("patron-builds",
            "Sign in to the patron builds service, prove catalog control, and connect a private release repository.");

        var status = new Command("status", "Show whether this computer is signed in to the patron builds service.");
        status.SetAction(async (parseResult, cancellationToken) =>
            Complete(writer, parseResult, await Workflow().GetStatusAsync(cancellationToken)));

        var login = new Command("login", "Sign in with GitHub's device flow; prints an address and a code to enter.");
        login.SetAction(async (parseResult, cancellationToken) =>
        {
            if (CatalogCommandSupport.GetDryRun(parseResult))
            {
                NoticeServiceOrigin(services, console);
                return CatalogCommandSupport.Complete(writer, parseResult,
                    CatalogCommandSupport.Success("patronBuildsLoginPreviewed", null,
                        "GitHub sign-in would start; no code was requested and no sign-in was changed."));
            }

            // The address and code are always shown, even with --quiet: signing in needs them.
            return Complete(writer, parseResult, await Workflow().SignInAsync(console.WriteWarning, cancellationToken));
        });

        var logout = new Command("logout", "Remove the saved patron builds sign-in from this computer.");
        logout.SetAction(async (parseResult, cancellationToken) =>
        {
            if (CatalogCommandSupport.GetDryRun(parseResult))
            {
                NoticeServiceOrigin(services, console);
                return CatalogCommandSupport.Complete(writer, parseResult,
                    CatalogCommandSupport.Success("patronBuildsLogoutPreviewed", null,
                        "The saved patron builds sign-in would be removed."));
            }

            return Complete(writer, parseResult, await Workflow().SignOutAsync(cancellationToken));
        });

        var verify = new Command("verify-catalog",
            "Prove you control this project's published catalog by publishing a one-time code in index.json. Requires --yes.");
        verify.SetAction(async (parseResult, cancellationToken) =>
        {
            var resolved = await CatalogCommandSupport.ResolveProjectAsync(
                services.GetRequiredService<AuthorProjectContext>(), parseResult, cancellationToken);
            return Complete(writer, parseResult, await Workflow().VerifyCatalogAsync(
                resolved.ProjectPath,
                CatalogCommandSupport.GetDryRun(parseResult),
                CatalogCommandSupport.GetYes(parseResult),
                console.WriteStatus,
                cancellationToken));
        });

        var connect = new Command("connect",
            "Connect a private GitHub repository for patron builds. Run it again after installing the app.");
        var repo = new Option<string>("--repo")
        {
            Description = "Private GitHub repository in owner/name form.",
            Required = true
        };
        connect.Options.Add(repo);
        connect.SetAction(async (parseResult, cancellationToken) =>
            Complete(writer, parseResult, await Workflow().ConnectRepositoryAsync(
                parseResult.GetValue(repo)!,
                CatalogCommandSupport.GetDryRun(parseResult),
                console.WriteWarning,
                cancellationToken)));

        group.Subcommands.Add(status);
        group.Subcommands.Add(login);
        group.Subcommands.Add(logout);
        group.Subcommands.Add(verify);
        group.Subcommands.Add(connect);
        return group;
    }

    /// <summary>
    /// Says so whenever a service other than the default is in use, so a staging setting left in
    /// the environment is never silent.
    /// </summary>
    internal static void NoticeServiceOrigin(IServiceProvider services, ICliConsole console)
    {
        Uri origin;
        try
        {
            origin = services.GetRequiredService<PatronBuildsClient>().BaseAddress;
        }
        catch (InvalidOperationException ex)
        {
            throw CatalogCommandSupport.Validation(ex.Message);
        }

        if (origin != PatronServerEndpoint.Default)
            console.WriteWarning($"Using the patron builds service at {origin.GetLeftPart(UriPartial.Authority)}, not the default service.");
    }

    internal static int Complete<T>(OutcomeWriter writer, ParseResult parseResult, WorkflowResult<T> result)
    {
        // Written directly rather than thrown, so a pending result keeps its value, such as the
        // installation address, in JSON output.
        writer.Write(result, CatalogCommandSupport.GetJson(parseResult));
        return (int)ExitCodes.From(result.ErrorKind);
    }
}
