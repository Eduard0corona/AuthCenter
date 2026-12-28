import { ApiError } from "../../api/client";
import type { OrganizationApplication } from "../../api/types";
import { applicationState, describeApplicationError, limitReached, whoEntered } from "./applications";

const application: OrganizationApplication = {
  id: "5f0f5a3c-6a0e-4a53-9a55-0d8f4f4f4f4f", name: "Tienda web", type: "Web", isActive: true, inTesting: true, people: 3, clientId: "app-1", authority: "https://authcenter.example",
  scopes: ["openid", "email"], entry: "Open", redirectUris: ["https://tienda.acme.com/entrar", "https://acme.com/entrar"], postLogoutRedirectUris: [], allowedOrigins: [],
  backchannelLogoutUri: null, maxPeopleInTesting: 25, createdAt: "2026-12-20T10:00:00Z", version: 4, connectionVersion: 9
};

describe("what the list says of an application", () => {
  it("counts the people while it is in testing", () => {
    const said = [0, 1, 25].map((people) => applicationState({ ...application, people }, 25));
    expect(said).toEqual(["En pruebas · 0 de 25 personas", "En pruebas · 1 de 25 personas", "En pruebas · 25 de 25 personas"]);
    expect(applicationState({ ...application, isActive: false }, 25)).toBe("Desactivada");
    expect(applicationState({ ...application, inTesting: false }, 25)).toBe("En producción");
  });

  it("counts those who are on for the limit", () => {
    expect(limitReached([application, { ...application, isActive: false }])).toContain("(1)");
  });

  it("warns when nobody else fits", () => {
    expect(whoEntered({ ...application, people: 24 })).toBeNull();
    expect(whoEntered({ ...application, people: 25 })).toContain("nadie más puede entrar");
    expect(whoEntered({ ...application, people: 25, inTesting: false })).toBeNull();
  });
});

it("explains the refusals of an application in its own words", () => {
  for (const code of ["APPLICATION_LIMIT_REACHED", "CONCURRENCY_CONFLICT", "IDEMPOTENCY_KEY_IN_PROGRESS", "APPLICATION_NOT_FOUND"]) {
    const text = describeApplicationError(new ApiError(409, code, "An English message.", [], "trace-9"));
    expect(text).toContain("aplicaci");
    expect(text).not.toMatch(/English|equipo|trace-9/);
  }
  expect(describeApplicationError(new TypeError("Failed to fetch"))).toContain("conexión");
});
