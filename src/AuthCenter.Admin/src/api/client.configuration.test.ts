import { afterEach, describe, expect, it, vi } from "vitest";
import { apiRequest, configureClient, loginUrl } from "./client";

afterEach(() => {
  configureClient({ applicationCode: "AUTHCENTER" });
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe("configureClient", () => {
  it("signs in to the console until another frontend says which application it is", () => {
    expect(loginUrl("/admin-v2/users?page=2")).toBe("/login?application=AUTHCENTER&return_url=%2Fadmin-v2%2Fusers%3Fpage%3D2");

    configureClient({ applicationCode: "AUTHCENTER_ORGANIZATIONS" });

    expect(loginUrl("/empresas/")).toBe("/login?application=AUTHCENTER_ORGANIZATIONS&return_url=%2Fempresas%2F");
  });

  it("signs in again after any 401 in the console, which configures nothing", async () => {
    vi.resetModules();
    const { apiRequest: consoleRequest } = await import("./client");
    const replace = vi.fn();
    vi.stubGlobal("location", { pathname: "/admin-v2/users", search: "", hash: "", replace });
    const answer = (status: number, errorCode: string) => vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response(JSON.stringify({ success: false, errorCode, message: "" }), {
      status, headers: { "content-type": "application/json" }
    }));

    answer(403, "ORGANIZATION_SIGN_IN_REQUIRED");
    await expect(consoleRequest("/api/users")).rejects.toMatchObject({ status: 403 });
    expect(replace).not.toHaveBeenCalled();

    answer(401, "INVALID_REAUTHENTICATION");
    await expect(consoleRequest("/api/auth/reauth/password", { method: "POST", body: "{}" })).rejects.toMatchObject({ status: 401 });
    expect(replace).toHaveBeenCalledExactlyOnceWith("/login?application=AUTHCENTER&return_url=%2Fadmin-v2%2Fusers");
  });

  it("asks the frontend which refusals need a sign-in", async () => {
    const needsSignIn = vi.fn().mockReturnValue(false);
    configureClient({ applicationCode: "AUTHCENTER_ORGANIZATIONS", needsSignIn });
    vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response(JSON.stringify({ success: false, errorCode: "INVALID_REAUTHENTICATION", message: "Reauthentication failed." }), {
      status: 401, headers: { "content-type": "application/json" }
    }));

    await expect(apiRequest("/api/auth/reauth/password", { method: "POST", body: "{}" })).rejects.toMatchObject({ status: 401, code: "INVALID_REAUTHENTICATION" });

    expect(needsSignIn).toHaveBeenCalledWith(401, "INVALID_REAUTHENTICATION");
  });
});
