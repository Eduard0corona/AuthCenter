import { ApiError } from "../../api/client";
import type { OrganizationApplication } from "../../api/types";
import { describePeopleError, roleNameError, roomText } from "./people";

const application = { inTesting: true, people: 3, maxPeopleInTesting: 25 } as OrganizationApplication;

describe("the room of an application in testing", () => {
  it("is not spoken of while everybody fits", () => {
    expect(roomText(application, 21, true)).toBeNull();
    expect(roomText({ ...application, inTesting: false, people: 3000 }, 40, true)).toBeNull();
  });

  it("is told when those who are invited would fill it", () => {
    expect(roomText(application, 22, true)).toBe("En pruebas caben 25 personas: hay 3 dentro y 22 invitaciones pendientes. Quien llegue cuando esté llena no podrá entrar. En producción no hay límite.");
    expect(roomText({ ...application, people: 24 }, 1, true)).toContain("hay 24 dentro y 1 invitación pendiente.");
  });

  it("is told when there is none left, invited or not", () => {
    for (const pending of [0, 4])
      expect(roomText({ ...application, people: 25 }, pending, true)).toBe("Ya entraron 25 de 25 personas: nadie más puede entrar mientras esté en pruebas. Quien invites tendrá que esperar a que haya sitio. En producción no hay límite.");
    expect(roomText({ ...application, people: 25 }, 0, false)).toBe("Ya entraron 25 de 25 personas: nadie más puede entrar mientras esté en pruebas. En producción no hay límite.");
  });
});

describe("the name of a role", () => {
  const RULE = "Usa de 1 a 50 letras, números, espacios, guiones o guiones bajos, sin dos espacios seguidos.";

  it("is what the server admits", () => {
    for (const name of ["Cajero", " Jefa de caja ", "nivel_2-B", "Dirección", "مدير", "a".repeat(50), "o\u0301"]) expect(roleNameError(name), name).toBeNull();
    for (const name of ["", "  ", "Caja/2", "ventas@acme", "Jefa  de caja", "a".repeat(51), "Caja\u200b", "\u0301"]) expect(roleNameError(name), name).toBe(RULE);
  });
});

describe("the refusals about people and roles", () => {
  it("are told in everyday words", () => {
    const codes = ["PERSON_NOT_FOUND", "ROLE_NOT_FOUND", "ROLE_EXISTS", "ROLE_IN_USE", "ROLE_LIMIT_REACHED", "ALREADY_IN_APPLICATION", "APPLICATION_NOT_FOUND"];
    const texts = codes.map((code) => describePeopleError(new ApiError(409, code, "An English message.", [], "trace-9")));
    expect(new Set(texts).size).toBe(codes.length);
    for (const text of texts) expect(text).not.toMatch(/English|trace-9|No pudimos completar/);
  });

  it("help with a role in use whatever uses it", () => {
    const text = describePeopleError(new ApiError(409, "ROLE_IN_USE", ""));
    for (const cause of ["alguien lo tiene", "el habitual", "invitación pendiente"]) expect(text).toContain(cause);
  });
});
