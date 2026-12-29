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
const SEEN_IN_LISTS = ["ALREADY_INVITED", "ALREADY_IN_APPLICATION", "ALREADY_A_MEMBER", "MEMBER_LIMIT_REACHED", "INVITATION_NOT_FOUND"];

/** What came of asking for an email: that it was sent, or that the address has a pending invitation which was not sent now. */
export type Sending = { sent: OrganizationInvitation } | { there: OrganizationInvitation };

/** The role as it is sent, and as the list says it: null without one. */
export interface InvitedRole {
  value: string;
  shown: string | null;
}

/** How far the clock of this computer may be from the server's before a lost answer is in doubt. */
const CLOCK_MS = 5_000;

/** A request without an answer, and between when it may have arrived. */
interface Unanswered {
  request: string;
  from: number;
  to: number;
}

/** Changes to the invitations, with the refusals of the page they are in. See useOrganizationChanges. */
export function useInvitationChanges({ attempt, refresh }: ReturnType<typeof useOrganizationChanges>, applicationId?: string) {
  const { organization } = useOrganization();
  const queryClient = useQueryClient();
  const key = invitationsKey(organization.id, applicationId);
  const unanswered = useRef<Unanswered[]>([]);

  const pendingFor = (address: string) => pendingOf(queryClient.getQueryData<OrganizationInvitation[]>(key) ?? [], address);

  /** Takes out one that the server says is not there: the list may not have been read again. */
  const forget = (id: string) => queryClient.setQueryData<OrganizationInvitation[]>(key, (list) => list?.filter((invitation) => invitation.id !== id));

  /** What the server answered is seen at once. */
  function store(change: (list: OrganizationInvitation[]) => OrganizationInvitation[]): void {
    queryClient.setQueryData<OrganizationInvitation[]>(key, (list) => list && change(list));
    void refresh();
  }

  /**
   * Null when the page was not up to date. When the same was asked for before and its answer was lost,
   * the pending invitation that is found is that one, but only if everything says so: another
   * administrator may have made it, and nobody is told of an email that was not sent.
   */
  async function send(url: string, body: string | undefined, { id, email, role, proofToken }: { id?: string; email: string; role: string | null; proofToken?: string | undefined }): Promise<Sending | null> {
    let result = null as Sending | null;
    const request = url + (body ?? "");
    const from = Date.now();
    await attempt(async () => {
      try {
        const sent = await apiRequest<OrganizationInvitation>(url, { method: "POST", ...(body ? { body } : {}), ...(proofToken ? { headers: { "X-AuthCenter-Reauthentication": proofToken } } : {}) });
        result = { sent };
      } catch (error) {
        // Past the limit of requests nothing was done.
        if (mayHaveBeenCreated(error) && !(error instanceof ApiError && error.status === 429)) unanswered.current.push({ request, from, to: Date.now() });
        if (refusedWith(error, ...SEEN_IN_LISTS)) await refresh();
        if (id && refusedWith(error, "INVITATION_NOT_FOUND")) forget(id);
        const there = refusedWith(error, "ALREADY_INVITED", "INVITATION_NOT_FOUND") ? pendingFor(email) : undefined;
        if (!there) throw error;
        const at = Date.parse(there.sentAt);
        const mine = there.role === role && unanswered.current.some((lost) => lost.request === request && at >= lost.from - CLOCK_MS && at <= lost.to + CLOCK_MS);
        result = mine ? { sent: there } : { there };
      }
      if (!("sent" in result)) return;
      unanswered.current = unanswered.current.filter((lost) => lost.request !== request);
      const { sent } = result;
      // It takes the place of whatever that address had.
      store((list) => [sent, ...list.filter((other) => other.state === "Accepted" || !sameAddress(other.email, sent.email))]);
    });
    return result;
  }

  return {
    pendingFor,

    invite: (email: string, role: InvitedRole, proofToken?: string) =>
      send(invitationsUrl(organization.id, applicationId), JSON.stringify(applicationId ? { email, ...(role.value ? { roleId: role.value } : {}) } : { email, role: role.value }), { email, role: role.shown, proofToken }),

    /** Each time it is sent it is another one. */
    resend: ({ id, email, role }: OrganizationInvitation) => send(`/api/organizations/${organization.id}/invitations/${id}/resend`, undefined, { id, email, role }),

    /**
     * «gone», also when somebody else took it away before; the one that took its place when somebody sent
     * it again meanwhile, which goes on; null when the page was not up to date.
     */
    async cancel({ id, email }: OrganizationInvitation): Promise<"gone" | { there: OrganizationInvitation } | null> {
      let there: OrganizationInvitation | undefined;
      const done = await attempt(async () => {
        try {
          await apiRequest<void>(`/api/organizations/${organization.id}/invitations/${id}`, { method: "DELETE" });
        } catch (error) {
          if (refusedWith(error, ...SEEN_IN_LISTS)) await refresh();
          if (!refusedWith(error, "INVITATION_NOT_FOUND")) throw error;
          // Without the list nobody knows whether another one took its place.
          const isUnread = queryClient.getQueryState(key)?.status === "error";
          forget(id);
          there = pendingFor(email);
          if (!there && isUnread) throw error;
        }
        if (!there) store((list) => list.filter((invitation) => invitation.id !== id));
      });
      return there ? { there } : done ? "gone" : null;
    }
  };
}

export type InvitationChanges = ReturnType<typeof useInvitationChanges>;
