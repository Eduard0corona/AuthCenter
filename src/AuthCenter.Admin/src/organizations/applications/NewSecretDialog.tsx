import { SecretRevealDialog } from "../../components/SecretRevealDialog";
import { LeaveQuestion } from "./LeaveQuestion";

/** A secret that comes only once. */
export function NewSecretDialog({ name, secret, onClose }: { name: string; secret: string; onClose: () => void }) {
  return (
    <>
      <SecretRevealDialog open secret={secret} title={`Secreto de ${name}`} keptBy="del panel" guarded onClose={onClose} />
      <LeaveQuestion
        active secretOnScreen title="¿Salir sin guardar el secreto?" detail="No podrás volver a verlo: tendrías que cambiarlo por otro."
        leaveLabel="Salir sin guardarlo" stayLabel="Volver al secreto" onLeave={onClose}
      />
    </>
  );
}
