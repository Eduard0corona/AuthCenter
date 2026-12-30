import type { ComponentProps } from "react";
import { ReauthenticationDialog } from "../components/ReauthenticationDialog";
import { describeError } from "./organizations";

type IdentityDialogProps = Omit<ComponentProps<typeof ReauthenticationDialog>, "open" | "eyebrow" | "note" | "describeError">;

/**
 * Whoever came in by an emailed link may have none. Its own page cannot give it: the recovery of the panel's
 * sign-in does, where «Cerrar sesión» leads, but not to an account that a company's directory or provider governs.
 */
const NOTE = "Es la contraseña con la que entras a AuthCenter. ¿Tu cuenta no tiene ninguna? Cancela, cierra tu sesión y, en la página para volver a entrar, pulsa «¿Olvidaste tu contraseña?»: te enviaremos un correo para crearla. Si no te llega, pide ayuda al administrador de AuthCenter.";

/** The console's identity check with the panel's words. Render it only while it is asked for. */
export function IdentityDialog(props: IdentityDialogProps) {
  return <ReauthenticationDialog {...props} open eyebrow="Confirma tu identidad" note={NOTE} describeError={describeError} />;
}
