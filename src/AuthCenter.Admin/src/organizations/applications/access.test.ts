import type { ApplicationAccess, OrganizationApplication } from "../../api/types";
import { accessConsequences, accessRequest, accessValues, domainsProblem, readableDomain, waysIn } from "./access";

const access: ApplicationAccess = { entry: "InviteOnly", allowPassword: true, allowEmailLink: false, requireMfa: false, emailDomains: [], defaultRoleId: null };
const roles = [{ id: "r1", name: "Cajero" }];
const said = (before: Partial<ApplicationAccess>, after: Partial<ApplicationAccess>) => accessConsequences({ ...access, ...before }, { ...access, ...before, ...after }, roles);

describe("the domains, as they are written", () => {
  const values = (domains: string) => ({ ...accessValues({ access } as OrganizationApplication), domains });

  it("takes them however they are pasted", () => {
    expect(accessRequest(values("@Acme.com, https://acme.mx/\n\npeñafiel.example acme.com.")).emailDomains).toEqual(["acme.com", "acme.mx", "xn--peafiel-5za.example"]);
    expect(domainsProblem("@Acme.com, acme.mx")).toBeNull();
    expect(domainsProblem(" \n")).toBeNull();
    expect(accessRequest(values(" ")).emailDomains).toEqual([]);
  });

  it("shows them as people write them", () => {
    expect(accessValues({ access: { ...access, emailDomains: ["acme.com", "xn--peafiel-5za.example"] } } as OrganizationApplication).domains).toBe("acme.com\npeñafiel.example");
    for (const name of ["ñandú.mx", "españa.com.ar", "παράδειγμα.example", "例え.jp", "a-ñ-b.example"]) expect(readableDomain(new URL(`https://${name}`).hostname)).toBe(name);
    // What says nothing stays as it is.
    for (const name of ["acme.com", "xn--.example", "xn--a.example", "xn--0.example"]) expect(readableDomain(name)).toBe(name);
  });

  it("says what is wrong with each one", () => {
    expect(domainsProblem("https://www.acme.mx/")).toBe("«https://www.acme.mx/» es una página, no lo que va en los correos: escribe acme.mx.");
    // One that is already there is sent as it is, or it would look changed.
    expect(accessRequest(values("www.acme.mx")).emailDomains).toEqual(["www.acme.mx"]);
    expect(domainsProblem("ana@acme.com")).toBe("«ana@acme.com» es un correo: escribe sólo lo que va detrás de la @, acme.com.");
    expect(domainsProblem("acme.com localhost\nacme")).toBe("«localhost» no es un dominio. Escríbelo como acme.com.\n«acme» no es un dominio. Escríbelo como acme.com.");
    expect(domainsProblem(Array.from({ length: 21 }, (_, index) => `a${index}.com`).join("\n"))).toBe("Caben 20 como máximo y hay 21.");
    expect(domainsProblem(Array.from({ length: 20 }, (_, index) => `a${index}.${"a".repeat(50)}.com`).join("\n"))).toBe("Son demasiado largos entre todos. Quita alguno.");
  });
});

describe("what a change does to people", () => {
  it("says nothing without a change", () => expect(said({}, {})).toEqual([]));

  it("says who enters from now on", () => {
    expect(said({}, { entry: "Open" }).join()).toContain("se cree la cuenta");
    expect(said({ allowPassword: false, allowEmailLink: true }, { entry: "Open" })).toContain("Quien no tenga cuenta en AuthCenter sólo podrá entrar si le invitas.");
    expect(said({ entry: "Open" }, { entry: "InviteOnly" }).join()).toContain("Quien ya está dentro sigue");
  });

  it("says that without passwords nobody makes an account by themselves, only where they could", () => {
    const sentence = "Quien no tenga cuenta en AuthCenter sólo podrá entrar si le invitas.";
    expect(said({ entry: "Open", allowEmailLink: true }, { allowPassword: false })).toContain(sentence);
    expect(said({ allowEmailLink: true }, { allowPassword: false })).not.toContain(sentence);
    expect(said({ entry: "Open", allowPassword: false, allowEmailLink: true }, { requireMfa: true })).not.toContain(sentence);
  });

  it("says what is left for whoever has no password when the link goes", () => {
    expect(said({ allowEmailLink: true }, { allowEmailLink: false }).join()).toContain("«¿Olvidaste tu contraseña?»");
  });

  it("speaks of the second factor, the domains and the role", () => {
    expect(said({}, { requireMfa: true }).join()).toContain("la próxima vez que entre");
    expect(said({ requireMfa: true }, { requireMfa: false }).join()).toContain("lo tenga puesto en su cuenta");
    expect(said({}, { emailDomains: ["acme.com", "xn--peafiel-5za.example"] }).join()).toContain("acme.com o peñafiel.example");
    expect(said({ emailDomains: ["acme.com"] }, { emailDomains: [] }).join()).toContain("cualquier correo");
    expect(said({}, { defaultRoleId: "r1" }).join()).toContain("el rol Cajero");
    expect(said({ defaultRoleId: "r1" }, { defaultRoleId: null }).join()).toContain("sin ningún rol");
  });
});

it("tells the ways in to whoever cannot change them", () => {
  expect(waysIn(access)).toBe("Contraseña");
  expect(waysIn({ ...access, allowEmailLink: true })).toBe("Contraseña o enlace por correo");
  expect(waysIn({ ...access, allowPassword: false, allowEmailLink: true })).toBe("Enlace por correo");
});
