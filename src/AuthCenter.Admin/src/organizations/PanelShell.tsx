import { useRef } from "react";
import { Link, Outlet, useLocation } from "react-router-dom";
import { useSession } from "../auth/session";
import { ErrorBoundary } from "../components/ErrorBoundary";
import { GlobalErrorBanner } from "../components/GlobalErrorBanner";
import { Icon } from "../components/Icon";
import { SignOutError } from "../components/SignOutError";
import { leaveWith } from "./historyGuard";
import { describeError, UPDATED_TITLE } from "./organizations";

/** The top bar of every page of the panel. */
export function PanelShell() {
  const { signOut, signingOut } = useSession();
  const signOutButton = useRef<HTMLButtonElement>(null);
  const { pathname } = useLocation();
  return (
    <>
      <header className="topbar">
        <Link className="panel-brand" to="/">
          <span className="brand-mark" aria-hidden="true"><Icon name="shield" /></span>
          <span><strong>AuthCenter</strong> Empresas</span>
        </Link>
        <div className="topbar__actions">
          <a className="panel-account" href="/portal">Mi cuenta</a>
          <button ref={signOutButton} className="button button--secondary" type="button" onClick={() => leaveWith(signOut)} disabled={signingOut}>{signingOut ? "Cerrando…" : "Cerrar sesión"}</button>
        </div>
        <SignOutError button={signOutButton} />
      </header>
      <main id="main-content" className="content panel-content" tabIndex={-1}>
        <GlobalErrorBanner describe={describeError} />
        <ErrorBoundary resetKey={pathname} updatedTitle={UPDATED_TITLE}><Outlet /></ErrorBoundary>
      </main>
    </>
  );
}
