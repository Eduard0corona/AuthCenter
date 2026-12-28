import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { BrowserRouter } from "react-router-dom";
import { ApiError, configureClient, loginUrl } from "../api/client";
import { SessionProvider, type SessionTexts } from "../auth/session";
import { ErrorBoundary } from "../components/ErrorBoundary";
import "./historyGuard";
import { needsSignIn, PANEL_APPLICATION_CODE, UPDATED_TITLE } from "./organizations";
import { OrganizationsRouter } from "./OrganizationsRouter";
import "../styles.css";
import "./organizations.css";

configureClient({ applicationCode: PANEL_APPLICATION_CODE, needsSignIn });

const sessionTexts: SessionTexts = {
  waiting: "Preparando el panel de empresas.",
  signIn: "Inicia sesión para abrir tus empresas.",
  failureTitle: "No pudimos abrir el panel",
  failure: "Actualiza la página o inicia sesión nuevamente."
};

const queryClient = new QueryClient({
  defaultOptions: {
    queries: {
      staleTime: 30_000,
      // What the server decided does not change by asking again; coming back to the tab does show it.
      retry: (failures, error) => failures < 1 && !(error instanceof ApiError && error.kind !== "transient"),
      refetchOnWindowFocus: true
    },
    mutations: { retry: false }
  }
});

// It moves the focus as the browser would, but without a step in the history that the router does not know.
document.querySelector(".skip-link")?.addEventListener("click", (event) => {
  event.preventDefault();
  const content = document.getElementById("main-content");
  content?.scrollIntoView();
  content?.focus({ preventScroll: true });
});

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <QueryClientProvider client={queryClient}>
      <BrowserRouter basename="/empresas/">
        <ErrorBoundary updatedTitle={UPDATED_TITLE}>
          <SessionProvider applicationCode={PANEL_APPLICATION_CODE} texts={sessionTexts} signedOutUrl={loginUrl("/empresas/")}><OrganizationsRouter /></SessionProvider>
        </ErrorBoundary>
      </BrowserRouter>
    </QueryClientProvider>
  </StrictMode>
);
