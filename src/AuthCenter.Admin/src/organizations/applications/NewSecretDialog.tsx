import { ConfirmDialog } from "../../components/ConfirmDialog";
import { SecretRevealDialog } from "../../components/SecretRevealDialog";
import { useLeaveQuestion } from "./useLeaveQuestion";

/** A secret that comes only once: neither reloading nor the back button takes it away without asking. */
export function NewSecretDialog({ name, secret, onClose }: { name: string; secret: string; onClose: () => void }) {
  const { asking, stay, leave } = useLeaveQuestion(true);
  return (
    <>
      <SecretRevealDialog open secret={secret} title={`Secreto de ${name}`} keptBy="del panel" guarded onClose={onClose} />
      <ConfirmDialog
        open={asking} title="¿Salir sin guardar el secreto?" detail="No podrás volver a verlo: tendrías que cambiarlo por otro." confirmLabel="Salir sin guardarlo" cancelLabel="Volver al secreto" dangerous
        onConfirm={() => { leave(); onClose(); }} onCancel={stay}
      />
    </>
  );
}
