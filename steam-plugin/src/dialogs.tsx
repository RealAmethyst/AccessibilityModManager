import { ConfirmModal, showModal } from "@decky/ui";
import { strings } from "./strings";

/** Asks in a Steam dialog; true when the player chooses the OK button. */
export function ask(title: string, body: string, okText: string): Promise<boolean> {
  return new Promise((resolve) => {
    showModal(
      <ConfirmModal strTitle={title} strDescription={body} strOKButtonText={okText}
        strCancelButtonText={strings.cancelButton} onOK={() => resolve(true)} onCancel={() => resolve(false)} />,
    );
  });
}

/**
 * Offers up to two actions in a Steam dialog, plus Cancel. Resolves with the chosen action's
 * index, or null for Cancel.
 */
export function choose(title: string, body: string, actions: string[]): Promise<number | null> {
  return new Promise((resolve) => {
    let settled = false;
    const finish = (choice: number | null) => {
      if (settled) return;
      settled = true;
      resolve(choice);
    };
    const modal = showModal(
      <ConfirmModal strTitle={title} strDescription={body} strOKButtonText={actions[0]}
        strMiddleButtonText={actions[1]} strCancelButtonText={strings.cancelButton}
        onOK={() => finish(0)} onCancel={() => finish(null)}
        onMiddleButton={actions.length > 1 ? () => { finish(1); modal.Close(); } : undefined} />,
    );
  });
}

/** Shows a message in a Steam dialog with a single Close button. */
export function tell(title: string, body: string): Promise<void> {
  return new Promise((resolve) => {
    showModal(
      <ConfirmModal strTitle={title} strDescription={body} strOKButtonText={strings.closeButton}
        bAlertDialog onOK={() => resolve()} onCancel={() => resolve()} />,
    );
  });
}

export const pageStyle = { padding: "0 2.8vw" };
