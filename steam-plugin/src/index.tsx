import { ButtonItem, Field, Navigation, PanelSection, PanelSectionRow, Tabs } from "@decky/ui";
import { addEventListener, definePlugin, removeEventListener, routerHook, toaster } from "@decky/api";
import { useEffect, useRef, useState } from "react";
import { FaUniversalAccess } from "react-icons/fa";
import {
  addPendingLaunchOptions, AvailableMod, failureMessage, installMod, InstalledMod, listMods, pendingLaunchOptions,
  PendingLaunchOptions, Release, removePendingLaunchOptions, syncLaunchOptions, uninstallMod, updateMod,
} from "./backend";
import { applyLaunchOptions, isGameRunning, readLaunchOptions, signedInAccountId } from "./steam";
import { ask, choose, pageStyle, tell } from "./dialogs";
import { SettingsTab } from "./settings";
import { SourcesTab } from "./sources";
import { strings } from "./strings";

const ROUTE = "/accessibility-mod-manager";

/**
 * Release notes and descriptions are written in Markdown. Heading and list markers would be read
 * aloud as symbols, so they are dropped; the lines stay as written.
 */
function plainText(markdown: string): string {
  return markdown.replace(/\r\n?/g, "\n").split("\n")
    .map((line) => line.replace(/^\s*#{1,6}\s+/, "").replace(/^\s*[-*+]\s+/, ""))
    .join("\n").trim();
}

function installedRow(mod: InstalledMod): string {
  const update = mod.update;
  const state = update === null ? strings.upToDate
    : update.unavailableReason ? strings.updateInManager(update.version)
    : strings.updateAvailable(update.version);
  return strings.modRow(mod.modName, mod.game, mod.installedVersion, state);
}

/** The reason an available mod cannot be installed from Steam, or null when it can. */
function installBlocker(mod: AvailableMod): string | null {
  return mod.unavailableReason ?? mod.release?.unavailableReason ?? null;
}

/** Mods with something to do first, then by name. */
function ordered<T extends { modName: string }>(mods: T[], actionable: (mod: T) => boolean): T[] {
  return [...mods].sort((a, b) => Number(actionable(b)) - Number(actionable(a)) || a.modName.localeCompare(b.modName));
}

type Settled = { kind: "done" } | { kind: "applied" } | { kind: "kept" } | { kind: "refused"; reason: string };

/**
 * Gives Steam the launch options the manager's setup record calls for, from Steam's value right
 * now. The record is dropped once Steam reports the value back, when there is nothing to apply,
 * or when the manager refuses; any other failure keeps it for the next attempt.
 */
async function settle(item: PendingLaunchOptions): Promise<Settled> {
  const live = await readLaunchOptions(item.appId);
  if (live === null) return { kind: "kept" };
  const result = await syncLaunchOptions(item.pluginId, item.gameId, live, item.after, String(item.appId));
  if (!result.ok) {
    if (!result.refused) return { kind: "kept" };
    await removePendingLaunchOptions(item.pluginId, item.gameId);
    return { kind: "refused", reason: failureMessage(result) };
  }
  if (result.launchOptions === null) {
    await removePendingLaunchOptions(item.pluginId, item.gameId);
    return { kind: "done" };
  }
  // Apply only to the game the record names, and only if Steam's value did not change meanwhile.
  if (result.steamAppId !== String(item.appId) || (await readLaunchOptions(item.appId)) !== live ||
    !(await applyLaunchOptions(item.appId, result.launchOptions)))
    return { kind: "kept" };
  await removePendingLaunchOptions(item.pluginId, item.gameId);
  return { kind: "applied" };
}

/** Finishes hand-offs left from earlier installs and updates. */
async function settlePendingLaunchOptions(report: (message: string) => void) {
  for (const item of await pendingLaunchOptions()) {
    const settled = await settle(item);
    if (settled.kind === "applied") report(strings.launchOptionsRepaired(item.modName));
    else if (settled.kind === "refused") report(strings.launchOptionsRefused(item.modName, settled.reason));
  }
}

/** One install or update the player confirmed. */
interface Change {
  install: boolean;
  pluginId: string;
  gameId: string;
  modName: string;
  game: string;
  steamAppId: string | null;
  release: Release;
}

function ManagerPage() {
  const [tab, setTab] = useState("installed");
  const [mods, setMods] = useState<InstalledMod[] | null>(null);
  const [available, setAvailable] = useState<AvailableMod[]>([]);
  const [fromCache, setFromCache] = useState(false);
  const [channel, setChannelState] = useState<string | null>(null);
  const [listError, setListError] = useState<string | null>(null);
  const [status, setStatus] = useState("");
  const busy = useRef(false);

  /** Runs one change at a time across all tabs; false when another change is still running. */
  const exclusive = async (action: () => Promise<void>): Promise<boolean> => {
    if (busy.current) return false;
    busy.current = true;
    try { await action(); }
    catch (error) {
      console.error("Accessibility Mod Manager action failed", error);
      setStatus(strings.errors.unknown);
    }
    finally { busy.current = false; }
    return true;
  };

  const load = async (keepStatus = false) => {
    if (!keepStatus) setStatus(strings.checking);
    const notes: string[] = [];
    await settlePendingLaunchOptions((message) => notes.push(message));
    const result = await listMods();
    if (result.ok) {
      setMods(result.mods);
      setChannelState(result.channel);
      setAvailable(result.availableMods);
      setFromCache(result.fromCache);
      setListError(null);
      if (notes.length > 0 || !keepStatus) setStatus(notes.join(" "));
    } else {
      setListError(failureMessage(result));
      setStatus([...notes, failureMessage(result)].join(" "));
    }
  };

  useEffect(() => {
    const listener = addEventListener<[text: string]>("progress", (text) => setStatus(text));
    void load();
    return () => { removeEventListener("progress", listener); };
  }, []);

  const failed = (change: Change, reason: string) =>
    setStatus(change.install ? strings.installFailed(change.modName, reason) : strings.updateFailed(change.modName, reason));

  const run = async (change: Change, acceptDependencies: boolean): Promise<void> => {
    const appId = change.steamAppId ? Number(change.steamAppId) : null;
    if (appId !== null && isGameRunning(appId)) {
      setStatus(strings.closeGame(change.game));
      return;
    }
    let account: string | null = null;
    let launchOptions: string | null = null;
    if (change.release.steamLaunchOptions) {
      account = signedInAccountId();
      launchOptions = appId === null ? null : await readLaunchOptions(appId);
      const missing = account === null ? strings.errors.steamAccount
        : launchOptions === null ? strings.errors.launchOptions : null;
      if (missing) {
        failed(change, missing);
        return;
      }
    }
    setStatus(change.install ? strings.installing(change.modName) : strings.updating(change.modName));
    // Recorded before the manager starts: if Steam closes or the panel goes away mid-change, the
    // manager still finishes, and the next Steam start applies the launch options it set up.
    const handOff = change.release.steamLaunchOptions && appId !== null
      ? { pluginId: change.pluginId, gameId: change.gameId, appId, modName: change.modName,
        after: change.install ? "install" as const : "update" as const }
      : null;
    if (handOff) await addPendingLaunchOptions(handOff);
    const result = await (change.install ? installMod : updateMod)(
      change.pluginId, change.gameId, change.release.version, account, launchOptions, acceptDependencies);
    // Even a failed change may have saved its setup record, so the manager's records decide.
    const settled = handOff ? await settle(handOff) : { kind: "done" as const };
    if (!result.ok) {
      if (result.dependencyConfirmation && !acceptDependencies) {
        const items = result.dependencyConfirmation.map((item) => item.id).join(", ");
        if (await ask(strings.dependencyTitle, strings.dependencyBody(change.modName, items),
          strings.installDependenciesButton))
          return run(change, true);
      }
      failed(change, failureMessage(result));
      await load(true);
      return;
    }
    setStatus(settled.kind === "kept" ? strings.launchOptionsPending(change.modName)
      : settled.kind === "refused" ? strings.launchOptionsRefused(change.modName, settled.reason)
      : change.install ? strings.installed(change.modName, result.version)
      : strings.updated(change.modName, result.version));
    await load(true);
  };

  const confirmAndRun = async (change: Change, title: string, body: string, okText: string) => {
    if (busy.current) return;
    if (!(await ask(title, body, okText))) return;
    busy.current = true;
    try { await run(change, false); }
    catch (error) {
      console.error("Accessibility Mod Manager change failed", error);
      failed(change, strings.errors.unknown);
    }
    finally { busy.current = false; }
  };

  /** Removes an installed mod; Steam's launch options are handed back as for an install. */
  const uninstall = async (mod: InstalledMod): Promise<void> => {
    const appId = mod.steamAppId ? Number(mod.steamAppId) : null;
    if (appId !== null && isGameRunning(appId)) {
      setStatus(strings.closeGame(mod.game));
      return;
    }
    let account: string | null = null;
    let launchOptions: string | null = null;
    if (mod.steamLaunchOptions) {
      account = signedInAccountId();
      launchOptions = appId === null ? null : await readLaunchOptions(appId);
      const missing = account === null ? strings.errors.steamAccount
        : launchOptions === null ? strings.errors.launchOptions : null;
      if (missing) {
        setStatus(strings.uninstallFailed(mod.modName, missing));
        return;
      }
    }
    setStatus(strings.uninstalling(mod.modName));
    const handOff = mod.steamLaunchOptions && appId !== null
      ? { pluginId: mod.pluginId, gameId: mod.gameId, appId, modName: mod.modName, after: "uninstall" as const }
      : null;
    if (handOff) await addPendingLaunchOptions(handOff);
    const result = await uninstallMod(mod.pluginId, mod.gameId, account, launchOptions);
    const settled = handOff ? await settle(handOff) : { kind: "done" as const };
    if (!result.ok) setStatus(strings.uninstallFailed(mod.modName, failureMessage(result)));
    else if (settled.kind === "kept") setStatus(strings.uninstallPending(mod.modName));
    else if (settled.kind === "refused") setStatus(strings.launchOptionsRefused(mod.modName, settled.reason));
    else {
      const parts = [strings.uninstalled(mod.modName)];
      if (result.launchOptionsOutcome) parts.push(strings.uninstallOutcome[result.launchOptionsOutcome]);
      if (result.recoveredFiles > 0) parts.push(strings.recoveredFiles);
      setStatus(parts.join(" "));
    }
    await load(true);
  };

  /** An installed mod's choices: update when there is one, and uninstall. */
  const chooseInstalled = async (mod: InstalledMod) => {
    if (busy.current) return;
    const update = mod.update !== null && mod.update.unavailableReason === null ? mod.update : null;
    const canUninstall = mod.uninstallUnavailableReason === null;
    const notes = [mod.update?.unavailableReason, mod.uninstallUnavailableReason].filter((note) => note);
    const actions = [...(update ? [strings.updateTo(update.version)] : []), ...(canUninstall ? [strings.uninstallButton] : [])];
    if (actions.length === 0) {
      await tell(mod.modName, [installedRow(mod), ...notes].join("\n\n"));
      return;
    }
    const picked = await choose(mod.modName, [installedRow(mod), ...notes].join("\n\n"), actions);
    if (picked === null) return;
    if (update && picked === 0) await chooseUpdate(mod, update);
    else if (await ask(strings.uninstallTitle(mod.modName), strings.uninstallBody(mod.modName, mod.game),
      strings.uninstallButton))
      await exclusive(() => uninstall(mod));
  };

  const chooseUpdate = async (mod: InstalledMod, update: Release) => {
    let body = strings.confirmBody(mod.modName, mod.game, mod.installedVersion, update.version);
    if (update.notes) body += "\n\n" + plainText(update.notes);
    await confirmAndRun({ install: false, ...mod, release: update },
      strings.confirmTitle(mod.modName), body, strings.updateButton);
  };

  const chooseInstall = async (mod: AvailableMod) => {
    if (mod.release === null || installBlocker(mod) !== null) return;
    let body = strings.installConfirmBody(mod.modName, mod.release.version, mod.game, mod.author);
    if (mod.description) body += "\n\n" + plainText(mod.description);
    await confirmAndRun({ install: true, ...mod, release: mod.release },
      strings.installConfirmTitle(mod.modName), body, strings.installButton);
  };

  const statusLine = (
    // Present in every tab, so screen readers already track it when the text changes.
    <div role="status" aria-live="polite" style={{ marginBottom: "8px" }}>{status}</div>
  );
  const checkAgain = (
    <ButtonItem layout="below" onClick={() => { if (!busy.current) void load(); }}>{strings.checkAgain}</ButtonItem>
  );

  const installedTab = (
    <div style={pageStyle}>
      {statusLine}
      {fromCache && <Field label={strings.savedCatalog} focusable />}
      {mods !== null && mods.length === 0 && listError === null && <Field label={strings.noMods} focusable />}
      {ordered(mods ?? [], (mod) => mod.update !== null).map((mod) =>
        <ButtonItem key={mod.pluginId + "/" + mod.gameId} layout="below" onClick={() => void chooseInstalled(mod)}>
          {installedRow(mod)}
        </ButtonItem>)}
      {checkAgain}
    </div>
  );

  const availableTab = (
    <div style={pageStyle}>
      {statusLine}
      {fromCache && <Field label={strings.savedCatalog} focusable />}
      {mods !== null && available.length === 0 && listError === null && <Field label={strings.noAvailable} focusable />}
      {ordered(available, (mod) => installBlocker(mod) === null).map((mod) => {
        const blocker = installBlocker(mod);
        const version = mod.release?.version ?? null;
        const key = mod.pluginId + "/" + mod.gameId;
        return blocker === null && version !== null
          ? <ButtonItem key={key} layout="below" onClick={() => void chooseInstall(mod)}>
              {strings.availableRow(mod.modName, mod.game, mod.author, version)}
            </ButtonItem>
          : <Field key={key} label={strings.unavailableRow(mod.modName, mod.game, mod.author, version,
              blocker ?? strings.errors.unknown)} focusable />;
      })}
      {checkAgain}
    </div>
  );

  // Laid out as Decky Loader lays out its own store page: below Steam's header, filling the rest.
  return (
    <div style={{ marginTop: "40px", height: "calc(100% - 40px)", background: "#0005" }}>
      <Tabs activeTab={tab} onShowTab={setTab} tabs={[
        { id: "installed", title: strings.installedTab, content: installedTab },
        { id: "available", title: strings.availableTab, content: availableTab },
        {
          id: "sources", title: strings.sourcesTab,
          content: <SourcesTab statusLine={statusLine} setStatus={setStatus} exclusive={exclusive}
            reloadMods={() => load(true)} />,
        },
        {
          id: "settings", title: strings.settingsTab,
          content: <SettingsTab statusLine={statusLine} setStatus={setStatus} exclusive={exclusive}
            channel={channel} reloadMods={() => load(true)} />,
        },
      ]} />
    </div>
  );
}

/** The Quick Access Menu panel opens the full page. */
function QuickAccessPanel() {
  return (
    <PanelSection>
      <PanelSectionRow>
        <ButtonItem layout="below" onClick={() => {
          Navigation.Navigate(ROUTE);
          Navigation.CloseSideMenus();
        }}>{strings.openManager}</ButtonItem>
      </PanelSectionRow>
    </PanelSection>
  );
}

export default definePlugin(() => {
  // Once per Steam start: finish any launch-option hand-off, then tell the player about updates.
  void (async () => {
    try {
      await settlePendingLaunchOptions((message) => toaster.toast({ title: strings.pluginName, body: message }));
      const result = await listMods();
      const count = result.ok ? result.mods.filter((mod) => mod.update !== null).length : 0;
      if (count > 0) toaster.toast({ title: strings.pluginName, body: strings.updatesAvailable(count) });
    } catch (error) {
      console.error("Accessibility Mod Manager startup check failed", error);
    }
  })();

  routerHook.addRoute(ROUTE, ManagerPage, { exact: true });

  return {
    name: strings.pluginName,
    content: <QuickAccessPanel />,
    icon: <FaUniversalAccess />,
    onDismount() {
      routerHook.removeRoute(ROUTE);
    },
  };
});
