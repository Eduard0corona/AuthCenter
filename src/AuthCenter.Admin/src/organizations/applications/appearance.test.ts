/// <reference types="node" />
import { readFileSync } from "node:fs";
import type { OrganizationApplication } from "../../api/types";
import { APPEARANCE, addressPlace, appearanceProblems, appearanceRequest, appearanceValues, areReadable, colorProblems, COLOR_RULE, readColor, refusedAppearance } from "./appearance";

const rules = readFileSync("../AuthCenter.Domain/Common/BrandColors.cs", "utf8");
const cases = readFileSync("../../tests/AuthCenter.UnitTests/Validators/BrandColorsTests.cs", "utf8");
const values = { name: "Tienda", primaryColor: "#2563EB", backgroundColor: "#F8FAFC", logoUrl: "", supportUrl: "", privacyUrl: "", termsUrl: "" };
const application = {
  redirectUris: ["https://acme.com/entrar"], postLogoutRedirectUris: [], allowedOrigins: [], backchannelLogoutUri: null, version: 4,
  appearance: { ...values, logoUrl: "https://acme.com/logo.png", supportUrl: null, privacyUrl: null, termsUrl: "https://acme.com/entrar" }
} as unknown as OrganizationApplication;

describe("whether the colours let people read", () => {
  it("answers what the server does, in each of the cases of its tests", () => {
    const pairs = [...cases.matchAll(/InlineData\("(#[0-9A-Fa-f]{6})", "(#[0-9A-Fa-f]{6})", (true|false)\)/g)].map(([, primary, background, readable]) => [primary!, background!, readable === "true"] as const);
    expect(pairs.length).toBeGreaterThanOrEqual(13);
    for (const [primary, background, readable] of pairs) expect([primary, background, areReadable(primary, background)]).toEqual([primary, background, readable]);
  });

  it("starts from the same colours as the server", () => {
    // The arithmetic is tied by the cases; these, so that a change of theirs does not go unnoticed.
    expect(rules).toContain('Text = "#0B1324"');
    expect(rules).toContain('Notes = "#52607A"');
    expect(rules).toContain("PrimaryInLinks = 0.84");
    expect(rules).toContain("MinContrast = 4.5");
  });

  it("says which of the two has to change", () => {
    expect(colorProblems("#2563EB", "#F8FAFC")).toEqual({});
    expect(colorProblems("#FACC15", "#F8FAFC")).toEqual({ primaryColor: "Con este color no se leen bien los botones. Elige uno más oscuro." });
    expect(colorProblems("#1E3A8A", "#7D7D7D")).toEqual({ backgroundColor: "Con este fondo no se lee bien el texto. Elige uno más claro." });
    expect(Object.keys(colorProblems("#FACC15", "#111827"))).toEqual(["primaryColor", "backgroundColor"]);
    // Each would do with another one: only the links cannot be read.
    expect(colorProblems("#767676", "#DADADA").backgroundColor).toContain("los enlaces");
    // Nothing is said of one that is still being written.
    expect(colorProblems("#25", "#F8FAFC")).toEqual({});
  });
});

it("understands a colour however it is pasted", () => {
  expect(["#2563eb", " 2563EB ", "#25e", "#2563eb;"].map(readColor)).toEqual(["#2563EB", "#2563EB", "#2255EE", null]);
  expect(["", "azul", "#25", "rgb(1,2,3)", "#2563EBFF"].map(readColor)).toEqual([null, null, null, null, null]);
});

it("sends what is written as the server stores it", () => {
  expect(appearanceRequest({ ...values, name: " Tienda ", primaryColor: "0b5d3b", logoUrl: " https://peñafiel.example/Logo.png ", termsUrl: " " })).toEqual({
    name: "Tienda", primaryColor: "#0B5D3B", backgroundColor: "#F8FAFC", logoUrl: "https://xn--peafiel-5za.example/Logo.png", supportUrl: null, privacyUrl: null, termsUrl: null
  });
  expect(appearanceValues(application)).toEqual({ ...values, logoUrl: "https://acme.com/logo.png", termsUrl: "https://acme.com/entrar" });
  expect(APPEARANCE.version(application)).toBe(4);
  // Otherwise the form would take it for changed by somebody else.
  expect(APPEARANCE.request(APPEARANCE.read(application))).toEqual(APPEARANCE.stored(application));
});

it("explains each field that would be refused", () => {
  expect(appearanceProblems(values)).toEqual({});
  expect(appearanceProblems({ ...values, termsUrl: "https://acme.com/legal#terminos" })).toEqual({});
  const problems = appearanceProblems({ name: "A", primaryColor: "azul", backgroundColor: "#7D7D7D", logoUrl: "acme.com/logo.png", supportUrl: "http://acme.com", privacyUrl: "https://ana@acme.com", termsUrl: `https://acme.com/${"a".repeat(500)}` });
  expect(problems).toMatchObject({ primaryColor: COLOR_RULE, logoUrl: "Debe empezar por https://.", supportUrl: "Debe empezar por https://.", privacyUrl: "No puede llevar usuario ni contraseña.", termsUrl: "Puede tener 500 caracteres como máximo." });
  expect(problems.name).toContain("2 a 100");
  expect(problems.backgroundColor).toBeUndefined();
  expect(appearanceProblems({ ...values, logoUrl: "https://acme.com/mi logo.png", supportUrl: "https://" })).toEqual({ logoUrl: "Tiene un espacio en medio.", supportUrl: "No está bien escrita." });
});

describe("what the server refuses", () => {
  it("is told in the field that it speaks of, without its text", () => {
    const refused = refusedAppearance("VALIDATION_FAILED", [
      "The name must have 2 to 100 characters, without links or the word AuthCenter.", "The address of the logo must use HTTPS, without user info, and have at most 500 characters.",
      "The address of the terms page must use HTTPS, without user info, and have at most 500 characters."
    ], values, application);
    expect(Object.keys(refused)).toEqual(["name", "logoUrl", "termsUrl"]);
    expect(JSON.stringify(refused)).not.toMatch(/must|HTTPS/);
    expect(refusedAppearance("VALIDATION_FAILED", ["Something new."], values, application)).toEqual({});
  });

  it("names the addresses that are not in a proven domain, but for those that were there", () => {
    const written = { ...values, logoUrl: "https://acme.com/logo.png", supportUrl: "https://ñandú.mx/ayuda" };
    const host = new URL("https://ñandú.mx").host;
    expect(refusedAppearance("ADDRESS_NOT_IN_VERIFIED_DOMAIN", [`'https://${host}/ayuda' must use HTTPS in a verified domain of the organization.`], written, application))
      .toEqual({ supportUrl: "Su dominio no está comprobado." });
  });
});

it("says where an address of the application is written", () => {
  expect(addressPlace(application, "https://acme.com/logo.png")).toEqual({ page: "Apariencia", field: "el logo" });
  expect(addressPlace(application, "https://acme.com/entrar")).toEqual({ page: "Conexión", field: null });
  expect(addressPlace(application, "https://otra.com")).toEqual({ page: "Conexión", field: null });
});
