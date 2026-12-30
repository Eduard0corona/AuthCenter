import { ApiError } from "../api/client";
import type { OrganizationMember } from "../api/types";
import {
  creationAttempt, creationBlockedReason, describeError, httpsUrl, inSentence, isNoLongerMember, isOnlyAdministrator, isIdentifier, isOutdated,
  mayHaveBeenCreated, needsSignIn, nameError, roleLabel
} from "./organizations";

function member(userId: string, role: OrganizationMember["role"], isActive = true, canOpenPanel = isActive): OrganizationMember {
  return { userId, role, isActive, canOpenPanel, fullName: userId, email: `${userId}@example.test`, joinedAt: "2026-12-27T10:00:00Z", version: 1 };
}

describe("the links of the terms", () => {
  it("accepts only https addresses", () => {
    expect(httpsUrl("https://authcenter.example/terminos")).toBe("https://authcenter.example/terminos");
    for (const unsafe of ["http://authcenter.example/terminos", "javascript:alert(1)", "/terminos", "", null, undefined])
      expect(httpsUrl(unsafe)).toBeNull();
  });
});

describe("the name of an organization", () => {
  it("asks for 2 to 100 characters without counting the surrounding spaces", () => {
    expect(nameError(" A ")).not.toBeNull();
    expect(nameError("a".repeat(101))).not.toBeNull();
    expect(nameError("  Peñafiel S.A. de C.V.  ")).toBeNull();
    expect(nameError(` ${"a".repeat(100)} `)).toBeNull();
  });
});

it("keeps the order of a sentence with a name from right to left", () => {
  for (const name of ["Ana Ruiz", "Peñafiel S.A. de C.V.", "Łukasz", "田中"]) expect(inSentence(name)).toBe(name);
  expect(inSentence("شركة")).toBe("\u2068شركة\u2069");
  // Nor does a mark that turns the text around go on after the name.
  expect(inSentence("Ana\u202e\u2069 Ruiz")).toBe("\u2068Ana Ruiz\u2069");
});

describe("one attempt to create an organization", () => {
  it("keeps its key while the same request is sent again, and changes it with the request", () => {
    const first = creationAttempt(null, "acme");
    expect(creationAttempt(first, "acme").key).toBe(first.key);
    expect(creationAttempt(first, "other").key).not.toBe(first.key);
  });

  it("ends when the server answers what it decided", () => {
    expect(mayHaveBeenCreated(new TypeError("Failed to fetch"))).toBe(true);
    expect(mayHaveBeenCreated(new ApiError(503, "REQUEST_FAILED", ""))).toBe(true);
    expect(mayHaveBeenCreated(new ApiError(409, "IDEMPOTENCY_KEY_IN_PROGRESS", ""))).toBe(true);
    expect(mayHaveBeenCreated(new ApiError(409, "TERMS_CHANGED", ""))).toBe(false);
    expect(mayHaveBeenCreated(new ApiError(400, "VALIDATION_FAILED", ""))).toBe(false);
  });
});

describe("the only administrator", () => {
  it("is the one no other active account can replace", () => {
    const ana = member("ana", "Administrator");
    expect(isOnlyAdministrator([ana, member("leo", "Reader")], ana)).toBe(true);
    expect(isOnlyAdministrator([ana, member("eva", "Administrator", false)], ana)).toBe(true);
    // Their account is active, but their access to the panel was withdrawn: the server does not count them.
    expect(isOnlyAdministrator([ana, member("eva", "Administrator", true, false)], ana)).toBe(true);
    expect(isOnlyAdministrator([ana, member("eva", "Administrator")], ana)).toBe(false);
    expect(isOnlyAdministrator([ana, member("leo", "Reader")], member("leo", "Reader"))).toBe(false);
  });
});

