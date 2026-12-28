import type { OrganizationStatus } from "../../api/types";
import { organizationStatus } from "./organizations";

export function OrganizationStatusBadge({ status }: { status: OrganizationStatus }) {
  const { label, tone } = organizationStatus(status);
  return <span className={`status-badge status-badge--${tone}`}>{label}</span>;
}
