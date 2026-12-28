import { useEffect, useState } from "react";
import { ConfirmDialog } from "../../components/ConfirmDialog";
import { SecretRevealDialog } from "../../components/SecretRevealDialog";

const isHeld = () => Boolean((window.history.state as { secret?: boolean } | null)?.secret);

/** One more step of the history on the same page, for the back button to use up. */
function hold(): void {
  if (!isHeld()) window.history.pushState({ ...window.history.state, secret: true }, "");
}

/** A secret that comes only once: neither reloading nor the back button takes it away without asking. */
export function NewSecretDialog({ name, secret, onClose }: { name: string; secret: string; onClose: () => void }) {
  const [leaving, setLeaving] = useState(false);
  useEffect(() => {
    hold();
    const askToUnload = (event: BeforeUnloadEvent) => event.preventDefault();
    const askToGoBack = () => setLeaving(true);
    window.addEventListener("beforeunload", askToUnload);
    window.addEventListener("popstate", askToGoBack);
    return () => {
      window.removeEventListener("beforeunload", askToUnload);
      window.removeEventListener("popstate", askToGoBack);
    };
  }, []);

  function close(): void {
    onClose();
    // The extra step, or the one that they were taking when they were asked.
    if (isHeld() || leaving) window.history.back();
  }

  return (
    <>
      <SecretRevealDialog open secret={secret} title={`Secreto de ${name}`} keptBy="del panel" guarded onClose={close} />
      <ConfirmDialog
        open={leaving} title="¿Salir sin guardar el secreto?" detail="No podrás volver a verlo: tendrías que cambiarlo por otro." confirmLabel="Salir sin guardarlo" cancelLabel="Volver al secreto" dangerous
        onConfirm={close} onCancel={() => { hold(); setLeaving(false); }}
      />
    </>
  );
}