describe("what a refusal means", () => {
  it("needs a sign-in without a session or with that of another application, not after a wrong password", () => {
    expect(needsSignIn(401, undefined)).toBe(true);
    expect(needsSignIn(403, "ORGANIZATION_SIGN_IN_REQUIRED")).toBe(true);
    expect(needsSignIn(401, "INVALID_REAUTHENTICATION")).toBe(false);
    expect(needsSignIn(401, "ACCOUNT_LOCKED")).toBe(false);
    expect(needsSignIn(404, "ORGANIZATION_NOT_FOUND")).toBe(false);
    expect(needsSignIn(403, "ORGANIZATION_ROLE_REQUIRED")).toBe(false);
  });

  it("tells a lost membership from a change made meanwhile", () => {
    expect(isNoLongerMember(new ApiError(404, "ORGANIZATION_NOT_FOUND", ""))).toBe(true);
    expect(isNoLongerMember(new ApiError(404, "REQUEST_FAILED", ""))).toBe(false);
    for (const code of ["ORGANIZATION_ROLE_REQUIRED", "ORGANIZATION_SUSPENDED", "ORGANIZATION_MEMBER_NOT_FOUND", "CONCURRENCY_CONFLICT", "LAST_ORGANIZATION_ADMINISTRATOR", "APPLICATION_NOT_FOUND", "APPLICATION_LIMIT_REACHED", "APPLICATION_TOTAL_LIMIT_REACHED",
      "APPLICATION_NOT_READY", "APPLICATION_INACTIVE", "DOMAIN_NOT_FOUND", "DOMAIN_LIMIT_REACHED", "INVITATION_NOT_FOUND", "PERSON_NOT_FOUND", "ROLE_NOT_FOUND"])
      expect(isOutdated(new ApiError(409, code, ""))).toBe(true);
    // They may have been given with the page as it is.
    for (const code of ["INVALID_REAUTHENTICATION", "DOMAIN_RECORD_NOT_FOUND", "DOMAIN_IN_USE", "ALREADY_INVITED", "ROLE_IN_USE"]) expect(isOutdated(new ApiError(409, code, ""))).toBe(false);
    expect(isOutdated(new TypeError("Failed to fetch"))).toBe(false);
  });
});

describe("the texts people read", () => {
  it("never shows the server's English message nor its code", () => {
    for (const code of ["ORGANIZATION_ROLE_REQUIRED", "INVALID_REAUTHENTICATION", "RATE_LIMIT_EXCEEDED", "SOMETHING_NEW"]) {
      const text = describeError(new ApiError(409, code, "An English message.", ["A detail."], "trace-9"));
      expect(text).not.toContain("English");
      expect(text).not.toContain("detail");
      expect(text).not.toContain(code);
    }
    expect(creationBlockedReason("SOMETHING_NEW")).not.toContain("SOMETHING_NEW");
  });

  it("quotes the reference of a failure it cannot explain", () => {
    expect(describeError(new ApiError(500, "INTERNAL_ERROR", "Boom", [], "trace-9"))).toContain("Referencia: trace-9");
    expect(describeError(new ApiError(409, "CONCURRENCY_CONFLICT", "Boom", [], "trace-9"))).not.toContain("trace-9");
  });

  it("does not promise when a limit ends: some last a moment and others an hour", () => {
    expect(describeError(new ApiError(429, "RATE_LIMIT_EXCEEDED", ""))).toBe("Llegaste al límite de intentos. Vuelve a intentarlo más tarde.");
  });

  it("tells that the panel was updated while it was open", () => {
    expect(describeError(new TypeError("Failed to fetch dynamically imported module: /x.js"))).toBe("El panel se actualizó mientras estaba abierto. Recarga la página para continuar.");
  });

  it("explains a lost connection", () => {
    expect(describeError(new TypeError("Failed to fetch"))).toContain("conexión");
  });

  it("gives a different reason for each thing that prevents creating one", () => {
    const reasons = ["ORGANIZATIONS_DISABLED", "EMAIL_NOT_CONFIRMED", "ORGANIZATION_CREATION_BLOCKED", "ORGANIZATION_LIMIT_REACHED", null].map(creationBlockedReason);
    expect(new Set(reasons).size).toBe(reasons.length);
  });

  it("names the roles", () => {
    expect([roleLabel("Administrator"), roleLabel("Reader")]).toEqual(["Administrador", "Lector"]);
  });
});

it("recognizes an identifier before asking the server for it", () => {
  expect(isIdentifier("5f0f5a3c-6a0e-4a53-9a55-0d8f4f4f4f4f")).toBe(true);
  for (const value of ["acme", "../users", "5f0f5a3c-6a0e-4a53-9a55-0d8f4f4f4f4f/../x", undefined]) expect(isIdentifier(value)).toBe(false);
});
