/// <reference types="node" />
import { readdirSync, readFileSync } from "node:fs";
import { entityLabel, entityPath } from "./entities";
import { eventName } from "./events";

const read = (path: string) => readFileSync(`../${path}`, "utf8");

/** The catalog of the server, by area. A unit test of it keeps it in step with what is recorded. */
const catalog = new Map([...read("AuthCenter.Domain/Events/EventTypes.cs").matchAll(/\("([a-z-]+)",\s*\[([^\]]+)\]\)/g)]
  .map(([, area, types]) => [area!, [...types!.matchAll(/"([A-Z_]+)"/g)].map(([, type]) => type!)]));

/** Those of the companies, of accounts and of entering applications. */
const events = [...catalog.get("organizations")!, ...catalog.get("account")!, ...catalog.get("users")!.filter((type) => /^APPLICATION_(JOIN|LEFT)/.test(type)), "APPLICATION_SIGNED_OUT"];

it("names every event of the companies, of accounts and of entering their applications", () => {
  expect(events).toEqual(expect.arrayContaining(["ORGANIZATION_INVITATION_SENT", "ACCOUNT_TAKEN_BACK", "APPLICATION_JOINED", "APPLICATION_LEFT"]));
  expect(events.filter((type) => !eventName(type))).toEqual([]);
  expect(eventName("LOGIN_FAILED")).toBeNull();
});

it("names every entity that the events of the companies are about", () => {
  // All that records what the companies do, since some of it names its entity apart from its events; of the rest, what records one of these events.
  const recorded = readdirSync("../AuthCenter.Infrastructure", { recursive: true, encoding: "utf8" }).map((file) => file.replaceAll("\\", "/"))
    .filter((file) => file.endsWith(".cs") && !/^(obj|bin)\/|\/Migrations\//.test(file))
    .flatMap((file) => read(`AuthCenter.Infrastructure/${file}`).split(";").filter((text) => file.startsWith("Services/Organizations/") || events.some((type) => text.includes(`"${type}"`))));
  // The first name after the call, however it is passed: nameof(X) or "X", with the name of its parameter or without it.
  const entities = new Set(recorded.flatMap((text) => /\b(?:(?:AddAudit|Audit|LogAsync)\(|EntityName = ).*?(?:nameof\((\w+)\)|"([A-Z][a-z]\w+)")/s.exec(text)?.slice(1).find(Boolean) ?? []));
  expect([...entities]).toEqual(expect.arrayContaining(["ApplicationUser", "OrganizationInvitation", "OrganizationDomain", "UserApplicationAccess", "OAuthConsentGrant", "ApplicationRole", "Session"]));
  expect([...entities].filter((entity) => entityLabel(entity) === entity)).toEqual([]);
});

it("opens what has a page of its own, to whoever may see it", () => {
  const permissions = new Set(["AUTHCENTER_ORGANIZATIONS_READ", "AUTHCENTER_ROLES_READ"]);
  for (const entity of ["OrganizationMember", "OrganizationDomain", "OrganizationInvitation", "UserApplicationAccess"]) expect(entityPath(entity, "1", permissions)).toBeNull();
  expect(entityPath("Organization", "1", permissions)).toBe("/organizations/1");
  expect(entityPath("ApplicationRole", "1", permissions)).toBe("/roles/1");
  expect(entityPath("ApplicationSystem", "1", permissions)).toBeNull();
});
