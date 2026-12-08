# Patron builds from private GitHub releases

Patron builds let your patrons install a build straight from the manager while the ZIP stays in your own private GitHub repository. When a player installs one, the manager asks the Accessibility Mods download service. The service checks the player's current Patreon membership on every download, then sends the manager to GitHub's short-lived download address for that one file.

The service keeps records only. It never stores your packages, and it never receives your GitHub CLI credentials: uploads use your own `gh` session.

## What you need

- A catalog published with the CLI. See [the publishing walkthrough](publishing.md).
- A private GitHub repository for the builds. It needs at least one commit, such as a README, because GitHub cannot create a release in an empty repository.
- Write access to that repository, and GitHub CLI signed in with `gh auth login`.
- A Patreon creator campaign. Sign in with `amm-author patreon login`.

Players need manager 2.0.14 or later, which asks Patreon for the memberships permission. Players who signed in with an older manager are asked to sign out of Patreon and sign in again the first time they install one of your patron builds. See [Players' Patreon sign-in](patreon.md#players-patreon-sign-in).

## 1. Sign in to the patron builds service

```sh
amm-author patron-builds login
```

The command prints an address and a code. Open the address in a browser on any device, enter the code, and approve the Accessibility Mods patron builds app. The CLI also tries to open the address for you. It never asks you to paste a token.

The sign-in lasts 8 hours. After that, run `patron-builds login` again. The CLI stores it with the same protection as your Patreon sign-in: Windows data protection for your user account, or the Secret Service password store on Linux.

- `amm-author patron-builds status` shows whether you are signed in and until when.
- `amm-author patron-builds logout` removes the sign-in from this computer. To revoke it on GitHub as well, open GitHub settings, Applications, Authorized GitHub Apps.

## 2. Prove you control the catalog

```sh
amm-author patron-builds verify-catalog --project ./catalog --dry-run
amm-author patron-builds verify-catalog --project ./catalog --yes
```

The service gives you a one-time code. The CLI adds it to `index.json` as `patronBuildsVerification` and publishes the catalog the same way `index publish` does. Then it asks the service to read the catalog and check the code.

- The catalog address is the raw `index.json` on the branch you publish from. It is the same address managers read. If you move the catalog to another repository or branch, prove control again.
- This publishes your current local catalog, including any edits you have not published yet. Review the dry run first.
- GitHub can keep serving the previous copy for several minutes. The CLI checks again every 20 seconds for up to 6 minutes. If the code is still not seen, run the same command again. Within the code's 60 minutes it checks again without publishing a new code.
- The next catalog publication from the CLI removes the `patronBuildsVerification` field. The service keeps the verification, so nothing needs to be done about it. Managers ignore the field meanwhile.

## 3. Install the app and connect the repository

```sh
amm-author patron-builds connect --repo YOUR-NAME/example-game-patrons
```

The CLI first checks with GitHub CLI that the repository exists and is private. A public repository, or an organization repository with internal visibility, is refused, and nothing is sent to the service.

If the app is not installed on the repository yet, the command prints an installation address with your account and that repository already selected, and tries to open it. On GitHub, choose "Only select repositories" and keep only this repository. Then run the same `connect` command again. It is safe to repeat: an already connected repository stays connected.

The app asks only for read access to repository contents.

## 4. Choose who can download

```sh
amm-author patreon tiers
amm-author game patron-access example-game --repo YOUR-NAME/example-game-patrons --tier-id 1234567 --tier-id 7654321 --project ./catalog
```

List every tier that should have access; tier ids are not ordered by price. The CLI checks the ids against your campaign and shows each tier's name.

Your Patreon creator sign-in is sent to the service for this call only, so the service can confirm that the campaign and tiers are yours. The CLI remembers the private repository for the game. It is kept separate from the public repository set with `game repo`.

- `amm-author game patron-access example-game` shows the current repository and tiers.
- Changing the tiers affects builds you publish afterwards. Builds already published keep the tiers they were registered with.
- If another author of the same catalog set the game's access, prove control of the catalog again before replacing it.

## 5. Publish a patron build

```sh
amm-author release publish --game example-game --version 1.0.0 --channel beta --zip ./packages/example-game-1.0.0.zip --asset-destination github-private --project ./catalog --dry-run
amm-author release publish --game example-game --version 1.0.0 --channel beta --zip ./packages/example-game-1.0.0.zip --asset-destination github-private --project ./catalog --yes
```

The dry run shows the repository, release tag, asset names, the tiers that will have access, and the catalog changes. It uploads and registers nothing.

Publishing then does this, in order:

1. Validates the package the same way as a public release.
2. Checks the game's patron access and that its repository is connected and private. If anything is missing, it stops before uploading. A patron build is never uploaded publicly.
3. Uploads the ZIP to a published release in the private repository. The tag is `GAME-ID--CHANNEL--vVERSION`, and the asset is `GAME-ID--CHANNEL--vVERSION--PLATFORM.zip`, joined with double dashes. The game id, channel and version may not contain a double dash or start or end with a dash, so two games or two channels with the same version always get different names. Public releases keep their `vVERSION` tags.
4. Registers the upload with the service, which reads it back and checks its size and SHA-256.
5. Records the release in the catalog without a public download address. Its Patreon gate holds your campaign, the tiers, and the service address for this build. Then it publishes the catalog as usual.

Without `--repo`, the repository in the game's patron access is used. A `--repo` that differs from it is refused. `--asset-name` and `--patreon-gate` are refused, because the name and gate come from the steps above.

### Separate Linux package

Add `--linux-zip PATH` to publish a separate native Linux, Proton, or XIVLauncher package with the same version and audience. The main package must target Windows, or Windows and Linux together. Each package is uploaded and registered on its own.

### Retrying and replacing

The result lists `completedPhases`: `packageValidated`, `patronAccessConfirmed`, `privateAssetUploaded`, `patronAssetRegistered`, then the usual catalog phases. If a later step fails, run the same command again. An identical package already in the release is reused, and the service returns the same registration, so nothing is uploaded twice.

If a release creation was interrupted, GitHub can be left with an unpublished draft for the tag. The CLI stops and asks you to delete that draft on the repository's Releases page before running the command again, rather than creating a second one.

A registered version cannot be replaced. To change a build, publish a new version. Do not delete or replace assets of published builds, and do not make the repository public. The service stops serving a build whose asset changed or disappeared, and every build in a repository that became public.

## Test before announcing

Use an entitled Patreon account to check that the build appears and installs. Check that an account without one of the tiers is refused. A creator's own view is not a substitute for testing a patron's experience.

## Testing against another service

Service maintainers can point the CLI at a staging service by setting `AMM_PATRON_SERVER_URL` to its HTTPS origin, such as `https://staging.example.com`. Only an HTTPS origin without a path is accepted. Every patron builds command then says which service it is using. A sign-in belongs to the service it was made for, so switching services means running `patron-builds login` again; a token is never sent to a different service. The manager sends Patreon sign-ins only to `accessibilitymods.com` and `downloads.accessibilitymods.com`, so the CLI refuses to publish a catalog whose builds point anywhere else.
