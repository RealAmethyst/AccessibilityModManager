import { ButtonItem, Field, Navigation, ToggleField } from "@decky/ui";
import { addEventListener, removeEventListener } from "@decky/api";
import { ReactNode, useEffect, useState } from "react";
import { failureMessage, patreon, PatreonResult, setChannel } from "./backend";
import { pageStyle } from "./dialogs";
import { strings } from "./strings";

interface Props {
  statusLine: ReactNode;
  setStatus: (message: string) => void;
  exclusive: (action: () => Promise<void>) => Promise<boolean>;
  /** The default channel from the last mod list, or null before it loaded. */
  channel: string | null;
  reloadMods: () => Promise<void>;
}

type PatreonState = Extract<PatreonResult, { ok: true }>;

function patreonText(state: PatreonState | null): string | null {
  if (state === null) return null;
  if (!state.sessionAvailable) return strings.patreonUnavailable;
  return state.signedIn ? strings.patreonSignedIn(state.name, state.sessionOnly) : strings.patreonSignedOut;
}

/** The default channel and the Patreon sign-in, as on the manager's Settings page. */
export function SettingsTab({ statusLine, setStatus, exclusive, channel, reloadMods }: Props) {
  const [state, setState] = useState<PatreonState | null>(null);
  // Shown at once when toggled; the saved channel arrives with the next mod list.
  const [beta, setBeta] = useState(channel === "beta");
  useEffect(() => setBeta(channel === "beta"), [channel]);

  useEffect(() => {
    void (async () => {
      const result = await patreon("status");
      if (result.ok) setState(result);
      else setStatus(failureMessage(result));
    })();
  }, []);

  const changeChannel = (wanted: boolean) => void exclusive(async () => {
    setBeta(wanted);
    const result = await setChannel(wanted ? "beta" : "stable");
    if (!result.ok) setBeta(!wanted);
    setStatus(result.ok ? strings.channelSaved(wanted) : failureMessage(result));
    await reloadMods();
  });

  const runPatreon = (action: "sign-in" | "sign-out" | "refresh") => void exclusive(async () => {
    // Patreon's sign-in page opens in Steam's own browser; the manager waits for its answer.
    const listener = addEventListener<[url: string]>("open_url", (url) => Navigation.NavigateToExternalWeb(url));
    if (action === "sign-in") setStatus(strings.patreonOpening);
    try {
      const result = await patreon(action);
      if (!result.ok) {
        setStatus(failureMessage(result));
        return;
      }
      setState(result);
      setStatus(action === "sign-in"
        // No confirmation when the account was already signed in, so only a refusal is reported.
        ? result.confirmed === false ? strings.patreonNotConfirmed : strings.patreonSignedInNow(result.name)
        : action === "sign-out" ? strings.patreonSignedOutNow
        : result.confirmed ? strings.patreonRefreshed : strings.patreonExpired);
      await reloadMods();
    } finally {
      removeEventListener("open_url", listener);
    }
  });

  const status = patreonText(state);
  return (
    <div style={pageStyle}>
      {statusLine}
      {channel !== null &&
        <ToggleField label={strings.betaReleases} description={strings.betaReleasesDescription}
          checked={beta} onChange={changeChannel} />}
      <Field label={strings.patreonHeading} description={status ?? undefined} focusable />
      {state?.sessionAvailable && (
        <ButtonItem layout="below" onClick={() => runPatreon(state.signedIn ? "sign-out" : "sign-in")}>
          {state.signedIn ? strings.patreonSignOut : strings.patreonSignIn}
        </ButtonItem>
      )}
      {state?.sessionAvailable && state.signedIn &&
        <ButtonItem layout="below" onClick={() => runPatreon("refresh")}>{strings.patreonRefresh}</ButtonItem>}
    </div>
  );
}
