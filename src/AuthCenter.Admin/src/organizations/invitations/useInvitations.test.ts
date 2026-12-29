import { act, waitFor } from "@testing-library/react";
import type { OrganizationInvitation } from "../../api/types";
import { type Answer, renderOrganizationHook } from "../../test/organizationHooks";
import { useOrganizationChanges } from "../useOrganization";
import { type InvitedRole, useInvitationChanges, useInvitationList } from "./useInvitations";

const NONE: InvitedRole = { value: "", shown: null };
const CASHIER: InvitedRole = { value: "1", shown: "Cajero" };
const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString();

function invitation(id: string, email: string, changes: Partial<OrganizationInvitation> = {}): OrganizationInvitation {
  return { id, email, state: "Pending", role: null, sentAt: new Date().toISOString(), expiresAt: "2027-01-05T18:00:00Z", acceptedAt: null, ...changes };
}

/** The changes to the invitations of an application, whose list the server has in `stored`. */
async function start(stored: OrganizationInvitation[], change: (method: string, path: string) => Answer) {
  /** Null while the list cannot be read. */
  const server: { stored: OrganizationInvitation[] | null } = { stored };
  const { result } = renderOrganizationHook(() => {
    const page = useOrganizationChanges();
    return { list: useInvitationList("shop"), refusal: page.refusal, changes: useInvitationChanges(page, "shop") };
  }, (method, path) => method !== "GET" ? change(method, path) : server.stored ? { data: server.stored } : { refusal: "INTERNAL_ERROR", status: 500 });
  await waitFor(() => expect(result.current.list.data).toEqual(stored));
  async function run<T>(action: (changes: ReturnType<typeof useInvitationChanges>) => Promise<T>): Promise<T | "failed"> {
    let answer: T | "failed" = "failed";
    await act(async () => { answer = await action(result.current.changes).catch(() => "failed" as const); });
    return answer;
  }
  return { result, server, run, listed: () => result.current.list.data?.map(({ id }) => id) };
}

afterEach(() => vi.unstubAllGlobals());

describe("an invitation whose answer was lost", () => {
  /** What is answered the second time, when the server has this one by then. */
  async function askTwice(there: () => OrganizationInvitation, first: Answer = "lost", role = NONE) {
    const answers: Answer[] = [first, { refusal: "ALREADY_INVITED" }];
    const { server, run } = await start([], () => answers.shift()!);
    expect(await run((changes) => changes.invite("ana@acme.com", role))).toBe("failed");
    server.stored = [there()];
    return run((changes) => changes.invite("ana@acme.com", role));
  }

  it("is the one that is there when it is asked again", async () => {
    expect(await askTwice(() => invitation("1", "ana@acme.com"))).toMatchObject({ sent: { id: "1" } });
    expect(await askTwice(() => invitation("1", "ana@acme.com", { role: "Cajero" }), "lost", CASHIER)).toMatchObject({ sent: { id: "1" } });
    expect(await askTwice(() => invitation("1", "ana@acme.com"), { refusal: "INTERNAL_ERROR", status: 500 })).toMatchObject({ sent: { id: "1" } });
  });

  it("is not one that somebody else made, for all that can be known", async () => {
    // With another role, at another time, or when nothing was lost.
    expect(await askTwice(() => invitation("1", "ana@acme.com", { role: "Gerente" }))).toMatchObject({ there: { id: "1" } });
    expect(await askTwice(() => invitation("1", "ana@acme.com", { sentAt: minutesAgo(1) }))).toMatchObject({ there: { id: "1" } });
    expect(await askTwice(() => invitation("1", "ana@acme.com"), { refusal: "RATE_LIMIT_EXCEEDED", status: 429 })).toMatchObject({ there: { id: "1" } });
  });

  it("is not that of another request", async () => {
    const answers: Answer[] = ["lost", { refusal: "ALREADY_INVITED" }];
    const { server, run } = await start([], () => answers.shift()!);
    await run((changes) => changes.invite("eva@acme.com", NONE));
    server.stored = [invitation("1", "ana@acme.com")];
    expect(await run((changes) => changes.invite("ana@acme.com", NONE))).toMatchObject({ there: { id: "1" } });
  });
});

it("one that a colleague has just made is not said to be sent", async () => {
  const { result, server, run } = await start([], () => ({ refusal: "ALREADY_INVITED" }));
  server.stored = [invitation("1", "ana@acme.com")];
  expect(await run((changes) => changes.invite("ana@acme.com", NONE))).toMatchObject({ there: { id: "1" } });
  expect(result.current.changes.pendingFor("ANA@acme.com")?.id).toBe("1");
});

it("the new one takes the place of what the address had, but for the one it accepted", async () => {
  const [accepted, expired, other] = [invitation("1", "ana@acme.com", { state: "Accepted" }), invitation("2", "ana@acme.com", { state: "Expired" }), invitation("3", "eva@acme.com")];
  const sent = invitation("4", "Ana@acme.com");
  const { server, run, listed } = await start([accepted, expired, other], () => ({ data: sent }));
  server.stored = [sent, accepted, other];
  await run((changes) => changes.invite("Ana@acme.com", CASHIER));
  expect(listed()).toEqual(["4", "1", "3"]);
});

describe("sending again one that is not there", () => {
  const old = invitation("1", "ana@acme.com", { sentAt: minutesAgo(60) });

  it("does not say that it was sent when a colleague had done it", async () => {
    const { server, run } = await start([old], () => ({ refusal: "INVITATION_NOT_FOUND", status: 404 }));
    server.stored = [invitation("2", "ana@acme.com")];
    expect(await run((changes) => changes.resend(old))).toMatchObject({ there: { id: "2" } });
  });

  it("finds the one that was sent from here without an answer", async () => {
    const answers: Answer[] = ["lost", { refusal: "INVITATION_NOT_FOUND", status: 404 }];
    const { server, run } = await start([old], () => answers.shift()!);
    expect(await run((changes) => changes.resend(old))).toBe("failed");
    server.stored = [invitation("2", "ana@acme.com")];
    expect(await run((changes) => changes.resend(old))).toMatchObject({ sent: { id: "2" } });
  });

  it("says that it is not there when there is no other", async () => {
    const { result, server, run } = await start([old], () => ({ refusal: "INVITATION_NOT_FOUND", status: 404 }));
    server.stored = [];
    expect(await run((changes) => changes.resend(old))).toBeNull();
    expect(result.current.refusal).not.toBe("");
  });
});

it("one that is not there is canceled, unless it was sent again", async () => {
  const { result, server, run, listed } = await start([invitation("1", "ana@acme.com")], () => ({ refusal: "INVITATION_NOT_FOUND", status: 404 }));
  server.stored = [invitation("2", "ana@acme.com")];
  expect(await run((changes) => changes.cancel(invitation("1", "ana@acme.com")))).toMatchObject({ there: { id: "2" } });
  expect(result.current.refusal).toBe("");
  server.stored = [];
  expect(await run((changes) => changes.cancel(invitation("2", "ana@acme.com")))).toBe("gone");
  await waitFor(() => expect(listed()).toEqual([]));
});

it("one that is not there is not said to be sent again, nor canceled, when the list cannot be read", async () => {
  const { result, server, run } = await start([invitation("1", "ana@acme.com")], () => ({ refusal: "INVITATION_NOT_FOUND", status: 404 }));
  server.stored = null;
  for (const change of ["resend", "cancel"] as const) {
    expect(await run<unknown>((changes) => changes[change](invitation("1", "ana@acme.com"))), change).toBeNull();
    expect(result.current.refusal, change).not.toBe("");
  }
});
