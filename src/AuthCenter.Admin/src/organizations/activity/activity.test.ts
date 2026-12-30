/// <reference types="node" />
import { readFileSync } from "node:fs";
import { ApiError } from "../../api/client";
import type { ActivityEvent, ActivityPerson } from "../../api/types";
import { activityText, byDay, describeActivityError, KINDS } from "./activity";

const table = readFileSync("../AuthCenter.Infrastructure/Services/Organizations/OrganizationActivity.cs", "utf8");
const named = (name: string, email: string | null = null): ActivityPerson => ({ kind: "Person", name, email });
const ana = named("Ana Ruiz", "ana@acme.com");
const luis = named("Luis Pérez", "luis@cliente.com");
const gone: ActivityPerson = { kind: "Gone", name: null, email: null };
const authCenter: ActivityPerson = { kind: "AuthCenter", name: null, email: null };
const event = (kind: string, changes: Partial<ActivityEvent> = {}): ActivityEvent => ({ id: "1", at: "2026-12-29T18:00:00Z", kind, succeeded: true, applicationName: "Tienda web", actor: ana, person: null, detail: null, ...changes });
const said = (kind: string, changes: Partial<ActivityEvent> = {}) => activityText(event(kind, changes));

it("has a sentence for every kind of the server's table, and no other", () => {
  const kinds = [...table.matchAll(/\] = new\("(\w+)"/g)].map(([, kind]) => kind!);
  expect(kinds.length).toBeGreaterThan(25);
  // Those that an event has only in some cases, apart from the table.
  const special = [...table.matchAll(/internal const string \w+ = "(\w+)"/g)].map(([, kind]) => kind!);
  expect(special).toContain("InvitationAccepted");
  expect([...KINDS].sort()).toEqual([...new Set([...kinds, ...special])].sort());
  for (const kind of KINDS)
    for (const who of [{ actor: null, person: luis }, { person: luis }, { actor: gone, person: gone }, { actor: null, person: gone }, { actor: authCenter, person: luis }, { actor: null, person: null, applicationName: null }])
      // Those that are of a role or a domain always name it.
      for (const detail of [...(/^(Domain|Role|MemberRole)/.test(kind) ? [] : [null]), "Ventas"]) {
        const text = said(kind, { ...who, detail })!;
        expect(text, kind).toMatch(/^[A-ZÁ].*\.$/);
        expect(text, kind).not.toMatch(/null|undefined|object| {2}/);
      }
});

it("leaves out what this panel does not know", () => {
  expect(said("SomethingNew")).toBeNull();
  expect(said("toString")).toBeNull();
});

it("tells what the team did", () => {
  expect(said("OrganizationCreated", { applicationName: null })).toBe("Ana Ruiz creó la empresa.");
  expect(said("OrganizationSuspended", { applicationName: null, actor: authCenter })).toBe("AuthCenter suspendió la empresa.");
  expect(said("MemberJoined", { applicationName: null, actor: null, person: luis, detail: "Reader" })).toBe("Luis Pérez entró en el equipo, con el papel de Lector.");
  expect(said("MemberRoleChanged", { applicationName: null, person: luis, detail: "Administrator" })).toBe("Ana Ruiz cambió el papel de Luis Pérez a Administrador.");
  expect(said("MemberRoleChanged", { applicationName: null, actor: null, person: ana, detail: "Reader" })).toBe("Ana Ruiz cambió su propio papel a Lector.");
  expect(said("MemberRemoved", { applicationName: null, person: luis })).toBe("Ana Ruiz quitó a Luis Pérez del equipo.");
  expect(said("MemberRemoved", { applicationName: null, actor: null, person: gone })).toBe("Persona que ya no está salió del equipo.");
  expect(said("MemberRemoved", { applicationName: null, actor: authCenter, person: gone })).toBe("AuthCenter borró la cuenta de una persona del equipo.");
  expect(said("DomainLost", { applicationName: null, actor: authCenter, detail: "acme.com" })).toBe("El dominio acme.com dejó de estar comprobado.");
  expect(said("ApplicationPromoted")).toBe("Ana Ruiz pasó Tienda web a producción.");
  expect(said("InvitationSent", { detail: "Ventas" })).toBe("Ana Ruiz invitó a alguien a Tienda web, con el rol Ventas.");
  expect(said("InvitationSent", { applicationName: null, detail: "Reader" })).toBe("Ana Ruiz invitó a alguien al equipo, con el papel de Lector.");
  expect(said("PersonRolesChanged", { person: luis, detail: "Compras, Ventas" })).toBe("Ana Ruiz cambió los roles de Luis Pérez en Tienda web. Ahora tiene: Compras, Ventas.");
  expect(said("PersonRolesChanged", { person: luis })).toBe("Ana Ruiz quitó a Luis Pérez sus roles en Tienda web.");
});

it("tells what people did, also of whoever is not there any more", () => {
  expect(said("PersonEntered", { actor: null, person: luis })).toBe("Luis Pérez entró en Tienda web.");
  expect(said("PersonEntered", { actor: null, person: gone })).toBe("Persona que ya no está entró en Tienda web.");
  // Whoever left and has a name is somebody who came back.
  expect(said("PersonLeft", { actor: null, person: luis })).toBe("Luis Pérez dejó Tienda web.");
  expect(said("PersonRemoved", { person: gone })).toBe("Ana Ruiz quitó a una persona que ya no está de Tienda web.");
  // An application may be called anything, a role too.
  expect(said("RoleCreated", { detail: "Reader" })).toBe("Ana Ruiz creó el rol Reader en Tienda web.");
  expect(said("InvitationAccepted", { applicationName: null, actor: null, person: luis, detail: "Administrator" })).toBe("Luis Pérez aceptó una invitación al equipo, con el papel de Administrador.");
});

it("blames nobody for a sign-in that failed", () => {
  const text = said("SignInFailed", { actor: null, person: luis, succeeded: false })!;
  expect(text).toBe("No se completó un inicio de sesión en Tienda web con la cuenta de Luis Pérez.");
  expect(said("SignInFailed", { actor: null, person: gone })).toBe("No se completó un inicio de sesión en Tienda web con la cuenta de una persona que ya no está.");
});

it("keeps the order of a sentence with a name written from right to left", () => {
  expect(said("PersonEntered", { actor: null, person: named("דנה") })).toBe("\u2068דנה\u2069 entró en Tienda web.");
});

it("groups by the day of whoever reads", () => {
  const now = new Date(2026, 11, 29, 12);
  const at = (...parts: [number, number, number, number, number?]) => event("PersonEntered", { id: parts.join("-"), at: new Date(...parts).toISOString() });
  const days = byDay([at(2026, 11, 29, 0, 5), event("SomethingNew"), at(2026, 11, 28, 23, 55), at(2026, 11, 28, 1), at(2025, 11, 28, 1)], now);
  expect(days.map(({ title, events }) => [title, events.length])).toEqual([["Hoy, 29 de diciembre de 2026", 1], ["Ayer, 28 de diciembre de 2026", 2], ["28 de diciembre de 2025", 1]]);
  expect(byDay([event("SomethingNew")], now)).toEqual([]);
});

it("says how long the limit lasts", () => {
  expect(describeActivityError(new ApiError(429, "RATE_LIMIT_EXCEEDED", ""))).toContain("un minuto");
  expect(describeActivityError(new TypeError("Failed to fetch"))).toContain("conexión");
});
