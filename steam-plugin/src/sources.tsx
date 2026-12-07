import { ButtonItem, Field } from "@decky/ui";
import { ReactNode, useEffect, useState } from "react";
import { addSource, failureMessage, listSources, previewSource, removeSource, Source } from "./backend";
import { ask, pageStyle } from "./dialogs";
import { strings } from "./strings";

interface Props {
  statusLine: ReactNode;
  setStatus: (message: string) => void;
  /** Runs one change at a time across the page; false when another is still running. */
  exclusive: (action: () => Promise<void>) => Promise<boolean>;
  /** Reloads the mod lists after the catalog's sources changed. */
  reloadMods: () => Promise<void>;
}

/** The public source directory and the player's own sources, each with Add or Remove. */
export function SourcesTab({ statusLine, setStatus, exclusive, reloadMods }: Props) {
  const [sources, setSources] = useState<Source[] | null>(null);
  const [directoryError, setDirectoryError] = useState<string | null>(null);

  const load = async () => {
    const result = await listSources();
    if (result.ok) {
      setSources(result.sources);
      setDirectoryError(result.directoryError);
    } else setStatus(failureMessage(result));
  };
  useEffect(() => { void load(); }, []);

  const add = async (source: Source) => {
    const preview = await previewSource(source.indexUrl);
    if (!preview.ok) {
      setStatus(failureMessage(preview));
      return;
    }
    if (!(await ask(strings.addSourceTitle, preview.warning, strings.addSourceButton))) {
      setStatus(strings.sourceNotAdded);
      return;
    }
    const result = await addSource(source.indexUrl, preview.pluginId);
    setStatus(result.ok ? strings.sourceAdded(result.displayName ?? source.displayName)
      : strings.sourceFailed(failureMessage(result)));
  };

  const remove = async (source: Source) => {
    if (!(await ask(strings.removeSourceTitle, strings.removeSourceBody(source.displayName), strings.removeSourceButton))) {
      setStatus(strings.sourceKept(source.displayName));
      return;
    }
    const result = await removeSource(source.pluginId);
    setStatus(result.ok ? strings.sourceRemoved(source.displayName) : strings.sourceFailed(failureMessage(result)));
  };

  const choose = (source: Source) => void exclusive(async () => {
    await (source.added ? remove(source) : add(source));
    await load();
    await reloadMods();
  });

  return (
    <div style={pageStyle}>
      {statusLine}
      {directoryError !== null && <Field label={strings.directoryUnavailable(directoryError)} focusable />}
      {sources !== null && sources.length === 0 && <Field label={strings.noSources} focusable />}
      {(sources ?? []).map((source) => (
        <ButtonItem key={source.pluginId} layout="below" onClick={() => choose(source)}>
          {strings.sourceRow(source.displayName, source.added, source.gitHubLogin, source.gameCount, source.host)}
        </ButtonItem>
      ))}
    </div>
  );
}
