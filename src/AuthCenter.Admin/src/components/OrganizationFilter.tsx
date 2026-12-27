import { useOrganizationsCatalog } from "../api/catalog";
import { useSession } from "../auth/session";

/** Narrows a list to one organization, for who can read them. */
export function OrganizationFilter({ value, onChange }: { value: string; onChange: (organizationId: string) => void }) {
  const canRead = useSession().permissions.has("AUTHCENTER_ORGANIZATIONS_READ");
  const organizations = useOrganizationsCatalog(canRead);
  if (!canRead) return null;
  const known = !value || organizations.data?.some((organization) => organization.id === value);
  return (
    <label className="field"><span>Empresa</span>
      <select value={value} onChange={(event) => onChange(event.target.value)}>
        <option value="">Todas</option>
        {known ? null : <option value={value}>{organizations.isLoading ? "Cargando…" : organizations.isError ? "No pudimos cargar las empresas" : "Empresa no encontrada"}</option>}
        {organizations.data?.map((organization) => <option key={organization.id} value={organization.id}>{organization.name}</option>)}
      </select>
    </label>
  );
}
