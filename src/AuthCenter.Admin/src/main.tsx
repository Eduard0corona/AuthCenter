import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { BrowserRouter } from "react-router-dom";
import { ADMIN_APPLICATION_CODE } from "./api/client";
import { AppRouter } from "./app/Router";
import { SessionProvider, type SessionTexts } from "./auth/session";
import { ErrorBoundary } from "./components/ErrorBoundary";
import "./styles.css";

const queryClient = new QueryClient({
  defaultOptions: {
    queries: { staleTime: 30_000, retry: 1, refetchOnWindowFocus: false },
    mutations: { retry: false }
  }
});

const sessionTexts: SessionTexts = {
  waiting: "Preparando la consola administrativa.",
  signIn: "Inicia sesión en AuthCenter para abrir la consola.",
  failureTitle: "No pudimos abrir la consola",
  failure: "Actualiza la página o inicia sesión nuevamente."
};

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <QueryClientProvider client={queryClient}>
      <BrowserRouter basename="/admin-v2">
        <ErrorBoundary><SessionProvider applicationCode={ADMIN_APPLICATION_CODE} texts={sessionTexts}><AppRouter /></SessionProvider></ErrorBoundary>
      </BrowserRouter>
    </QueryClientProvider>
  </StrictMode>
);
