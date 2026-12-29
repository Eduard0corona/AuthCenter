import { keepPreviousData, useQuery, useQueryClient } from "@tanstack/react-query";
import { apiRequest, ApiError } from "../../api/client";
import type { ApplicationPeople, ApplicationPerson, ApplicationRole } from "../../api/types";
import { buildQuery } from "../../utils/format";
import { useOrganization, type useOrganizationChanges } from "../useOrganization";
import { peopleKey, peopleUrl, rolesKey, rolesUrl } from "./people";

/** One page of those who are in. What was on screen stays until the next one arrives. */
export function usePeopleList(applicationId: string, search: string, page: number) {
  const { organization } = useOrganization();
  return useQuery({
    queryKey: [...peopleKey(organization.id, applicationId), search, page],
    queryFn: ({ signal }) => apiRequest<ApplicationPeople>(`${peopleUrl(organization.id, applicationId)}?${buildQuery({ search, page })}`, { signal }),
    placeholderData: keepPreviousData
  });
}

export function useRoleList(applicationId: string) {
  const { organization } = useOrganization();
  return useQuery({
    queryKey: rolesKey(organization.id, applicationId),
    queryFn: ({ signal }) => apiRequest<ApplicationRole[]>(rolesUrl(organization.id, applicationId), { signal })
  });
}

const refusedWith = (error: unknown, code: string) => error instanceof ApiError && error.code === code;

/** Changes to the people and the roles of an application, with the refusals of their page. See useOrganizationChanges. */
export function usePeopleChanges({ attempt, refresh }: ReturnType<typeof useOrganizationChanges>, applicationId: string) {
  const { organization } = useOrganization();
  const queryClient = useQueryClient();
  const people = peopleUrl(organization.id, applicationId);
  const roles = rolesUrl(organization.id, applicationId);

  /** What the server answered is seen at once; the rest depends on it and is read again. */
  function store(change: (list: ApplicationPerson[]) => ApplicationPerson[]): void {
    queryClient.setQueriesData<ApplicationPeople>({ queryKey: peopleKey(organization.id, applicationId) }, (page) => page && { ...page, people: change(page.people) });
    void refresh();
  }

  function storeRoles(change: (list: ApplicationRole[]) => ApplicationRole[]): void {
    queryClient.setQueryData<ApplicationRole[]>(rolesKey(organization.id, applicationId), (list) => list && change(list));
    void refresh();
  }

  return {
    /** Whether they are out, also when they had left by themselves. */
    remove: ({ userId }: ApplicationPerson) => attempt(async () => {
      try {
        await apiRequest<void>(`${people}/${userId}`, { method: "DELETE" });
      } catch (error) {
        if (!refusedWith(error, "PERSON_NOT_FOUND")) throw error;
      }
      store((list) => list.filter((person) => person.userId !== userId));
    }),

    /** The person with those roles and no other; null when the page was not up to date. */
    async setRoles({ userId }: ApplicationPerson, roleIds: string[]): Promise<ApplicationPerson | null> {
      let changed = null as ApplicationPerson | null;
      await attempt(async () => {
        const now = await apiRequest<ApplicationPerson>(`${people}/${userId}/roles`, { method: "PUT", body: JSON.stringify({ roleIds }) });
        changed = now;
        store((list) => list.map((person) => person.userId === userId ? now : person));
      });
      return changed;
    },

    async createRole(name: string): Promise<ApplicationRole | null> {
      let created = null as ApplicationRole | null;
      await attempt(async () => {
        try {
          const role = await apiRequest<ApplicationRole>(roles, { method: "POST", body: JSON.stringify({ name }) });
          created = role;
          storeRoles((list) => [...list, role].sort((one, other) => one.name.localeCompare(other.name, "es")));
        } catch (error) {
          // It may be this one, whose answer was lost.
          if (refusedWith(error, "ROLE_EXISTS")) await refresh();
          throw error;
        }
      });
      return created;
    },

    /** Whether it is gone, also when somebody else deleted it before. */
    deleteRole: ({ id }: ApplicationRole) => attempt(async () => {
      try {
        await apiRequest<void>(`${roles}/${id}`, { method: "DELETE" });
      } catch (error) {
        if (!refusedWith(error, "ROLE_NOT_FOUND")) throw error;
      }
      storeRoles((list) => list.filter((role) => role.id !== id));
    })
  };
}

export type PeopleChanges = ReturnType<typeof usePeopleChanges>;
