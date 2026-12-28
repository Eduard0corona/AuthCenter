import { useQuery, useQueryClient } from "@tanstack/react-query";
import { apiRequest, ApiError } from "../../api/client";
import type { OrganizationDomain, OrganizationDomainList } from "../../api/types";
import { organizationKey } from "../organizations";
import { useOrganization, useOrganizationChanges } from "../useOrganization";
import { describeDomainError, domainsKey, domainsUrl } from "./domains";

export function useDomainList() {
  const { organization, canManage } = useOrganization();
  const queryClient = useQueryClient();
  return useQuery({
    queryKey: domainsKey(organization.id),
    queryFn: async ({ signal }) => {
      const list = await apiRequest<OrganizationDomainList>(domainsUrl(organization.id), { signal });
      // Also false for whoever stopped administering, or once it is suspended: that is read before blaming the limit.
      if (canManage && !list.canAdd) await queryClient.invalidateQueries({ queryKey: organizationKey(organization.id), exact: true });
      return list;
    }
  });
}

const isRefusal = (error: unknown, code: string) => error instanceof ApiError && error.code === code;

/** Changes to the domains. See useOrganizationChanges. */
export function useDomainChanges() {
  const { organization } = useOrganization();
  const { attempt, refresh, refusal, clearRefusal } = useOrganizationChanges(describeDomainError);
  const queryClient = useQueryClient();
  const key = domainsKey(organization.id);
  const url = domainsUrl(organization.id);

  /** What the server answered is seen at once. The rest is read again: what applications are missing depends on it. */
  function store(id: string, now: OrganizationDomain | null): void {
    queryClient.setQueryData<OrganizationDomainList>(key, (list) => list && {
      ...list, domains: [...list.domains.filter((domain) => domain.id !== id), ...(now ? [now] : [])].sort((one, other) => one.name < other.name ? -1 : 1)
    });
    void refresh();
  }

  /** The domain in the list, and whether it was there: also when it was added and the answer was lost. Null when it was refused. */
  async function add(name: string): Promise<{ id: string; already: boolean } | null> {
    let added = null as { id: string; already: boolean } | null;
    await attempt(async () => {
      try {
        const domain = await apiRequest<OrganizationDomain>(url, { method: "POST", body: JSON.stringify({ name }) });
        store(domain.id, domain);
        added = { id: domain.id, already: false };
      } catch (error) {
        if (!isRefusal(error, "DOMAIN_ALREADY_ADDED")) throw error;
        await refresh();
        const there = queryClient.getQueryData<OrganizationDomainList>(key)?.domains.find((domain) => domain.name === name);
        if (!there) throw error;
        added = { id: there.id, already: true };
      }
    });
    return added;
  }

  /** Whether its record was found. */
  function check({ id }: OrganizationDomain): Promise<boolean> {
    return attempt(async () => store(id, await apiRequest<OrganizationDomain>(`${url}/${id}/check`, { method: "POST" })));
  }

  /** Whether it is gone, also when somebody else removed it before. */
  function remove({ id }: OrganizationDomain): Promise<boolean> {
    return attempt(async () => {
      try {
        await apiRequest<void>(`${url}/${id}`, { method: "DELETE" });
      } catch (error) {
        if (!isRefusal(error, "DOMAIN_NOT_FOUND")) throw error;
      }
      store(id, null);
    });
  }

  return { add, check, remove, refusal, clearRefusal };
}

export type DomainChanges = ReturnType<typeof useDomainChanges>;
