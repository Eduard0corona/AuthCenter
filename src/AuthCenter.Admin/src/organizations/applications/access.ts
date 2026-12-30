import type { ApplicationAccess, ApplicationPersonRole, OrganizationApplication } from "../../api/types";
import { hostOf, readDomain } from "../domains/domains";
import { inSentence } from "../organizations";
import { entryLabel } from "./applications";
import type { ApplicationPart } from "./useApplications";

/** What is changed in «Acceso», with the domains as they are written: one per line. */
export interface AccessValues extends Omit<ApplicationAccess, "emailDomains"> {
  domains: string;
}

const MAX_DOMAINS = 20;
const MAX_STORED_DOMAINS = 1000;

export function accessValues({ access: { emailDomains, ...rest } }: OrganizationApplication): AccessValues {
  return { ...rest, domains: emailDomains.map(readableDomain).join("\n") };
}

export function accessRequest({ domains, ...rest }: AccessValues): ApplicationAccess {
  return { ...rest, emailDomains: domainList(domains) };
}

export const ACCESS: ApplicationPart<AccessValues> = {
  action: "/access", read: accessValues, request: accessRequest,
  stored: ({ access }) => access, version: ({ version }) => version
};

/** What is written between spaces, commas or lines, each with or without the @ before it. */
const written = (text: string) => text.split(/[\s,;]+/).map((domain) => domain.replace(/^@/, "")).filter(Boolean);

/** As the server stores them; what is not a domain, as it is written. */
function domainList(text: string): string[] {
  return [...new Set(written(text).map((domain) => "name" in readDomain(domain) && !domain.includes("@") ? hostOf(domain) : domain))];
}

/** Why the domains would be refused, one per line. */
export function domainsProblem(text: string): string | null {
  const wrong = written(text).flatMap((domain) => {
    const [, address] = /@([^@]+)$/.exec(domain) ?? [];
    if (address) return [`«${domain}» es un correo: escribe sólo lo que va detrás de la @, ${address}.`];
    const read = readDomain(domain);
    if (!("name" in read)) return [`«${domain}» no es un dominio. Escríbelo como acme.com.`];
    // It is admitted as it is, and nobody has an address there.
    return read.name === hostOf(domain) ? [] : [`«${domain}» es una página, no lo que va en los correos: escribe ${read.name}.`];
  });
  if (wrong.length) return wrong.join("\n");
  const domains = domainList(text);
  if (domains.length > MAX_DOMAINS) return `Caben ${MAX_DOMAINS} como máximo y hay ${domains.length}.`;
  return domains.join(",").length > MAX_STORED_DOMAINS ? "Son demasiado largos entre todos. Quita alguno." : null;
}

/** The domain with its eñes and accents: the server gives it as browsers send it. */
export function readableDomain(name: string): string {
  if (!name.includes("xn--")) return name;
  const readable = name.split(".").map((label) => label.startsWith("xn--") ? decoded(label.slice(4)) : label).join(".");
  // Only if it is the same domain written otherwise.
  return URL.canParse(`https://${readable}`) && new URL(`https://${readable}`).hostname === name ? readable : name;
}

/** One label of Punycode (RFC 3492), which browsers write and do not read. */
function decoded(label: string): string {
  const [base, least, most, skew, damp] = [36, 1, 26, 38, 700];
  const last = label.lastIndexOf("-");
  const letters = [...label.slice(0, Math.max(last, 0))];
  const digits = [...label.slice(last + 1)].map((digit) => Number.parseInt(digit, base)).map((digit) => digit < 10 ? digit + 26 : digit - 10);
  let [code, bias, index] = [128, 72, 0];
  while (digits.length) {
    const before = index;
    for (let [weight, position] = [1, base]; ; position += base) {
      const digit = digits.shift() ?? Number.NaN;
      index += digit * weight;
      const threshold = Math.min(Math.max(position - bias, least), most);
      if (!(digit >= threshold)) break;
      weight *= base - threshold;
    }
    const length = letters.length + 1;
    let delta = Math.floor((index - before) / (before ? 2 : damp));
    delta += Math.floor(delta / length);
    for (bias = 0; delta > ((base - least) * most) / 2; bias += base) delta = Math.floor(delta / (base - least));
    bias += Math.floor(((base - least + 1) * delta) / (delta + skew));
    code += Math.floor(index / length);
    index %= length;
    if (!(code <= 0x10ffff)) return "";
    letters.splice(index, 0, String.fromCodePoint(code));
    index += 1;
  }
  return letters.join("");
}

/** The ways in, for whoever cannot change them. */
export function waysIn({ allowPassword, allowEmailLink }: ApplicationAccess): string {
  if (!allowPassword) return "Enlace por correo";
  return allowEmailLink ? "Contraseña o enlace por correo" : "Contraseña";
}

const either = new Intl.ListFormat("es", { type: "disjunction" });

