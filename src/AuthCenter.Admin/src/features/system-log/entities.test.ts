/// <reference types="node" />
import { readdirSync, readFileSync } from "node:fs";
import { entityLabel, entityPath } from "./entities";
import { eventName } from "./events";

const read = (path: string) => readFileSync(`../${path}`, "utf8");

/** The catalog of the server, by area. A unit test of it keeps it in step with what is recorded. */
const catalog = new Map([...read("AuthCenter.Domain/Events/EventTypes.cs").matchAll(/\("([a-z-]+)",\s*\[([^\]]+)\]\)/g)]
  .map(([, area, types]) => [area!, [...types!.matchAll(/"([A-Z_]+)"/g)].map(([, type]) => type!)]));

it("names every event of the companies, of accounts and of entering their applications", () => {
  const events = [...catalog.get("organizations")!, ...catalog.get("account")!, ...catalog.get("users")!.filter((type) => /^APPLICATION_(JOIN|LEFT)/.test(type)), "APPLICATION_SIGNED_OUT"];
  expect(events).toEqual(expect.arrayContaining(["ORGANIZATION_INVITATION_SENT", "ACCOUNT_TAKEN_BACK", "APPLICATION_JOINED", "APPLICATION_LEFT"]));
  expect(events.filter((type) => !eventName(type))).toEqual([]);
  expect(eventName("LOGIN_FAILED")).toBeNull();
});

it("names every entity that the events of the companies are about", () => {
  // Their events are written here, and those of whoever enters their applications too.
  const services = "AuthCenter.Infrastructure/Services";
  const files = [
    ...readdirSync(`../${services}/Organizations`).map((file) => `Organizations/${file}`),
    "ApplicationJoinService.cs", "InvitedAccounts.cs", "OAuthAuthorizationService.cs", "AuthenticationSessionIssuer.cs", "SingleSignOnSessionService.cs"
  ];
  const recorded = files.flatMap((file) => [...read(`${services}/${file}`).matchAll(/(?:\b(?:AddAudit|Audit)\([^;]*?|EntityName = )nameof\((\w+)\)|entityName: "(\w+)"/g)]);
  const entities = new Set(recorded.map(([, entity, literal]) => (entity ?? literal)!));
  expect([...entities]).toEqual(expect.arrayContaining(["OrganizationInvitation", "OrganizationDomain", "UserApplicationAccess", "OAuthConsentGrant", "ApplicationRole", "Session"]));
  expect([...entities].filter((entity) => entityLabel(entity) === entity)).toEqual([]);
});

it("opens what has a page of its own, to whoever may see it", () => {
  const permissions = new Set(["AUTHCENTER_ORGANIZATIONS_READ", "AUTHCENTER_ROLES_READ"]);
  for (const entity of ["OrganizationMember", "OrganizationDomain", "OrganizationInvitation", "UserApplicationAccess"]) expect(entityPath(entity, "1", permissions)).toBeNull();
  expect(entityPath("Organization", "1", permissions)).toBe("/organizations/1");
  expect(entityPath("ApplicationRole", "1", permissions)).toBe("/roles/1");
  expect(entityPath("ApplicationSystem", "1", permissions)).toBeNull();
});
