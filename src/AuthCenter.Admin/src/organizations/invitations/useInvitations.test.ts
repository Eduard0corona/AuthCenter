import { act, waitFor } from "@testing-library/react";
import type { OrganizationInvitation } from "../../api/types";
import { type Answer, renderOrganizationHook } from "../../test/organizationHooks";
import { useOrganizationChanges } from "../useOrganization";
import { useInvitationChanges, useInvitationList } from "./useInvitations";

function invitation(id: string, email: string, changes: Partial<OrganizationInvitation> = {}): OrganizationInvitation {
  return { id, email, state: "Pending", role: null, sentAt: "2026-12-29T18:00:00Z", expiresAt: "2027-01-05T18:00:00Z", acceptedAt: null, ...changes };
}

/** The changes to the invitations of an application, whose list the server has in `stored`. */
async function start(stored: OrganizationInvitation[], change: (method: string, path: string) => Answer) {
  const server = { stored };
  const { result } = renderOrganizationHook(() => {
    const page = useOrganizationChanges();
    return { list: useInvitationList("shop"), refusal: page.refusal, changes: useInvitationChanges(page, "shop") };
  }, (method, path) => method === "GET" ? { data: server.stored } : change(method, path));
  await waitFor(() => expect(result.current.list.data).toEqual(stored));
  return { result, server, listed: () => result.current.list.data?.map(({ id }) => id) };
}

afterEach(() => vi.unstubAllGlobals());

it("an invitation whose answer was lost is found when it is sent again", async () => {
  const answers: Answer[] = ["lost", { refusal: "ALREADY_INVITED" }];
  const { result, server, listed } = await start([], () => answers.shift()!);
  await act(() => expect(result.current.changes.invite("ana@acme.com", "")).rejects.toThrow("Failed to fetch"));
  server.stored = [invitation("1", "ana@acme.com")];
  let sent: OrganizationInvitation | null = null;
  await act(async () => { sent = await result.current.changes.invite("ana@acme.com", ""); });
  expect(sent).toMatchObject({ id: "1" });
  await waitFor(() => expect(listed()).toEqual(["1"]));
});

it("one that somebody else had made is not taken for the lost one", async () => {
  // Without a lost answer, or with one for another address, or when it was there before.
  const before = invitation("1", "ana@acme.com");
  const answers: Answer[] = [{ refusal: "ALREADY_INVITED" }, "lost", { refusal: "ALREADY_INVITED" }, "lost", { refusal: "ALREADY_INVITED" }];
  const { result } = await start([before], () => answers.shift()!);
  const invite = (email: string) => act(() => expect(result.current.changes.invite(email, "")).rejects.toThrow());
  for (const email of ["ana@acme.com", "eva@acme.com", "ana@acme.com", "ana@acme.com", "ana@acme.com"]) await invite(email);
  expect(answers).toEqual([]);
  expect(result.current.changes.pendingFor("ANA@acme.com")).toEqual(before);
});

it("one that a colleague has just made is not said to be sent", async () => {
  const { result, server } = await start([], () => ({ refusal: "ALREADY_INVITED" }));
  server.stored = [invitation("1", "ana@acme.com")];
  await act(() => expect(result.current.changes.invite("ana@acme.com", "")).rejects.toThrow());
  expect(result.current.changes.pendingFor("ana@acme.com")?.id).toBe("1");
});

it("the new one takes the place of what the address had, but for the one it accepted", async () => {
  const [accepted, expired, other] = [invitation("1", "ana@acme.com", { state: "Accepted" }), invitation("2", "ana@acme.com", { state: "Expired" }), invitation("3", "eva@acme.com")];
  const sent = invitation("4", "Ana@acme.com");
  const { result, server, listed } = await start([accepted, expired, other], () => ({ data: sent }));
  server.stored = [sent, accepted, other];
  await act(async () => { await result.current.changes.invite("Ana@acme.com", "cashier"); });
  expect(listed()).toEqual(["4", "1", "3"]);
});

it("sending again one that is not there finds the one that took its place", async () => {
  const { result, server } = await start([invitation("1", "ana@acme.com")], () => ({ refusal: "INVITATION_NOT_FOUND", status: 404 }));
  server.stored = [invitation("2", "ana@acme.com")];
  let sent: OrganizationInvitation | null = null;
  await act(async () => { sent = await result.current.changes.resend(invitation("1", "ana@acme.com")); });
  expect(sent).toMatchObject({ id: "2" });
  server.stored = [];
  await act(async () => { sent = await result.current.changes.resend(invitation("2", "ana@acme.com")); });
  expect(sent).toBeNull();
  expect(result.current.refusal).not.toBe("");
});

it("one that is not there is canceled, unless it was sent again", async () => {
  const { result, server, listed } = await start([invitation("1", "ana@acme.com")], () => ({ refusal: "INVITATION_NOT_FOUND", status: 404 }));
  server.stored = [invitation("2", "ana@acme.com")];
  let done = true;
  await act(async () => { done = await result.current.changes.cancel(invitation("1", "ana@acme.com")); });
  expect(done).toBe(false);
  server.stored = [];
  await act(async () => { done = await result.current.changes.cancel(invitation("2", "ana@acme.com")); });
  expect(done).toBe(true);
  await waitFor(() => expect(listed()).toEqual([]));
});
