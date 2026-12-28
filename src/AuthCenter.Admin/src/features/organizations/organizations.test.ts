import { describe, expect, it } from "vitest";
import { ApiError } from "../../api/client";
import type { OrganizationDomainState, OrganizationStatus } from "../../api/types";
import { actionTexts, allowedActions, describeOrganizationError, domainState, isOutdated, organizationFilters, organizationStatus, validateChange } from "./organizations";

function refusal(code: string, status = 409) {
  return new ApiError(status, code, `English text of ${code}.`, [], "trace-7");
}

describe("what can be done with an organization", () => {
  it("offers each action only in the states where the server accepts it", () => {
    expect(allowedActions("Active")).toEqual(["appoint", "suspend"]);
    expect(allowedActions("Suspended")).toEqual(["reactivate", "appoint"]);
    expect(allowedActions("Closed")).toEqual(["reopen", "suspend"]);
    expect(allowedActions("Other" as OrganizationStatus)).toEqual([]);
  });

  it("says what each action causes, which depends on the state it starts from", () => {
    expect(actionTexts("suspend", "Acme", "Active").detail).toContain("Se apagan sus aplicaciones");
    expect(actionTexts("suspend", "Acme", "Closed").detail).toContain("ya están apagadas");
    expect(actionTexts("reactivate", "Acme", "Suspended").detail).toContain("las que ya estaban apagadas antes siguen así");
    expect(actionTexts("reopen", "Acme", "Closed").title).toBe("Reabrir Acme");
    expect(actionTexts("appoint", "Acme", "Active").detail).toContain("todo el equipo recibirá un correo");
    // Only a suspension shows its reason to the team.
    expect(actionTexts("suspend", "Acme", "Active").reasonHelp).toContain("verá este motivo");
    for (const action of ["reactivate", "reopen", "appoint"] as const) expect(actionTexts(action, "Acme", "Closed").reasonHelp).toContain("no lo ve");
  });

  it("names the states, and shows as they come those it does not know", () => {
    expect(organizationStatus("Active")).toEqual({ label: "Activa", tone: "active" });
    expect(organizationStatus("Suspended")).toEqual({ label: "Suspendida", tone: "warning" });
    expect(organizationStatus("Closed")).toEqual({ label: "Cerrada", tone: "inactive" });
    expect(organizationStatus("Other" as OrganizationStatus)).toEqual({ label: "Other", tone: "inactive" });

    const stateOf = (state: OrganizationDomainState, losesOn: string | null = null) => domainState({ state, losesOn });
    expect(stateOf("Pending")).toEqual({ label: "Sin comprobar", tone: "inactive" });
    expect(stateOf("Verified")).toEqual({ label: "Comprobado", tone: "active" });
    expect(stateOf("Verified", "2027-01-18T12:00:00Z")).toEqual({ label: "Por revisar", tone: "warning" });
    expect(stateOf("Lost")).toEqual({ label: "Ya no está comprobado", tone: "warning" });
    expect(stateOf("Other" as OrganizationDomainState)).toEqual({ label: "Other", tone: "inactive" });
  });
});

describe("the data of a change", () => {
  it("trims it and asks for a reason that fits", () => {
    expect(validateChange("suspend", { email: "", reason: "  Impago. " })).toEqual({ ok: true, payload: { reason: "Impago." } });
    expect(validateChange("suspend", { email: "", reason: "   " })).toEqual({ ok: false, errors: { reason: "Escribe el motivo." } });
    expect(validateChange("suspend", { email: "", reason: "a".repeat(500) }).ok).toBe(true);
    expect(validateChange("suspend", { email: "", reason: "a".repeat(501) })).toEqual({ ok: false, errors: { reason: "El motivo puede tener hasta 500 caracteres." } });
  });

  it("asks for an email only to appoint an administrator", () => {
    expect(validateChange("appoint", { email: " eva@acme.test ", reason: "x" })).toEqual({ ok: true, payload: { email: "eva@acme.test", reason: "x" } });
    for (const email of ["", "eva", "@acme.test", "eva@", "eva@a b", "a@b@c"]) expect(validateChange("appoint", { email, reason: "x" })).toEqual({ ok: false, errors: { email: "Escribe un correo válido." } });
  });
});

describe("failures", () => {
  it("explains in Spanish every code of the service", () => {
    for (const code of ["ORGANIZATION_NOT_FOUND", "ORGANIZATION_STATE_INVALID", "USER_NOT_ELIGIBLE", "USER_ALREADY_ADMINISTRATOR", "PANEL_ACCESS_WITHDRAWN", "CONCURRENCY_CONFLICT", "REAUTHENTICATION_REQUIRED", "ACCOUNT_LOCKED", "RATE_LIMIT_EXCEEDED", "IDEMPOTENCY_KEY_IN_PROGRESS", "IDEMPOTENCY_KEY_REUSED", "VALIDATION_FAILED", "FORBIDDEN"]) {
      expect(describeOrganizationError(refusal(code)), code).not.toContain("English");
    }
    expect(describeOrganizationError(refusal("USER_NOT_ELIGIBLE"))).toContain("cuenta de AuthCenter activa y con el correo confirmado");
    expect(describeOrganizationError(refusal("PANEL_ACCESS_WITHDRAWN"))).toContain("Devuélveselo en su página de usuario");
    expect(describeOrganizationError(new TypeError("Failed to fetch"))).toContain("No pudimos conectar");
  });

  it("knows which ones mean that the page is out of date", () => {
    for (const code of ["ORGANIZATION_STATE_INVALID", "CONCURRENCY_CONFLICT"]) expect(isOutdated(refusal(code))).toBe(true);
    expect(isOutdated(refusal("PRECONDITION_FAILED", 412))).toBe(true);
    for (const code of ["USER_NOT_ELIGIBLE", "USER_ALREADY_ADMINISTRATOR", "PANEL_ACCESS_WITHDRAWN", "IDEMPOTENCY_KEY_IN_PROGRESS"]) expect(isOutdated(refusal(code))).toBe(false);
    expect(isOutdated(new Error("x"))).toBe(false);
  });
});

describe("the filters of the list", () => {
  it("ignores values that the server does not know", () => {
    expect(organizationFilters(new URLSearchParams("search=acme&status=Closed&withoutAdministrator=true&page=2&pageSize=50"))).toEqual({ search: "acme", status: "Closed", withoutAdministrator: "true", page: 2, pageSize: 50 });
    expect(organizationFilters(new URLSearchParams("status=Other&withoutAdministrator=yes&page=-1&pageSize=7"))).toEqual({ search: "", status: "", withoutAdministrator: "", page: 1, pageSize: 20 });
  });
});
