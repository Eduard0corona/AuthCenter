import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useRef } from "react";
import { apiRequest, ApiError } from "../../api/client";
import type { OrganizationInvitation } from "../../api/types";
import { mayHaveBeenCreated } from "../organizations";
import { useOrganization, type useOrganizationChanges } from "../useOrganization";
import { invitationsKey, invitationsUrl, pendingOf, sameAddress } from "./invitations";

/** Those to an application or, without one, to the team. */
export function useInvitationList(applicationId?: string, enabled = true) {
  const { organization } = useOrganization();
  return useQuery({
    queryKey: invitationsKey(organization.id, applicationId),
    queryFn: ({ signal }) => apiRequest<OrganizationInvitation[]>(invitationsUrl(organization.id, applicationId), { signal }),
    enabled
  });
}

const refusedWith = (error: unknown, ...codes: string[]) => error instanceof ApiError && codes.includes(error.code);

/** Refusals that are told where the person is, once the lists show what they speak of. */
const SEEN_IN_LISTS = ["ALREADY_INVITED", "ALREADY_IN_APPLICATION", "ALREADY_A_MEMBER", "MEMBER_LIMIT_REACHED"];

/** Changes to the invitations, with the refusals of the page they are in. See useOrganizationChanges. */
export function useInvitationChanges({ attempt, refresh }: ReturnType<typeof useOrganizationChanges>, applicationId?: string) {
  const { organization } = useOrganization();
  const queryClient = useQueryClient();
  const key = invitationsKey(organization.id, applicationId);
  /** What was sent without an answer, and the invitations that there were before. */
  const unanswered = useRef<{ body: string; before: string[] } | null>(null);

  const current = () => queryClient.getQueryData<OrganizationInvitation[]>(key) ?? [];

  /** What the server answered is seen at once. A new one takes the place of whatever that address had. */
  function store(change: (list: OrganizationInvitation[]) => OrganizationInvitation[]): void {
    queryClient.setQueryData<OrganizationInvitation[]>(key, (list) => list && change(list));
    void refresh();
  }

  async function send(url: string, request: RequestInit, findSent: (error: unknown) => OrganizationInvitation | undefined): Promise<OrganizationInvitation | null> {
    let sent = null as OrganizationInvitation | null;
    await attempt(async () => {
      try {
        sent = await apiRequest<OrganizationInvitation>(url, { method: "POST", ...request });
      } catch (error) {
        if (refusedWith(error, "INVITATION_NOT_FOUND", ...SEEN_IN_LISTS)) await refresh();
        sent = findSent(error) ?? null;
        if (!sent) throw error;
      }
      const made = sent;
      store((list) => [made, ...list.filter(({ state, email }) => state === "Accepted" || !sameAddress(email, made.email))]);
    });
    return sent;
  }

  /** The invitation; null when the page was not up to date. An invitation sent again because its answer was lost finds the first one. */
  async function invite(email: string, role: string, proofToken?: string): Promise<OrganizationInvitation | null> {
    const body = JSON.stringify(applicationId ? { email, ...(role ? { roleId: role } : {}) } : { email, role });
    const before = unanswered.current?.body === body ? unanswered.current.before : current().map(({ id }) => id);
    const repeated = unanswered.current?.body === body;
    unanswered.current = null;
    return send(invitationsUrl(organization.id, applicationId), { body, ...(proofToken ? { headers: { "X-AuthCenter-Reauthentication": proofToken } } : {}) }, (error) => {
      if (mayHaveBeenCreated(error)) unanswered.current = { body, before };
      const there = repeated && refusedWith(error, "ALREADY_INVITED") ? pendingOf(current(), email) : undefined;
      return there && !before.includes(there.id) ? there : undefined;
    });
  }

  /** Each time it is sent it is another one: if that one is not there, somebody sent it already, perhaps without an answer. */
  function resend({ id, email }: OrganizationInvitation): Promise<OrganizationInvitation | null> {
    return send(`/api/organizations/${organization.id}/invitations/${id}/resend`, {}, (error) => refusedWith(error, "INVITATION_NOT_FOUND") ? pendingOf(current(), email) : undefined);
  }

  /** Whether it is gone, also when somebody else took it away before. */
  function cancel({ id, email }: OrganizationInvitation): Promise<boolean> {
    return attempt(async () => {
      try {
        await apiRequest<void>(`/api/organizations/${organization.id}/invitations/${id}`, { method: "DELETE" });
      } catch (error) {
        if (refusedWith(error, "INVITATION_NOT_FOUND", ...SEEN_IN_LISTS)) await refresh();
        // Sent again meanwhile, there is another one.
        if (!refusedWith(error, "INVITATION_NOT_FOUND") || pendingOf(current(), email)) throw error;
      }
      store((list) => list.filter((invitation) => invitation.id !== id));
    });
  }

  return { invite, resend, cancel, pendingFor: (address: string) => pendingOf(current(), address) };
}

export type InvitationChanges = ReturnType<typeof useInvitationChanges>;
