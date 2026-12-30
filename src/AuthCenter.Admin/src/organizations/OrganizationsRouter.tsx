import { lazy } from "react";
import { Link, Route, Routes } from "react-router-dom";
import { PageState } from "../components/PageState";
import { HomePage } from "./HomePage";
import { OrganizationShell } from "./OrganizationShell";
import { OverviewPage } from "./OverviewPage";
import { PanelShell } from "./PanelShell";

const MembersPage = lazy(() => import("./MembersPage"));
const NewApplicationPage = lazy(() => import("./applications/NewApplicationPage"));
const ApplicationShell = lazy(() => import("./applications/ApplicationShell"));
const ApplicationPage = lazy(() => import("./applications/ApplicationPage"));
const PeoplePage = lazy(() => import("./people/PeoplePage"));
const AccessPage = lazy(() => import("./applications/AccessPage"));
const AppearancePage = lazy(() => import("./applications/AppearancePage"));
const DomainsPage = lazy(() => import("./domains/DomainsPage"));
const ActivityPage = lazy(() => import("./activity/ActivityPage"));

export function OrganizationsRouter() {
  return (
    <Routes>
      <Route element={<PanelShell />}>
        <Route index element={<HomePage />} />
        <Route path=":organizationId" element={<OrganizationShell />}>
          <Route index element={<OverviewPage />} />
          <Route path="aplicaciones/nueva" element={<NewApplicationPage />} />
          <Route path="aplicaciones/:applicationId" element={<ApplicationShell />}>
            <Route index element={<ApplicationPage />} />
            <Route path="personas" element={<PeoplePage />} />
            <Route path="acceso" element={<AccessPage />} />
            <Route path="apariencia" element={<AppearancePage />} />
          </Route>
          <Route path="equipo" element={<MembersPage />} />
          <Route path="dominios" element={<DomainsPage />} />
          <Route path="actividad" element={<ActivityPage />} />
        </Route>
        <Route path="*" element={<PageState title="Página no encontrada" detail="Esta página no existe o cambió de dirección." action={<Link className="button" to="/">Ir a tus empresas</Link>} />} />
      </Route>
    </Routes>
  );
}
