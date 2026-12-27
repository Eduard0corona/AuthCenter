import { describe, expect, it } from "vitest";
import { applicationOwner, isAssignable, isInternal } from "./catalog";
import type { ApplicationSummary } from "./types";

const application: ApplicationSummary = { id: "a", code: "A", name: "A", description: null, isActive: true, createdAt: "", updatedAt: null, branding: null };
const external = { ...application, organizationId: "o", organizationName: "Acme" };

describe("the applications of an organization", () => {
  it("knows who owns an application", () => {
    expect(applicationOwner(external)).toEqual({ id: "o", name: "Acme" });
    expect(applicationOwner({ organizationId: "o", organizationName: null })).toEqual({ id: "o", name: "una empresa" });
    for (const internal of [application, { ...application, organizationId: null, organizationName: null }, null, undefined]) expect(applicationOwner(internal)).toBeNull();
  });

  it("offers only internal applications, and active ones to hang something from", () => {
    expect([isInternal(application), isInternal(external)]).toEqual([true, false]);
    expect([isAssignable(application), isAssignable({ ...application, isActive: false }), isAssignable(external)]).toEqual([true, false, false]);
  });
});
