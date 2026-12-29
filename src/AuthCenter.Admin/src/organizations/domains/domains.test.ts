import { ApiError } from "../../api/client";
import type { ApplicationAddressProblem, OrganizationDomain } from "../../api/types";
import { describeDomainError, domainPreview, missedText, providerNames, provenText, readDomain, rightRecordName, unproven } from "./domains";

function domain(name: string, changes: Partial<OrganizationDomain> = {}): OrganizationDomain {
  return {
    id: name, name, recordName: `_authcenter.${name}`, recordValue: "authcenter-domain-verification=example", state: "Pending",
    verifiedAt: null, lostAt: null, failedChecks: 0, nextCheckAt: null, losesOn: null, ...changes
  };
}

describe("the domain of what is written", () => {
  const nameOf = (typed: string) => { const read = readDomain(typed); return "name" in read ? read.name : null; };

  it("is taken out of a pasted address", () => {
    const pasted: [string, string][] = [
      ["acme.com", "acme.com"], [" Acme.COM. ", "acme.com"], ["https://www.Acme.com/", "acme.com"], ["http://tienda.acme.com:8443/a/b?c=d#e", "tienda.acme.com"],
      ["acme.com/contacto", "acme.com"], ["acme.com:443", "acme.com"], ["ana@acme.com", "acme.com"], ["3com.com", "3com.com"], ["www.tienda.acme.com.mx", "tienda.acme.com.mx"]
    ];
    for (const [typed, name] of pasted) expect(nameOf(typed), typed).toBe(name);
  });

  it("is written as browsers send it", () => {
    expect(nameOf("https://ñandú.mx/tienda")).toBe(new URL("https://ñandú.mx").hostname);
    expect(nameOf("ÑANDÚ.mx.")).toMatch(/^xn--[a-z0-9-]+\.mx$/);
  });

  it("keeps the www that is the domain itself", () => {
    for (const name of ["www.com", "www.co.uk", "www.com.mx"]) expect(nameOf(name)).toBe(name);
    expect(nameOf("wwwacme.com")).toBe("wwwacme.com");
  });

  it("is not there in what nobody can prove", () => {
    for (const typed of ["acme", "localhost", "http://localhost:5173", "192.0.2.1", "https://192.0.2.1/x", "[::1]", "*.acme.com", "_x.acme.com", "acme com", "a..b", "-acme.com", "acme-.com", ".", "https://"])
      expect(readDomain(typed), typed).toEqual({ problem: "Esto no es un dominio de internet. Escríbelo como acme.com." });
    expect(readDomain("  ")).toEqual({ problem: "Escribe un dominio, como acme.com." });
  });

  it("has 240 characters at most", () => {
    const name = (length: number) => { const labels = Array.from({ length: 4 }, () => "a".repeat(58)).join("."); return `${labels}.${"b".repeat(length - labels.length - 1)}`; };
    expect(nameOf(name(240))).toHaveLength(240);
    expect(readDomain(name(241))).toEqual({ problem: "Es demasiado largo: caben 240 caracteres." });
  });

  it("is shown before it is sent, only when it is not what was written", () => {
    for (const typed of ["", "acme", "acme.com", " Acme.com "]) expect(domainPreview(typed), typed).toBeNull();
    expect(domainPreview("https://acme.com/tienda")).toBe("Se añadirá acme.com.");
    expect(domainPreview("https://www.acme.com/")).toBe("Se añadirá acme.com, que incluye www.acme.com.");
    expect(domainPreview("ñandú.mx")).toBe(`Se añadirá ${new URL("https://ñandú.mx").hostname}: así se escribe en internet un nombre con eñes, acentos u otras letras.`);
  });
});

describe("the name of the record", () => {
  const names = (name: string) => providerNames(domain(name)).map(({ managed, short }) => `${managed}: ${short}`);

  it("goes without the domain that the provider adds, whichever may be managed there", () => {
    expect(names("acme.com")).toEqual(["acme.com: _authcenter"]);
    expect(names("tienda.acme.com")).toEqual(["acme.com: _authcenter.tienda", "tienda.acme.com: _authcenter"]);
    expect(names("a.b.acme.com")).toEqual(["acme.com: _authcenter.a.b", "b.acme.com: _authcenter.a", "a.b.acme.com: _authcenter"]);
  });

  it("does not offer what no company manages", () => {
    for (const name of ["acme.com.mx", "acme.art.br", "acme.me.uk", "acme.ltd.uk", "acme.web.ve", "acme.com.es", "acme.co.cr", "acme.com.ar", "acme.gub.uy", "acme.com.do"]) expect(names(name)).toEqual([`${name}: _authcenter`]);
    expect(names("tienda.acme.com.mx")).toEqual(["acme.com.mx: _authcenter.tienda", "tienda.acme.com.mx: _authcenter"]);
    // An ending of another country is a domain like any other.
    expect(names("tienda.web.mx")).toEqual(["web.mx: _authcenter.tienda", "tienda.web.mx: _authcenter"]);
  });

  it("is right for whoever manages it, also with an ending that is not known", () => {
    expect(names("acme.k12.tr")).toEqual(["k12.tr: _authcenter.acme", "acme.k12.tr: _authcenter"]);
    for (const name of ["acme.k12.tr", "a.b.c.acme.com.mx"])
      for (const { managed, short } of providerNames(domain(name))) expect(`${short}.${managed}`).toBe(`_authcenter.${name}`);
  });
});

