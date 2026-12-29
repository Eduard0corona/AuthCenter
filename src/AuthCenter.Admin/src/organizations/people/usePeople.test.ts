import { act, waitFor } from "@testing-library/react";
import type { ApplicationPerson, ApplicationRole } from "../../api/types";
import { type Answer, renderOrganizationHook } from "../../test/organizationHooks";
import { useOrganizationChanges } from "../useOrganization";
import { usePeopleChanges, usePeopleList, useRoleList } from "./usePeople";

const person = (userId: string, roles: ApplicationPerson["roles"] = []): ApplicationPerson => ({ userId, fullName: userId, email: `${userId}@acme.com`, roles, joinedAt: "2026-12-20T10:00:00Z", lastEntryAt: null });
const role = (id: string, name: string): ApplicationRole => ({ id, name, people: 0, isDefault: false });

function one(people: ApplicationPerson[], path: string): Answer {
  const found = people.find(({ userId }) => path.endsWith(`/people/${userId}`));
  return found ? { data: found } : { refusal: "PERSON_NOT_FOUND", status: 404 };
}

async function start(change: (method: string, path: string, body: unknown) => Answer) {
  const server = { people: [person("ana"), person("eva")], roles: [role("1", "Cajero")] };
  const { result } = renderOrganizationHook(() => {
    const page = useOrganizationChanges();
    return { people: usePeopleList("shop", "", 1), roles: useRoleList("shop"), refusal: page.refusal, changes: usePeopleChanges(page, "shop") };
  }, (method, path, body) => method !== "GET" ? change(method, path, body)
    : path.includes("/roles") ? { data: server.roles }
    : path.includes("?") ? { data: { people: server.people, total: server.people.length, page: 1, pageSize: 50 } } : one(server.people, path));
  await waitFor(() => { expect(result.current.people.data).toBeDefined(); expect(result.current.roles.data).toBeDefined(); });
  return { result, server };
}

afterEach(() => vi.unstubAllGlobals());

it("whoever is not there any more is out", async () => {
  const { result, server } = await start((method, path) => method === "DELETE" && path === "/applications/shop/people/ana" ? { refusal: "PERSON_NOT_FOUND", status: 404 } : "lost");
  server.people = [person("eva")];
  let done = false;
  await act(async () => { done = await result.current.changes.remove(person("ana")); });
  expect(done).toBe(true);
  expect(result.current.people.data?.people.map(({ userId }) => userId)).toEqual(["eva"]);
  // The connection failed: it is told where it was asked.
  await act(() => expect(result.current.changes.remove(person("eva"))).rejects.toThrow("Failed to fetch"));
});

it("gives all the roles that were chosen, also none", async () => {
  const sent: unknown[] = [];
  const { result, server } = await start((_, __, body) => {
    sent.push(body);
    server.people = [person("ana", [{ id: "1", name: "Cajero" }]), person("eva")];
    return { data: server.people[0] };
  });
  await act(async () => { await result.current.changes.setRoles(person("ana"), ["1"]); });
  expect(result.current.people.data?.people[0]?.roles).toEqual([{ id: "1", name: "Cajero" }]);
  await act(async () => { await result.current.changes.setRoles(person("ana"), []); });
  expect(sent).toEqual([{ roleIds: ["1"], expectedRoleIds: [] }, { roleIds: [], expectedRoleIds: [] }]);
});

it("does not change the roles over those that a colleague gave", async () => {
  const { result, server } = await start((_, __, body) => {
    expect(body).toEqual({ roleIds: ["2"], expectedRoleIds: [] });
    return { refusal: "CONCURRENCY_CONFLICT" };
  });
  server.people = [person("ana", [{ id: "1", name: "Cajero" }]), person("eva")];
  let answer: unknown;
  await act(async () => { answer = await result.current.changes.setRoles(person("ana"), ["2"]); });
  expect(answer).toBe("conflict");
  // It is told in the question, which goes on open.
  expect(result.current.refusal).toBe("");
  await act(async () => { answer = await result.current.changes.read(person("ana")); });
  expect(answer).toEqual(server.people[0]);
  await waitFor(() => expect(result.current.people.data?.people).toEqual(server.people));
  server.people = [person("eva")];
  await act(async () => { answer = await result.current.changes.read(person("ana")); });
  expect(answer).toBeNull();
});

it("a role that exists is read again, for it to be seen in the list", async () => {
  const answers: Answer[] = [{ refusal: "ROLE_EXISTS" }, { data: role("3", "Bodega") }];
  const { result, server } = await start(() => answers.shift()!);
  server.roles = [role("1", "Cajero"), role("2", "Gerente")];
  await act(() => expect(result.current.changes.createRole("gerente")).rejects.toThrow());
  expect(result.current.roles.data?.map(({ name }) => name)).toEqual(["Cajero", "Gerente"]);
  server.roles = [role("3", "Bodega"), ...server.roles];
  await act(async () => { await result.current.changes.createRole("Bodega"); });
  expect(result.current.roles.data?.map(({ name }) => name)).toEqual(["Bodega", "Cajero", "Gerente"]);
});

it("a role that is not there any more is deleted, and one in use is not", async () => {
  const answers: Answer[] = [{ refusal: "ROLE_IN_USE" }, { refusal: "ROLE_NOT_FOUND", status: 404 }];
  const { result, server } = await start(() => answers.shift()!);
  await act(() => expect(result.current.changes.deleteRole(role("1", "Cajero"))).rejects.toThrow());
  expect(result.current.roles.data).toHaveLength(1);
  server.roles = [];
  let done = false;
  await act(async () => { done = await result.current.changes.deleteRole(role("1", "Cajero")); });
  expect(done).toBe(true);
  await waitFor(() => expect(result.current.roles.data).toEqual([]));
  expect(result.current.refusal).toBe("");
});
