import { apiRequest, ApiError, getCsrfTokenForTests, setCsrfToken } from "./client";
import { errorMessage } from "./errors";

/** The browser now holds this user's session: it issues their token and rejects the stale one. */
function mockSessionOf(userId: string) {
  return vi.spyOn(globalThis, "fetch").mockImplementation((path, init) => {
    const json = (body: unknown, status = 200) => Promise.resolve(new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } }));
    if (path === "/ui-api/session") return json({ success: true, data: { user: { id: userId }, sessionId: "session-2", csrfToken: "fresh-token" } });
    return new Headers(init?.headers).get("X-AuthCenter-CSRF") === "fresh-token"
      ? json({ success: true, data: { saved: true } })
      : json({ success: false, errorCode: "INVALID_CSRF_TOKEN", message: "Invalid" }, 400);
  });
}

describe("apiRequest", () => {
  it("keeps CSRF in memory and adds it only to unsafe requests", async () => {
    setCsrfToken("csrf-test-value", "ana");
    const fetchMock = vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response(JSON.stringify({ success: true, data: { saved: true } }), {
      status: 200,
      headers: { "content-type": "application/json" }
    }));

    await apiRequest<{ saved: boolean }>("/api/example", { method: "POST", body: "{}" });

    const request = fetchMock.mock.calls[0];
    const init = request?.[1];
    expect(getCsrfTokenForTests()).toBe("csrf-test-value");
    expect(new Headers(init?.headers).get("X-AuthCenter-CSRF")).toBe("csrf-test-value");
    expect(init?.credentials).toBe("same-origin");
  });

  it("classifies forbidden responses without exposing server bodies", async () => {
    vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response(JSON.stringify({ success: false, errorCode: "FORBIDDEN", message: "No permitido" }), {
      status: 403,
      headers: { "content-type": "application/json", "x-trace-id": "trace-1" }
    }));

    const error = await apiRequest("/api/private").catch((value: unknown) => value);

    expect(error).toBeInstanceOf(ApiError);
    expect(error).toMatchObject({ status: 403, code: "FORBIDDEN", kind: "authorization", traceId: "trace-1" });
  });

  it("reads the trace id from the response body", async () => {
    vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response(JSON.stringify({ success: false, errorCode: "INTERNAL_ERROR", message: "Boom", traceId: "body-trace" }), {
      status: 500,
      headers: { "content-type": "application/json" }
    }));

    const error = await apiRequest("/api/private").catch((value: unknown) => value);

    expect(error).toMatchObject({ status: 500, kind: "transient", traceId: "body-trace" });
  });

  it("renews an expired CSRF token once and repeats the request", async () => {
    setCsrfToken("stale-token", "ana");
    const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });
    const fetchMock = vi.spyOn(globalThis, "fetch")
      .mockResolvedValueOnce(json({ success: false, errorCode: "INVALID_CSRF_TOKEN", message: "A valid same-origin CSRF token is required." }, 400))
      .mockResolvedValueOnce(json({ success: true, data: { user: { id: "ana" }, csrfToken: "fresh-token" } }))
      .mockResolvedValueOnce(json({ success: true, data: { saved: true } }));

    const result = await apiRequest<{ saved: boolean }>("/api/example", { method: "PUT", body: "{}" });

    expect(result).toEqual({ saved: true });
    expect(fetchMock.mock.calls[1]?.[0]).toBe("/ui-api/session");
    expect(new Headers(fetchMock.mock.calls[2]?.[1]?.headers).get("X-AuthCenter-CSRF")).toBe("fresh-token");
    expect(getCsrfTokenForTests()).toBe("fresh-token");
  });

  it("gives up after one CSRF renewal", async () => {
    setCsrfToken("stale-token", "ana");
    const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });
    const fetchMock = vi.spyOn(globalThis, "fetch")
      .mockResolvedValueOnce(json({ success: false, errorCode: "INVALID_CSRF_TOKEN", message: "Invalid" }, 400))
      .mockResolvedValueOnce(json({ success: true, data: { user: { id: "ana" }, csrfToken: "fresh-token" } }))
      .mockResolvedValueOnce(json({ success: false, errorCode: "INVALID_CSRF_TOKEN", message: "Invalid" }, 400));

    const error = await apiRequest("/api/example", { method: "DELETE" }).catch((value: unknown) => value);

    expect(error).toMatchObject({ status: 400, code: "INVALID_CSRF_TOKEN" });
    expect(fetchMock).toHaveBeenCalledTimes(3);
  });

  it("never repeats a request with the session of another user who signed in from a second tab", async () => {
    setCsrfToken("stale-token", "ana");
    const fetchMock = mockSessionOf("eva");

    const first = await apiRequest("/api/roles", { method: "POST", body: "{}" }).catch((value: unknown) => value);
    // Asking again changes nothing: the console still belongs to the user it was loaded with.
    const second = await apiRequest("/api/roles/1", { method: "DELETE" }).catch((value: unknown) => value);

    for (const error of [first, second]) {
      expect(error).toBeInstanceOf(ApiError);
      expect(error).toMatchObject({ status: 409, code: "SESSION_CHANGED" });
      expect(errorMessage(error)).toBe("La sesión cambió en otra pestaña. Recarga la página para continuar.");
    }
    expect(fetchMock.mock.calls.map(([path]) => path)).toEqual(["/api/roles", "/ui-api/session", "/api/roles/1", "/ui-api/session"]);
    expect(getCsrfTokenForTests()).toBe("stale-token");
  });

  it("stops every request that shares the renewal when the user changed", async () => {
    setCsrfToken("stale-token", "ana");
    const fetchMock = mockSessionOf("eva");

    const results = await Promise.allSettled([
      apiRequest("/api/roles/1", { method: "DELETE" }),
      apiRequest("/api/roles/2", { method: "DELETE" })
    ]);

    for (const result of results) expect(result).toMatchObject({ status: "rejected", reason: { code: "SESSION_CHANGED" } });
    expect(fetchMock.mock.calls.map(([path]) => path)).toEqual(["/api/roles/1", "/api/roles/2", "/ui-api/session"]);
  });

  it("reports the original error when the session cannot be read again", async () => {
    setCsrfToken("stale-token", "ana");
    const fetchMock = vi.spyOn(globalThis, "fetch")
      .mockResolvedValueOnce(new Response(JSON.stringify({ success: false, errorCode: "INVALID_CSRF_TOKEN", message: "Invalid" }), { status: 400, headers: { "content-type": "application/json" } }))
      .mockRejectedValueOnce(new TypeError("Failed to fetch"));

    const error = await apiRequest("/api/example", { method: "DELETE" }).catch((value: unknown) => value);

    expect(error).toMatchObject({ status: 400, code: "INVALID_CSRF_TOKEN" });
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it("sends one idempotency key per creation, reused by its retry", async () => {
    setCsrfToken("stale-token", "ana");
    const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });
    const fetchMock = vi.spyOn(globalThis, "fetch")
      .mockResolvedValueOnce(json({ success: false, errorCode: "INVALID_CSRF_TOKEN", message: "Invalid" }, 400))
      .mockResolvedValueOnce(json({ success: true, data: { user: { id: "ana" }, csrfToken: "fresh-token" } }))
      .mockResolvedValueOnce(json({ success: true, data: { id: "created" } }, 201));

    await apiRequest("/api/roles", { method: "POST", body: "{}" });

    const first = new Headers(fetchMock.mock.calls[0]?.[1]?.headers).get("Idempotency-Key");
    expect(first).toMatch(/^[0-9a-f-]{36}$/);
    expect(new Headers(fetchMock.mock.calls[2]?.[1]?.headers).get("Idempotency-Key")).toBe(first);
  });

  it("keeps an explicit idempotency key", async () => {
    const fetchMock = vi.spyOn(globalThis, "fetch").mockResolvedValue(new Response(JSON.stringify({ success: true }), { status: 200, headers: { "content-type": "application/json" } }));

    await apiRequest("/api/event-hooks/deliveries/1/replay", { method: "POST", headers: { "Idempotency-Key": "chosen-key" } });

    expect(new Headers(fetchMock.mock.calls[0]?.[1]?.headers).get("Idempotency-Key")).toBe("chosen-key");
  });
});

