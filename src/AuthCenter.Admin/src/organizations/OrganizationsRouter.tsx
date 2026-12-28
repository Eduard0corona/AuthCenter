import { lazy } from "react";
import { Link, Route, Routes } from "react-router-dom";
import { PageState } from "../components/PageState";
import { HomePage } from "./HomePage";
import { MembersPage } from "./MembersPage";
import { OrganizationShell } from "./OrganizationShell";
import { OverviewPage } from "./OverviewPage";
import { PanelShell } from "./PanelShell";

const NewApplicationPage = lazy(() => import("./applications/NewApplicationPage"));
const ApplicationPage = lazy(() => import("./applications/ApplicationPage"));
const DomainsPage = lazy(() => import("./domains/DomainsPage"));

export function OrganizationsRouter() {
  return (
    <Routes>
      <Route element={<PanelShell />}>
        <Route index element={<HomePage />} />
        <Route path=":organizationId" element={<OrganizationShell />}>
          <Route index element={<OverviewPage />} />
          <Route path="aplicaciones/nueva" element={<NewApplicationPage />} />
          <Route path="aplicaciones/:applicationId" element={<ApplicationPage />} />
          <Route path="equipo" element={<MembersPage />} />
          <Route path="dominios" element={<DomainsPage />} />
        </Route>
        <Route path="*" element={<PageState title="Página no encontrada" detail="Esta página no existe o cambió de dirección." action={<Link className="button" to="/">Ir a tus empresas</Link>} />} />
      </Route>
    </Routes>
  );
}
