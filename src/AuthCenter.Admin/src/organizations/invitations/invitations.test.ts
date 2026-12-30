import { ApiError } from "../../api/client";
import type { OrganizationInvitation } from "../../api/types";
import { alreadyText, describeInvitationError, inOrder, invitationDates, pendingOf, readAddress, sentText } from "./invitations";

function invitation(email: string, changes: Partial<OrganizationInvitation> = {}): OrganizationInvitation {
  return { id: email, email, state: "Pending", role: null, sentAt: "2026-12-29T18:00:00Z", expiresAt: "2027-01-05T18:00:00Z", acceptedAt: null, ...changes };
}

describe("the address that is written", () => {
  const problemOf = (typed: string) => { const read = readAddress(typed); return "problem" in read ? read.problem : null; };

  it("is sent as it is, without the spaces around it", () => {
    for (const typed of ["ana@acme.com", " Ana.Ruiz+caja@tienda.acme.com.mx ", "a_b-c@xn--and-6ma2c.mx", `${"a".repeat(247)}@acme.com`])
      expect(readAddress(typed), typed).toEqual({ address: typed.trim() });
  });

  it("is only one", () => {
    for (const typed of ["ana@acme.com, eva@acme.com", "ana@acme.com;eva@acme.com", "ana@acme.com eva@acme.com", "Ana Ruiz <ana@acme.com>"])
      expect(problemOf(typed), typed).toBe("Escribe un solo correo y nada más, como ana@acme.com. Si son varias personas, invítalas de una en una.");
  });

  it("has only what AuthCenter admits, and it says which characters are those", () => {
    for (const typed of ["josé@acme.com", "o'brien@acme.com", "ana@ñandú.mx", "ñ@acme.com", "ana%caja@acme.com"])
      expect(problemOf(typed), typed).toBe("AuthCenter sólo admite correos con letras sin acentos ni eñes, números y los signos . - _ +. Invita a esta persona a otro correo suyo.");
  });

  it("looks like one", () => {
    for (const typed of ["ana", "ana@", "@acme.com", "ana@acme", "ana@@acme.com", "ana@acme..com", "ana@-acme.com", "ana@acme.com.", "."])
      expect(problemOf(typed), typed).toBe("Esto no es un correo. Escríbelo como ana@acme.com.");
    expect(problemOf("  ")).toBe("Escribe un correo, como ana@acme.com.");
  });

  it("has 256 characters at most", () => {
    expect(problemOf(`${"a".repeat(248)}@acme.com`)).toBe("Es demasiado largo: caben 256 caracteres.");
  });
});

describe("the list of invitations", () => {
  const list = [
    invitation("in@acme.com", { state: "Accepted", acceptedAt: "2026-12-29T19:00:00Z", sentAt: "2026-12-29T18:30:00Z" }), invitation("old@acme.com", { state: "Expired" }),
    invitation("first@acme.com", { sentAt: "2026-12-27T18:00:00Z" }), invitation("last@acme.com", { sentAt: "2026-12-28T18:00:00Z" })
  ];

  it("begins with those that wait for somebody, the last ones first", () => {
    expect(inOrder(list).map(({ email }) => email)).toEqual(["last@acme.com", "first@acme.com", "old@acme.com", "in@acme.com"]);
    // The answer is not changed.
    expect(list[0]!.email).toBe("in@acme.com");
  });

  it("finds the pending one of an address, however it is written", () => {
    expect(pendingOf(list, "FIRST@acme.com")?.id).toBe("first@acme.com");
    for (const email of ["old@acme.com", "in@acme.com", "nobody@acme.com"]) expect(pendingOf(list, email), email).toBeUndefined();
  });

  it("says until when each one is good", () => {
    expect(list.map(invitationDates)).toEqual([
      "Aceptada el 29 de diciembre de 2026.", "Caducó el 5 de enero de 2027. Su enlace ya no sirve.",
      "Enviada el 27 de diciembre de 2026. Caduca el 5 de enero de 2027.", "Enviada el 28 de diciembre de 2026. Caduca el 5 de enero de 2027."
    ]);
  });

  it("says that it was sent, and what happens with the link before", () => {
    expect(sentText(invitation("ana@acme.com"), false)).toBe("Enviamos la invitación a ana@acme.com. Caduca el 5 de enero de 2027.");
    expect(sentText(invitation("ana@acme.com"), true)).toBe("Enviamos otra vez la invitación a ana@acme.com. Caduca el 5 de enero de 2027. El enlace anterior ya no sirve.");
  });
});

it("says what a pending one is for, and how to give another role", () => {
  const to = (role: string | null) => invitation("ana@acme.com", { role });
  const says = "ana@acme.com ya tiene una invitación pendiente";
  expect(alreadyText(to(null), false)).toBe(`${says}, que caduca el 5 de enero de 2027. Puedes enviársela otra vez.`);
  expect(alreadyText(to("Cajero"), false, "Gerente")).toBe(`${says}, con el rol «Cajero», que caduca el 5 de enero de 2027. Puedes enviársela otra vez. Para darle otro rol, cancélala y hazle una nueva.`);
  expect(alreadyText(to("Reader"), true, "Reader")).toBe(`${says}, como lector, que caduca el 5 de enero de 2027. Puedes enviársela otra vez.`);
  expect(alreadyText(to("Reader"), true, "Administrator")).toContain("Para darle otro papel, cancélala");
});

describe("the refusals of an invitation", () => {
  it("are told in everyday words", () => {
    const codes = ["VALIDATION_FAILED", "ALREADY_INVITED", "ALREADY_IN_APPLICATION", "ALREADY_A_MEMBER", "INVITATION_LIMIT_REACHED", "INVITATION_RECIPIENT_LIMIT",
      "INVITATION_NOT_FOUND", "EMAIL_DOMAIN_NOT_ALLOWED", "ROLE_NOT_FOUND", "APPLICATION_INACTIVE", "RATE_LIMIT_EXCEEDED"];
    const texts = codes.map((code) => describeInvitationError(new ApiError(409, code, "An English message.", [], "trace-9")));
    expect(new Set(texts).size).toBe(codes.length);
    for (const text of texts) expect(text).not.toMatch(/English|trace-9|No pudimos completar|cuenta/);
    expect(describeInvitationError(new TypeError("Failed to fetch"))).toContain("conexión");
  });

  it("speak of the team or of the application", () => {
    const conflict = new ApiError(409, "CONCURRENCY_CONFLICT", "");
    expect(describeInvitationError(conflict)).toContain("la aplicación");
    expect(describeInvitationError(conflict, 3)).toContain("el equipo");
  });

  it("count the team with those who are invited", () => {
    expect(describeInvitationError(new ApiError(409, "MEMBER_LIMIT_REACHED", ""), 20)).toBe("Tu equipo ya tiene 20 personas, contando las invitadas. Para invitar a alguien más, quita antes a alguien o cancela una invitación.");
  });
});
