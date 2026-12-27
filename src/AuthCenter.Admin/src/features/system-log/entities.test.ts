import { entityLabel, entityPath } from "./entities";

it("names the members of an organization, which have no page of their own", () => {
  const permissions = new Set(["AUTHCENTER_ORGANIZATIONS_READ"]);
  expect(entityLabel("OrganizationMember")).toBe("Miembro de una empresa");
  expect(entityPath("OrganizationMember", "1", permissions)).toBeNull();
  expect(entityPath("Organization", "1", permissions)).toBe("/organizations/1");
});
