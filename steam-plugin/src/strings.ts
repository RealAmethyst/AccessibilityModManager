// Every piece of wording this plugin shows or a screen reader speaks. Messages that come from the
// manager itself (refusal reasons, progress, errors) are passed through as the manager wrote them.

export const strings = {
  pluginName: "Accessibility Mod Manager",
  checking: "Checking for mods and updates.",
  openManager: "Open mod manager",
  installedTab: "Installed",
  availableTab: "Available",
  sourcesTab: "Sources",
  settingsTab: "Settings",
  noMods: "No mods are installed.",
  noAvailable: "Every mod in the catalog is installed.",
  checkAgain: "Check again",
  savedCatalog: "The catalog could not be reached. Showing saved information.",
  updateButton: "Update",
  installButton: "Install",
  cancelButton: "Cancel",
  installDependenciesButton: "Install dependencies",
  closeButton: "Close",

  modRow: (modName: string, game: string, installed: string, state: string) =>
    `${modName}, ${game}, version ${installed}, ${state}`,
  upToDate: "up to date",
  updateAvailable: (version: string) => `update to version ${version} available`,
  updateInManager: (version: string) => `version ${version} available in the Accessibility Mod Manager`,

  availableRow: (modName: string, game: string, author: string, version: string) =>
    `${modName}, ${game}, by ${author}, version ${version}`,
  unavailableRow: (modName: string, game: string, author: string, version: string | null, reason: string) =>
    `${modName}, ${game}, by ${author}${version === null ? "" : `, version ${version}`}. ${reason}`,

  confirmTitle: (modName: string) => `Update ${modName}?`,
  confirmBody: (modName: string, game: string, from: string, to: string) =>
    `${modName} for ${game}, from version ${from} to version ${to}.`,
  installConfirmTitle: (modName: string) => `Install ${modName}?`,
  installConfirmBody: (modName: string, version: string, game: string, author: string) =>
    `${modName} version ${version} for ${game}, by ${author}.`,
  unavailableTitle: (modName: string) => `${modName} update`,
  dependencyTitle: "Install dependencies?",
  dependencyBody: (modName: string, items: string) =>
    `${modName} needs these first: ${items}. Each download's SHA-256 is checked before it is used.`,

  updating: (modName: string) => `Updating ${modName}.`,
  updated: (modName: string, version: string) => `${modName} updated to version ${version}.`,
  updateFailed: (modName: string, reason: string) => `${modName} was not updated. ${reason}`,
  updateTo: (version: string) => `Update to version ${version}`,
  uninstallButton: "Uninstall",
  uninstallTitle: (modName: string) => `Uninstall ${modName}?`,
  uninstallBody: (modName: string, game: string) =>
    `${modName} will be removed from ${game}. Game files the mod replaced are restored.`,
  uninstalling: (modName: string) => `Uninstalling ${modName}.`,
  uninstalled: (modName: string) => `${modName} uninstalled.`,
  uninstallFailed: (modName: string, reason: string) => `${modName} was not uninstalled. ${reason}`,
  uninstallPending: (modName: string) =>
    `${modName} was uninstalled, but Steam did not take back the game's launch options. ` +
    "They will be fixed the next time Steam starts or this panel opens.",
  // What happened to the game's Steam launch options, worded as in the manager.
  uninstallOutcome: {
    restored: "The previous Steam launch option was restored.",
    managerTextRemoved: "The mod's part of the Steam launch option was removed and your own options were kept.",
    leftUnchanged: "The Steam launch option had already been changed, so it was left as it is.",
    manualFixNeeded: "The game's Steam launch option still names the mod launcher. " +
      "Remove that text in the game's Steam properties before playing.",
  } as Record<string, string>,
  recoveredFiles: "Settings files the mod changed were saved in the manager's recovery folder.",
  installing: (modName: string) => `Installing ${modName}.`,
  installed: (modName: string, version: string) => `${modName} version ${version} installed.`,
  installFailed: (modName: string, reason: string) => `${modName} was not installed. ${reason}`,
  closeGame: (game: string) => `Close ${game} before changing its mods.`,
  launchOptionsPending: (modName: string) =>
    `${modName} is in place, but Steam did not take its new launch options. ` +
    "They will be applied the next time Steam starts or this panel opens.",
  launchOptionsRepaired: (modName: string) => `Steam launch options for ${modName} applied.`,
  launchOptionsRefused: (modName: string, reason: string) =>
    `Steam launch options for ${modName} could not be applied. ${reason}`,
  updatesAvailable: (count: number) => (count === 1 ? "1 mod update available." : `${count} mod updates available.`),

  // Sources, worded as the manager's Sources list and dialogs.
  sourceRow: (name: string, added: boolean, gitHubLogin: string | null, gameCount: number | null, host: string) =>
    `${name}, ${added ? "added" : "not added"}` +
    (gitHubLogin === null ? `, from ${host}` : `, GitHub ${gitHubLogin}, ${gameCount ?? 0} games`),
  noSources: "No sources are currently listed.",
  directoryUnavailable: (reason: string) =>
    `Could not load available sources. Showing sources you already added. ${reason}`,
  addSourceTitle: "Add a source you trust?",
  addSourceButton: "I understand, add source",
  sourceAdded: (name: string) => `Added ${name}.`,
  sourceNotAdded: "Cancelled. Nothing was added.",
  removeSourceTitle: "Remove source",
  removeSourceBody: (name: string) =>
    `Remove ${name}? Installed mods remain installed and can still be uninstalled. ` +
    "This stops new installs and updates from that source.",
  removeSourceButton: "Remove source",
  sourceRemoved: (name: string) => `Removed ${name}. Mods you already installed are still installed.`,
  sourceKept: (name: string) => `${name} was kept. Nothing was removed.`,
  sourceFailed: (reason: string) => `That source was not changed. ${reason}`,

  // Settings, worded as the manager's Settings page.
  betaReleases: "Beta releases",
  betaReleasesDescription: "When off, the stable channel is used.",
  channelSaved: (beta: boolean) => (beta ? "Beta releases are now used." : "Stable releases are now used."),
  patreonHeading: "Patreon",
  patreonSignedOut: "Not signed in. Sign in to see Patreon-gated releases.",
  patreonSignedIn: (name: string | null, sessionOnly: boolean) =>
    `Signed in as ${name ?? "your Patreon account"}.` +
    (sessionOnly ? " This sign-in lasts until you log out of Linux because the password store is unavailable." : ""),
  patreonUnavailable: "The desktop password store could not be reached, so Patreon is unavailable here.",
  patreonSignIn: "Sign in to Patreon",
  patreonSignOut: "Sign out of Patreon",
  patreonRefresh: "Refresh Patreon status",
  patreonOpening: "Opening Patreon sign-in in Steam's browser. Sign in there, then go back to this page.",
  patreonSignedInNow: (name: string | null) => `Signed in to Patreon as ${name ?? "your Patreon account"}.`,
  patreonNotConfirmed: "Patreon could not confirm this account. Please sign in again.",
  patreonSignedOutNow: "Signed out of Patreon.",
  patreonRefreshed: "Patreon status refreshed.",
  patreonExpired: "Patreon session expired. Sign in again.",

  errors: {
    managerMissing: "The Accessibility Mod Manager is not installed. Install it, then try again.",
    noResult: "The Accessibility Mod Manager stopped without an answer. Its log has the details.",
    protocol: "This panel needs another version of the Accessibility Mod Manager. Update the manager and this plugin.",
    steamAccount: "Steam did not report the signed-in account.",
    launchOptions: "Steam did not report this game's launch options.",
    unknown: "Something went wrong. The plugin's log has the details.",
  } as Record<string, string>,
};
