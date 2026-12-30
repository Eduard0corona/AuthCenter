import { useMutation, useQuery } from "@tanstack/react-query";
import { createContext, type PropsWithChildren, useContext, useMemo } from "react";
import { ApiError, apiRequest, redirectToLoginOnce, setCsrfToken } from "../api/client";
import type { SessionResponse, SessionUser } from "../api/types";
import { PageState } from "../components/PageState";

interface SessionContextValue {
  user: SessionUser;
  permissions: ReadonlySet<string>;
  signOut: () => void;
  signingOut: boolean;
  /** Why the last attempt to sign out failed: the session is still open. */
  signOutError: Error | null;
}

const SessionContext = createContext<SessionContextValue | null>(null);

/** What the person reads while there is no session to show. */
export interface SessionTexts {
  waiting: string;
  signIn: string;
  failureTitle: string;
  failure: string;
}

interface SessionProviderProps extends PropsWithChildren {
  /** The application the session has to be issued for. */
  applicationCode: string;
  texts: SessionTexts;
  signedOutUrl?: string;
}

/** What an unfinished sign-in left in the browser, as the hosted pages do when they sign out (shared.js). */
function forgetSignIns() {
  try {
    localStorage.removeItem("authcenter.pendingSignIn");
    sessionStorage.removeItem("authcenter.invitation");
  } catch { /* Storage may be disabled: nothing is stored. */ }
}

/** Resolves once there is no session: ended now, or before (401). With any other answer it may still be open. */
async function endSession(): Promise<void> {
  try {
    await apiRequest<void>("/ui-api/session/logout", { method: "POST" });
  } catch (error) {
    if (!(error instanceof ApiError && error.status === 401)) throw error;
  }
}

export function SessionProvider({ applicationCode, texts, signedOutUrl = "/login", children }: SessionProviderProps) {
  const session = useQuery({
    queryKey: ["session"],
    queryFn: async () => {
      const value = await apiRequest<SessionResponse>("/ui-api/session");
      setCsrfToken(value.csrfToken, value.user.id);
      // A single sign-on session opened by another application carries that application's roles
      // and permissions. This frontend needs a sign-in to its own, which joins the same session.
      if (!value.user.applications.includes(applicationCode)) {
        redirectToLoginOnce();
        throw new ApiError(401, "AUTHCENTER_SIGN_IN_REQUIRED", texts.signIn);
      }
      return value;
    },
    staleTime: Number.POSITIVE_INFINITY,
    retry: false
  });
  const { mutate: mutateLogout, isPending: signingOut, error: signOutError } = useMutation({
    mutationFn: endSession,
    // Offline it fails at once. By default it would wait for the connection, and say nothing meanwhile.
    networkMode: "always",
    onSuccess: () => {
      forgetSignIns();
      window.location.replace(signedOutUrl);
    }
  });
  const value = useMemo<SessionContextValue | null>(() => {
    if (!session.data) return null;
    return {
      user: session.data.user,
      permissions: new Set(session.data.user.permissions),
      signOut: () => mutateLogout(),
      signingOut,
      signOutError
    };
  }, [mutateLogout, session.data, signingOut, signOutError]);

  if (session.isPending) return <PageState title="Validando sesión" detail={texts.waiting} busy />;
  if (session.error instanceof ApiError && session.error.kind === "authentication")
    return <PageState title="Redirigiendo" detail={texts.signIn} busy />;
  if (session.isError || !value) return <PageState title={texts.failureTitle} detail={texts.failure} tone="error" />;
  return <SessionContext.Provider value={value}>{children}</SessionContext.Provider>;
}

// eslint-disable-next-line react-refresh/only-export-components
export function useSession(): SessionContextValue {
  const value = useContext(SessionContext);
  if (!value) throw new Error("useSession must be used inside SessionProvider.");
  return value;
}
