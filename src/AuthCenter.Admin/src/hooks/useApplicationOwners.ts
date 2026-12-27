import { applicationOwner, useApplicationsCatalog, type ApplicationOwner } from "../api/catalog";
import { useSession } from "../auth/session";

/**
 * Which organization owns what hangs from an application, for records that only carry the
 * application's identifier. Who cannot read applications is not told: the server still refuses.
 */
export function useApplicationOwners(enabled = true) {
  const { permissions } = useSession();
  const applications = useApplicationsCatalog(enabled && permissions.has("AUTHCENTER_APPLICATIONS_READ"));
  return {
    /** Until it ends, a record that cannot be changed looks as if it could. */
    loading: applications.isLoading,
    ownerOf: (applicationSystemId: string | null | undefined): ApplicationOwner | null =>
      applicationOwner(applicationSystemId ? applications.data?.find((application) => application.id === applicationSystemId) : null)
  };
}
