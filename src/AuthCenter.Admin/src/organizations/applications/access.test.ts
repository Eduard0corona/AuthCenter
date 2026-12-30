import type { ApplicationAccess, OrganizationApplication } from "../../api/types";
import { accessConsequences, accessRequest, accessValues, domainsProblem, domainText, entryText, readableDomain, waysIn } from "./access";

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
    expect(said({}, { entry: "Open" })).toEqual(["Podrá entrar cualquiera: quien no tenga cuenta de AuthCenter la creará al entrar."]);
    expect(said({ allowPassword: false, allowEmailLink: true }, { entry: "Open" })).toContain("Quien no tenga cuenta en AuthCenter sólo podrá entrar si le invitas.");
    expect(said({ entry: "Open" }, { entry: "InviteOnly" }).join()).toContain("Quien ya está dentro sigue");
  });

  it("never says that anybody enters when only some addresses may", () => {
    // They were there already: opening it does not take them away.
    expect(said({ emailDomains: ["acme.com", "acme.mx"] }, { entry: "Open" })).toEqual(["Podrá entrar cualquiera con un correo de acme.com o acme.mx: quien no tenga cuenta de AuthCenter la creará al entrar."]);
    expect(said({ emailDomains: ["acme.com"], allowPassword: false, allowEmailLink: true }, { entry: "Open" })[0]).toBe("Podrá entrar cualquiera con un correo de acme.com que ya tenga una cuenta de AuthCenter.");
    expect(said({}, { entry: "Open", emailDomains: ["acme.com"] })).toEqual([
      "Podrá entrar cualquiera con un correo de acme.com: quien no tenga cuenta de AuthCenter la creará al entrar.",
      "Para invitar también hará falta un correo de esos. Las invitaciones pendientes a otros correos dejan de servir."
    ]);
    expect(said({ entry: "Open", emailDomains: ["acme.com"], allowPassword: false, allowEmailLink: true }, { allowPassword: true }).join()).toContain("con un correo de los que se admiten");
  });

  it("speaks of inviting alone where nobody enters otherwise", () => {
    expect(said({ emailDomains: ["acme.com"] }, { emailDomains: [] })).toEqual(["Podrás invitar a gente con cualquier correo."]);
    expect(said({}, { emailDomains: ["acme.com"] })).toEqual(["Sólo podrás invitar a gente con un correo de acme.com. Las invitaciones pendientes a otros correos dejan de servir. Quien ya está dentro sigue."]);
    expect(said({ entry: "Open", emailDomains: ["acme.com"] }, { emailDomains: [] })).toEqual(["Podrás invitar, y podrá entrar gente nueva, con cualquier correo."]);
  });

  it("compares the domains whatever their order, and ends invitations only when one is taken away", () => {
    expect(said({ emailDomains: ["acme.com", "acme.mx"] }, { emailDomains: ["acme.mx", "acme.com"] })).toEqual([]);
    expect(said({ emailDomains: ["acme.com"] }, { emailDomains: ["acme.com", "acme.mx"] }).join()).not.toContain("invitaciones pendientes");
    expect(said({ emailDomains: ["acme.com", "acme.mx"] }, { emailDomains: ["acme.mx"] }).join()).toContain("Las invitaciones pendientes a otros correos dejan de servir.");
  });

  it("says that without passwords nobody makes an account by themselves, only where they could", () => {
    const sentence = "Quien no tenga cuenta en AuthCenter sólo podrá entrar si le invitas.";
    expect(said({ entry: "Open", allowEmailLink: true }, { allowPassword: false })).toContain(sentence);
    expect(said({ allowEmailLink: true }, { allowPassword: false })).not.toContain(sentence);
    expect(said({ entry: "Open", allowPassword: false, allowEmailLink: true }, { requireMfa: true })).not.toContain(sentence);
  });

  it("says what is left for whoever has no password when the link goes", () => {
    expect(said({ allowEmailLink: true }, { allowEmailLink: false }).join()).toBe("Quien no tenga contraseña tendrá que crearla con «¿Olvidaste tu contraseña?», en la página de entrada, si su cuenta lo permite, o usar su passkey.");
  });

  it("speaks of the second factor, the domains and the role", () => {
    expect(said({}, { requireMfa: true }).join()).toContain("la próxima vez que entre");
    expect(said({}, { requireMfa: true }).join()).toContain("Quien entre con una passkey ya lo cumple.");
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

it("shows also the stored form of a domain that mixes alphabets", () => {
  const lookalike = new URL("https://асме.com").hostname;
  expect(domainText(lookalike)).toBe(`асме.com (${lookalike})`);
  expect(["acme.com", "xn--peafiel-5za.example"].map(domainText)).toEqual(["acme.com", "peñafiel.example"]);
});

it("says who enters in a few words", () => {
  expect(entryText(access)).toBe("Sólo con invitación");
  expect(entryText({ ...access, emailDomains: ["acme.com"] })).toBe("Sólo con invitación, y con un correo de acme.com");
  expect(entryText({ ...access, entry: "Open" })).toBe("Cualquiera con cuenta");
  expect(entryText({ ...access, entry: "Open", emailDomains: ["acme.com", "acme.mx"] })).toBe("Cualquiera con un correo de acme.com o acme.mx");
  // Nobody makes an account by themselves without passwords.
  expect(entryText({ ...access, entry: "Open", allowPassword: false })).toBe("Cualquiera que ya tenga cuenta");
  expect(entryText({ ...access, entry: "Open", allowPassword: false, emailDomains: ["acme.com"] })).toBe("Cualquiera con un correo de acme.com que ya tenga cuenta");
  expect(entryText({ ...access, allowPassword: false, emailDomains: ["acme.com"] })).toBe("Sólo con invitación, y con un correo de acme.com");
});