/** Letters of two alphabets, with which a domain can pass for another. */
export const mixesAlphabets = (name: string) => /\p{Script=Latin}/u.test(name) && /[^\p{Script=Latin}\p{Script=Common}\p{Script=Inherited}]/u.test(name);

/** The domain as people read it and, when that is not enough to know which one it is, as it is stored. */
export function domainText(name: string): string {
  const readable = readableDomain(name);
  return mixesAlphabets(readable) ? `${inSentence(readable)} (${name})` : inSentence(readable);
}

const addressOf = (domains: string[]) => `un correo de ${either.format(domains.map(domainText))}`;

/** Who enters, with whatever is asked of their address. */
export function entryText({ entry, emailDomains, allowPassword }: ApplicationAccess): string {
  const address = emailDomains.length ? ` con ${addressOf(emailDomains)}` : "";
  if (entry === "InviteOnly") return entryLabel(entry) + (address && `, y${address}`);
  // Without passwords nobody makes an account by themselves.
  if (!allowPassword) return `Cualquiera${address} que ya tenga cuenta`;
  return address ? `Cualquiera${address}` : entryLabel(entry);
}

/** What the change does to the people who use the application, before it is saved: a sentence for each thing that is not as it was. */
export function accessConsequences(before: ApplicationAccess, after: ApplicationAccess, roles: ApplicationPersonRole[]): string[] {
  const { entry, allowPassword, allowEmailLink, requireMfa, emailDomains, defaultRoleId } = after;
  const texts: string[] = [];
  const isOpen = entry === "Open";
  const [opens, dropsPassword] = [isOpen && entry !== before.entry, before.allowPassword && !allowPassword];
  if (opens) texts.push(`Podrá entrar cualquiera${emailDomains.length ? ` con ${addressOf(emailDomains)}` : ""}${allowPassword ? ": quien no tenga cuenta de AuthCenter la creará al entrar" : " que ya tenga una cuenta de AuthCenter"}.`);
  else if (entry !== before.entry) texts.push("Quien no esté dentro necesitará una invitación. Quien ya está dentro sigue.");
  if (dropsPassword) texts.push("Nadie escribirá su contraseña: para entrar, cada persona recibirá un enlace en su correo.");
  if (isOpen && !allowPassword && (opens || dropsPassword)) texts.push("Quien no tenga cuenta en AuthCenter sólo podrá entrar si le invitas.");
  if (allowPassword && !before.allowPassword)
    texts.push(`Se podrá entrar con la contraseña de la cuenta de AuthCenter.${isOpen && !opens ? ` Quien no tenga cuenta podrá crearla al entrar${emailDomains.length ? ", con un correo de los que se admiten" : ""}.` : ""}`);
  if (allowEmailLink && !before.allowEmailLink && allowPassword) texts.push("Quien no quiera escribir su contraseña podrá pedir un enlace en su correo.");
  if (before.allowEmailLink && !allowEmailLink) texts.push("Quien no tenga contraseña tendrá que crearla con «¿Olvidaste tu contraseña?», en la página de entrada, si su cuenta lo permite, o usar su passkey.");
  if (requireMfa && !before.requireMfa) texts.push("Quien no tenga un segundo factor lo preparará la próxima vez que entre, con una app de códigos en su teléfono. Quien entre con una passkey ya lo cumple.");
  if (!requireMfa && before.requireMfa) texts.push("El segundo factor sólo se pedirá a quien lo tenga puesto en su cuenta.");
  const domains = domainsConsequence(before.emailDomains, emailDomains, isOpen, opens);
  if (domains) texts.push(domains);
  if (defaultRoleId !== before.defaultRoleId) {
    const role = roles.find(({ id }) => id === defaultRoleId);
    texts.push(role
      ? `Quien entre por primera vez desde ahora recibirá el rol ${inSentence(role.name)}, si su invitación no le da otro. Quien ya está dentro sigue con los suyos.`
      : "Quien entre por primera vez desde ahora lo hará sin ningún rol, si su invitación no le da uno. Quien ya está dentro sigue con los suyos.");
  }
  return texts;
}

/** Null when they are the same, whatever their order. That it opens already says who enters. */
function domainsConsequence(before: string[], after: string[], isOpen: boolean, opens: boolean): string | null {
  const takesAway = before.some((domain) => !after.includes(domain));
  if (!takesAway && after.every((domain) => before.includes(domain))) return null;
  const alsoEnters = isOpen && !opens;
  if (!after.length) return alsoEnters ? "Podrás invitar, y podrá entrar gente nueva, con cualquier correo." : "Podrás invitar a gente con cualquier correo.";
  return [
    opens ? "Para invitar también hará falta un correo de esos."
      : alsoEnters ? `Sólo podrás invitar, y sólo podrá entrar gente nueva, con ${addressOf(after)}.` : `Sólo podrás invitar a gente con ${addressOf(after)}.`,
    ...(takesAway || !before.length ? ["Las invitaciones pendientes a otros correos dejan de servir."] : []),
    ...(opens ? [] : ["Quien ya está dentro sigue."])
  ].join(" ");
}
