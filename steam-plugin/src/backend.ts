import { callable } from "@decky/api";
import { strings } from "./strings";

// Shapes of the manager's headless results (protocol 1). The Python backend passes them through,
// or returns { ok: false, errorCode } when it cannot run the manager.

export interface Release {
  version: string;
  target: string;
  targetName: string;
  /** True when the game's Steam launch options change, so Steam must supply and apply them. */
  steamLaunchOptions: boolean;
  notes: string | null;
  changelogUrl: string | null;
  unavailableReason: string | null;
}

export interface InstalledMod {
  pluginId: string;
  gameId: string;
  modName: string;
  author: string;
  game: string;
  steamAppId: string | null;
  installedVersion: string;
  installedTarget: string;
  /** True when the installed setup lives in the game's Steam launch options. */
  steamLaunchOptions: boolean;
  uninstallUnavailableReason: string | null;
  update: Release | null;
}

export interface AvailableMod {
  pluginId: string;
  gameId: string;
  modName: string;
  author: string;
  game: string;
  steamAppId: string | null;
  description: string | null;
  release: Release | null;
  /** Set when there is no release to install at all. */
  unavailableReason: string | null;
}

interface Failure {
  ok: false;
  error?: string;
  errorCode?: string;
  /** Set by sync-launch-options when its answer is final rather than worth retrying. */
  refused?: boolean;
  dependencyConfirmation?: { id: string; kind: string; downloadUrl: string }[];
  manualDependency?: { id: string; downloadUrl: string };
}

export type ListResult =
  { ok: true; channel: string; fromCache: boolean; mods: InstalledMod[]; availableMods: AvailableMod[] } | Failure;

export interface Source {
  pluginId: string;
  displayName: string;
  indexUrl: string;
  added: boolean;
  /** Null for a saved source that is no longer in the public directory. */
  gitHubLogin: string | null;
  gameCount: number | null;
  host: string;
}

export type SourcesResult = { ok: true; directoryError: string | null; sources: Source[] } | Failure;
export type SourcePreview = { ok: true; pluginId: string; displayName: string; warning: string } | Failure;
export type SimpleResult = { ok: true; displayName?: string } | Failure;
export type PatreonResult = {
  ok: true;
  sessionAvailable: boolean;
  signedIn: boolean;
  name: string | null;
  sessionOnly: boolean;
  confirmed: boolean | null;
} | Failure;
export type ChangeResult = { ok: true; version: string; launchOptions: string | null } | Failure;
export type UninstallResult = {
  ok: true;
  launchOptionsOutcome: "restored" | "managerTextRemoved" | "leftUnchanged" | "manualFixNeeded" | null;
  recoveredFiles: number;
} | Failure;
export type SyncResult =
  { ok: true; version: string | null; steamAppId: string | null; launchOptions: string | null } | Failure;

export interface PendingLaunchOptions {
  pluginId: string;
  gameId: string;
  appId: number;
  modName: string;
  /** The change the hand-off follows. */
  after: "install" | "update" | "uninstall";
}

type ChangeArgs = [pluginId: string, gameId: string, version: string, steamAccount: string | null,
  launchOptions: string | null, acceptDependencies: boolean];

export const listMods = callable<[], ListResult>("list_mods");
export const installMod = callable<ChangeArgs, ChangeResult>("install");
export const updateMod = callable<ChangeArgs, ChangeResult>("update");
export const uninstallMod = callable<
  [pluginId: string, gameId: string, steamAccount: string | null, launchOptions: string | null], UninstallResult>(
  "uninstall");
export const syncLaunchOptions = callable<
  [pluginId: string, gameId: string, launchOptions: string, after: "install" | "update" | "uninstall", appId: string],
  SyncResult>(
  "sync_launch_options");
export const pendingLaunchOptions = callable<[], PendingLaunchOptions[]>("pending_launch_options");
export const addPendingLaunchOptions = callable<[item: PendingLaunchOptions], void>("add_pending_launch_options");
export const removePendingLaunchOptions = callable<[pluginId: string, gameId: string], void>(
  "remove_pending_launch_options");

export const listSources = callable<[], SourcesResult>("list_sources");
export const previewSource = callable<[url: string], SourcePreview>("preview_source");
export const addSource = callable<[url: string, pluginId: string], SimpleResult>("add_source");
export const removeSource = callable<[pluginId: string], SimpleResult>("remove_source");
export const setChannel = callable<[channel: "stable" | "beta"], SimpleResult>("set_channel");
export const patreon = callable<[action: "status" | "sign-in" | "sign-out" | "refresh"], PatreonResult>("patreon");

/** The message to show for a failed result. */
export function failureMessage(result: Failure): string {
  if (result.error) return result.error;
  return strings.errors[result.errorCode ?? "unknown"] ?? strings.errors.unknown;
}
