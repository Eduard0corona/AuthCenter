import type { ComponentProps } from "react";
import { ReauthenticationDialog } from "../components/ReauthenticationDialog";
import { describeError } from "./organizations";

type IdentityDialogProps = Omit<ComponentProps<typeof ReauthenticationDialog>, "open" | "eyebrow" | "note" | "describeError">;

/** The console's identity check with the panel's words. Render it only while it is asked for. */
export function IdentityDialog(props: IdentityDialogProps) {
  return <ReauthenticationDialog {...props} open eyebrow="Confirma tu identidad" note="Es la contraseña con la que entras a AuthCenter." describeError={describeError} />;
}
