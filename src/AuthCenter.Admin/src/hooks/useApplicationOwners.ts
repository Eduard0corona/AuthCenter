import { applicationOwner, useApplicationsCatalog, type ApplicationOwner } from "../api/catalog";
import { useSession } from "../auth/session";

/**
 * Which organization owns what hangs from an application, for records that only carry the
 * application's identifier. Who cannot read applications is not told: the server still refuses.
 */
export function useApplicationOwners(enabled = true) {
  const { permissions } = useSession();
  const canRead = permissions.has("AUTHCENTER_APPLICATIONS_READ");
  const applications = useApplicationsCatalog(enabled && canRead);
  const ownerOf = (applicationSystemId: string | null | undefined): ApplicationOwner | null =>
    applicationOwner(applicationSystemId ? applications.data?.find((application) => application.id === applicationSystemId) : null);
  return {
    /** Until it ends, a record that cannot be changed looks as if it could. */
    loading: applications.isLoading,
    /** It could not be known, and nothing read before tells. Not for who may not know: another page may have asked. */
    failed: canRead && applications.isError && !applications.data,
    retry: () => void applications.refetch(),
    ownerOf,
    /** Whether to offer changes to what hangs from an application: not until it is known to be internal. */
    mayChange: (applicationSystemId: string | null | undefined): boolean =>
      !applicationSystemId || !canRead || (applications.data !== undefined && !ownerOf(applicationSystemId))
  };
}
