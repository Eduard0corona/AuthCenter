import { ApiError } from "../api/client";
import { PageState } from "../components/PageState";
import { describeError, needsSignIn } from "./organizations";

/** A page that could not be read. Without a session of the panel, the browser is already on its way to the sign-in. */
export function LoadError({ title, error, onRetry, describe = describeError }: { title: string; error: unknown; onRetry: () => void; describe?: (error: unknown) => string }) {
  if (error instanceof ApiError && needsSignIn(error.status, error.code))
    return <PageState title="Redirigiendo" detail="Inicia sesión para abrir tus empresas." busy />;
  return <PageState tone="error" title={title} detail={describe(error)} action={<button className="button button--secondary" type="button" onClick={onRetry}>Reintentar</button>} />;
}
