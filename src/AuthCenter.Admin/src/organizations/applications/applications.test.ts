import { ApiError } from "../../api/client";
import type { OrganizationApplication } from "../../api/types";
import { applicationState, describeApplicationError, describePromotionError, isStored, limitReached, nobodyEnters, whoEntered } from "./applications";

const application: OrganizationApplication = {
  id: "5f0f5a3c-6a0e-4a53-9a55-0d8f4f4f4f4f", name: "Tienda web", type: "Web", isActive: true, inTesting: true, people: 3, clientId: "app-1", authority: "https://authcenter.example",
  scopes: ["openid", "email"], access: { entry: "Open", allowPassword: true, allowEmailLink: false, requireMfa: false, emailDomains: [], defaultRoleId: null },
  appearance: { name: "Tienda web", primaryColor: "#2563EB", backgroundColor: "#F8FAFC", logoUrl: null, supportUrl: null, privacyUrl: null, termsUrl: null },
  redirectUris: ["https://tienda.acme.com/entrar", "https://acme.com/entrar"], postLogoutRedirectUris: [], allowedOrigins: [],
  backchannelLogoutUri: null, maxPeopleInTesting: 25, createdAt: "2026-12-20T10:00:00Z", productionAt: null, productionProblems: [], version: 4, connectionVersion: 9
};

describe("what the list says of an application", () => {
  it("counts the people while it is in testing", () => {
    const said = [0, 1, 25].map((people) => applicationState({ ...application, people }, 25));
    expect(said).toEqual(["En pruebas · 0 de 25 personas", "En pruebas · 1 de 25 personas", "En pruebas · 25 de 25 personas"]);
    expect(applicationState({ ...application, isActive: false }, 25)).toBe("Desactivada");
    expect(applicationState({ ...application, inTesting: false }, 25)).toBe("En producción");
  });

  it("counts those who are on for the limit", () => {
    const list = { applications: [application, { ...application, isActive: false }], maxPeopleInTesting: 25, maxApplicationsIncludingInactive: 50, canCreate: false };
    expect(limitReached(list)).toContain("(1)");
    // To turn one off would not make room.
    expect(limitReached({ ...list, maxApplicationsIncludingInactive: 2 }))
      .toBe("La empresa ya creó 2 aplicaciones, contando las desactivadas, y no puede crear más. Reactiva una que ya no uses y cambia sus datos.");
  });

  it("warns when nobody else fits", () => {
    expect(whoEntered({ ...application, people: 24 })).toBeNull();
    expect(whoEntered({ ...application, people: 25 })).toContain("nadie más puede entrar");
    expect(whoEntered({ ...application, people: 25, inTesting: false })).toBeNull();
  });
});

it("knows when nobody can enter", () => {
  const closed: OrganizationApplication = { ...application, access: { ...application.access, entry: "InviteOnly" }, people: 0 };
  expect(nobodyEnters(closed)).toBe(true);
  expect(nobodyEnters({ ...closed, people: 1 })).toBe(false);
  expect(nobodyEnters({ ...closed, access: application.access })).toBe(false);
  // It is off, which is what is told of it.
  expect(nobodyEnters({ ...closed, isActive: false })).toBe(false);
});

it("recognizes what was sent in what is stored", () => {
  expect(isStored(application, { name: "Tienda web", isActive: true })).toBe(true);
  expect(isStored(application, { name: "Tienda", isActive: true })).toBe(false);
  expect(isStored(application, { redirectUris: application.redirectUris, backchannelLogoutUri: null })).toBe(true);
  // The server stores the host as browsers send it.
  expect(isStored({ ...application, redirectUris: [`https://${new URL("https://tiendañ.com").host}/x`] }, { redirectUris: ["https://tiendañ.com/x"] })).toBe(true);
  expect(isStored({ ...application, redirectUris: ["https://a.com/"] }, { redirectUris: ["https://a.com"] })).toBe(false);
});

it("explains the refusals of an application in its own words", () => {
  for (const code of ["APPLICATION_LIMIT_REACHED", "APPLICATION_TOTAL_LIMIT_REACHED", "CONCURRENCY_CONFLICT", "IDEMPOTENCY_KEY_IN_PROGRESS", "APPLICATION_NOT_FOUND", "APPLICATION_INACTIVE"]) {
    const text = describeApplicationError(new ApiError(409, code, "An English message.", [], "trace-9"));
    expect(text).toContain("aplicaci");
    expect(text).not.toMatch(/English|equipo|trace-9/);
  }
  expect(describeApplicationError(new TypeError("Failed to fetch"))).toContain("conexión");
});

it("does not speak of saving when it did not go to production", () => {
  for (const code of ["CONCURRENCY_CONFLICT", "APPLICATION_NOT_READY", "APPLICATION_INACTIVE"]) {
    const text = describePromotionError(new ApiError(409, code, "An English message.", ["'https://a.com' must use HTTPS."], "trace-9"));
    expect(text).toMatch(/^No pasó a producción: /);
    expect(text).not.toMatch(/English|must|guardar|trace-9/);
  }
  expect(describePromotionError(new ApiError(404, "APPLICATION_NOT_FOUND", ""))).toContain("ya no está en esta empresa");
});
