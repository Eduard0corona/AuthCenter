import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { renderHook } from "@testing-library/react";
import type { ReactNode } from "react";
import { MemoryRouter, Outlet, Route, Routes } from "react-router-dom";
import type { OrganizationContext } from "../organizations/useOrganization";

/** What the server answers to a request: its data, a refusal, or nothing at all. */
export type Answer = { data: unknown } | { refusal: string; status?: number } | "lost";

/** Renders a hook of the organizations panel in the page of an administrator, over simulated answers by method and path. */
export function renderOrganizationHook<T>(hook: () => T, answer: (method: string, path: string, body: unknown) => Answer) {
  const context = { organization: { id: "acme", name: "Acme", status: "Active", role: "Administrator" }, canManage: true, depart: vi.fn(), secret: null, showSecret: vi.fn() } as unknown as OrganizationContext;
  vi.stubGlobal("fetch", vi.fn((url: string, init: RequestInit = {}) => {
    const given = answer(init.method ?? "GET", url.replace("/api/organizations/acme", ""), typeof init.body === "string" ? JSON.parse(init.body) as unknown : undefined);
    if (given === "lost") return Promise.reject(new TypeError("Failed to fetch"));
    const [status, body] = "data" in given ? [200, { success: true, data: given.data }] : [given.status ?? 409, { success: false, errorCode: given.refusal, message: "" }];
    return Promise.resolve(new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } }));
  }));
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return renderHook(hook, {
    wrapper: ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={client}>
        <MemoryRouter><Routes><Route element={<Outlet context={context} />}><Route index element={children} /></Route></Routes></MemoryRouter>
      </QueryClientProvider>
    )
  });
}
