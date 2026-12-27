import { afterEach, describe, expect, it, vi } from "vitest";
import { apiRequest, configureClient, loginUrl } from "./client";

afterEach(() => configureClient({ applicationCode: "AUTHCENTER" }));

describe("configureClient", () => {
  it("signs in to the console until another frontend says which application it is", () => {
    expect(loginUrl("/admin-v2/users?page=2")).toBe("/login?application=AUTHCENTER&return_url=%2Fadmin-v2%2Fusers%3Fpage%3D2");

    configureClient({ applicationCode: "AUTHCENTER_ORGANIZATIONS" });

    expect(loginUrl("/empresas/")).toBe("/login?application=AUTHCENTER_ORGANIZATIONS&return_url=%2Fempresas%2F");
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
