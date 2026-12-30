import { type RefObject, useEffect } from "react";
import { signOutFailure } from "../api/errors";
import { useSession } from "../auth/session";

interface SignOutErrorProps {
  /** The one that signs out, to try again. */
  button: RefObject<HTMLButtonElement | null>;
}

/** A sign-out that failed. It goes in the top bar, which stays in sight however far the page is scrolled. */
export function SignOutError({ button }: SignOutErrorProps) {
  const { signOutError } = useSession();
  // Disabled while it waited, the button lost the focus. Whoever went on with something else keeps their place.
  useEffect(() => { if (signOutError && document.activeElement === document.body) button.current?.focus(); }, [button, signOutError]);
  if (!signOutError) return null;
  return <p className="alert alert--error sign-out-error" role="alert"><strong>Tu sesión sigue abierta:</strong> no pudimos cerrarla. {signOutFailure(signOutError)}</p>;
}
