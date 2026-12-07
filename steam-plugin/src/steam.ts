import { Router } from "@decky/ui";

// Steam client state the manager cannot see from outside a running Steam.

export function isGameRunning(appId: number): boolean {
  // Steam's typings disagree on whether a running app's ID is a number or a string.
  return Router.RunningApps?.some((app) => String(app.appid) === String(appId)) ?? false;
}

/** The signed-in account's 32-bit ID, which names its folder under Steam's userdata. */
export function signedInAccountId(): string | null {
  const steamId = window.App?.m_CurrentUser?.strSteamID;
  if (!steamId || !/^\d+$/.test(steamId)) return null;
  return (BigInt(steamId) & 0xffffffffn).toString();
}

/**
 * Waits for Steam's details of the app until `accept` takes its launch options, and returns them;
 * null when Steam reports none in time.
 */
function watchLaunchOptions(appId: number, accept: (options: string) => boolean, timeoutMs = 5000): Promise<string | null> {
  return new Promise((resolve) => {
    let done = false;
    let registration: { unregister(): void } | null = null;
    const finish = (value: string | null) => {
      if (done) return;
      done = true;
      clearTimeout(timer);
      // The first callback can arrive before RegisterForAppDetails returns.
      setTimeout(() => registration?.unregister(), 0);
      resolve(value);
    };
    const timer = setTimeout(() => finish(null), timeoutMs);
    registration = SteamClient.Apps.RegisterForAppDetails(appId, (details) => {
      if (typeof details?.strLaunchOptions === "string" && accept(details.strLaunchOptions))
        finish(details.strLaunchOptions);
    });
  });
}

export function readLaunchOptions(appId: number): Promise<string | null> {
  return watchLaunchOptions(appId, () => true);
}

/** Gives Steam the launch options and confirms Steam reports them back. */
export async function applyLaunchOptions(appId: number, value: string): Promise<boolean> {
  SteamClient.Apps.SetAppLaunchOptions(appId, value);
  return (await watchLaunchOptions(appId, (options) => options === value)) !== null;
}
