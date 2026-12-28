import type { ComponentProps } from "react";
import { ReauthenticationDialog } from "../components/ReauthenticationDialog";
import { describeError } from "./organizations";

type IdentityDialogProps = Omit<ComponentProps<typeof ReauthenticationDialog>, "open" | "eyebrow" | "note" | "describeError">;

/**
 * An account without a password cannot give itself one: neither its own page nor the recovery link
 * creates the first. The link of an invitation does.
 */
const NOTE = "Es la contraseña con la que entras a AuthCenter. Si tu cuenta no tiene contraseña, pide al administrador de AuthCenter que te envíe una invitación al panel: con el enlace del correo podrás crearla.";

/** The console's identity check with the panel's words. Render it only while it is asked for. */
export function IdentityDialog(props: IdentityDialogProps) {
  return <ReauthenticationDialog {...props} open eyebrow="Confirma tu identidad" note={NOTE} describeError={describeError} />;
}