describe("what is said of a domain that was found", () => {
  it("depends on what it was", () => {
    expect(provenText("acme.com", "Pending")).toBe("acme.com quedó comprobado. Ya puedes pasar a producción las aplicaciones que lo usan.");
    expect(provenText("acme.com", "Lost")).toBe("acme.com vuelve a estar comprobado. Tus aplicaciones no dejaron de funcionar, y ya puedes añadirles direcciones de este dominio.");
    expect(provenText("acme.com", "Verified")).toBe("Encontramos el registro: acme.com sigue comprobado.");
  });
});

describe("the name that has to be typed at the provider", () => {
  it("is the one that the server gives, and only of a repeated one", () => {
    expect(rightRecordName(new ApiError(409, "DOMAIN_RECORD_NAME_REPEATED", "", ["_authcenter.tienda"]))).toBe("_authcenter.tienda");
    expect(rightRecordName(new ApiError(409, "DOMAIN_RECORD_NAME_REPEATED", ""))).toBeNull();
    expect(rightRecordName(new ApiError(409, "DOMAIN_RECORD_NOT_FOUND", "", ["x"]))).toBeNull();
    expect(rightRecordName(new TypeError("Failed to fetch"))).toBeNull();
  });
});

describe("what is said of a domain that may be lost", () => {
  const now = new Date("2026-12-28T12:00:00Z");

  it("is until when its record can be seen", () => {
    expect(missedText("2027-01-04T12:00:00Z", now)).toBe("En la última revisión no pudimos ver el registro. Revisa que siga puesto y que el DNS del dominio conteste antes del 4 de enero de 2027, o dejará de estar comprobado.");
  });

  it("is that the next review may lose it, when there is no day left", () => {
    // Also of an organization that came back from a long suspension: its last review, long ago, may have found it.
    for (const losesOn of ["2026-12-28T12:30:00Z", "2026-12-20T12:00:00Z"])
      expect(missedText(losesOn, now)).toBe("La próxima revisión puede ser hoy mismo. Revisa que el registro siga puesto y que el DNS del dominio conteste, o dejará de estar comprobado.");
  });
});

describe("what an application in production has out of the proven domains", () => {
  const problems = (...addresses: string[]): ApplicationAddressProblem[] => addresses.map((address) => ({ address, reason: "DomainNotVerified" }));

  it("is the lost domains that cover its addresses, once each", () => {
    const domains = [domain("acme.com", { state: "Lost" }), domain("tienda.acme.com", { state: "Lost" }), domain("otra.mx", { state: "Lost" }), domain("me.com", { state: "Lost" })];
    expect(unproven(problems("https://tienda.acme.com/a", "https://tienda.acme.com/b", "https://www.acme.com", "https://Acme.com:8443/x"), domains)).toEqual({ lost: ["tienda.acme.com", "acme.com"], uncovered: [] });
  });

  it("is a lost one, though one that was not proven is closer", () => {
    expect(unproven(problems("https://tienda.acme.com/a"), [domain("acme.com", { state: "Lost" }), domain("tienda.acme.com")])).toEqual({ lost: ["acme.com"], uncovered: [] });
  });

  it("is the addresses themselves when no lost domain covers them", () => {
    const addresses = ["http://localhost:5000/entrar", "https://falsoacme.com/a", "https://nueva.mx/a"];
    expect(unproven(problems(...addresses, "https://acme.com/a"), [domain("acme.com", { state: "Lost" }), domain("nueva.mx")])).toEqual({ lost: ["acme.com"], uncovered: addresses });
    expect(unproven(problems(...addresses), [])).toEqual({ lost: [], uncovered: addresses });
  });
});

it("explains the refusals of a domain in its own words", () => {
  for (const code of ["DOMAIN_NOT_FOUND", "DOMAIN_ALREADY_ADDED", "DOMAIN_LIMIT_REACHED", "DOMAIN_IN_USE", "DOMAIN_RECORD_NOT_FOUND", "DOMAIN_RECORD_NAME_REPEATED", "DOMAIN_LOOKUP_FAILED", "DOMAIN_UNAVAILABLE", "VALIDATION_FAILED", "CONCURRENCY_CONFLICT"]) {
    const text = describeDomainError(new ApiError(409, code, "An English message about Tienda.", [], "trace-9"));
    expect(text).toMatch(/domini|registro/);
    expect(text).not.toMatch(/English|Tienda|trace-9|No pudimos completar/);
  }
  expect(describeDomainError(new ApiError(409, "DOMAIN_IN_USE", ""))).toContain("también cuentan las desactivadas");
  expect(describeDomainError(new TypeError("Failed to fetch"))).toContain("conexión");
});
