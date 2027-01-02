import { execFileSync } from "node:child_process";
import { createHash, createSign, randomBytes } from "node:crypto";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import { inflateRawSync } from "node:zlib";
import { baseURL, createExternalApplication, createPerson, proveDomain, required } from "./support.mjs";

// An organization whose people sign in with its own identity provider. It is a SAML one, which AuthCenter
// never visits: what the provider says goes through the browser, and here through a route of the test.

const EXCLUSIVE = "http://www.w3.org/2001/10/xml-exc-c14n#";
const DSIG = "http://www.w3.org/2000/09/xmldsig#";

/** The key and the certificate that the provider signs with, made with OpenSSL. */
function signingKey() {
  const directory = mkdtempSync(path.join(tmpdir(), "authcenter-provider-"));
  const [key, certificate] = ["key.pem", "certificate.pem"].map(name => path.join(directory, name));
  try {
    execFileSync("openssl", ["req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", key, "-out", certificate, "-days", "2", "-subj", "/CN=Identity provider of the tests"], { stdio: "ignore" });
    return { key: readFileSync(key, "utf8"), certificate: readFileSync(certificate, "utf8") };
  } finally { rmSync(directory, { recursive: true, force: true }); }
}

/** Answers, signed, a request of AuthCenter with that address. Returns where AuthCenter sends the browser next. */
async function answer({ provider, serviceProvider }, request, email) {
  const query = new URL(request).searchParams;
  const asked = inflateRawSync(Buffer.from(query.get("SAMLRequest"), "base64")).toString();
  const requestId = /\bID="([^"]+)"/.exec(asked)[1];
  const at = minutes => new Date(Date.now() + minutes * 60_000).toISOString();
  const id = () => `_${randomBytes(16).toString("hex")}`;
  const assertionId = id();
  // In the order and the shape of the canonical form, which is what is signed.
  const issuer = `<saml:Issuer>${provider.entityId}</saml:Issuer>`;
  const opening = `<saml:Assertion xmlns:saml="urn:oasis:names:tc:SAML:2.0:assertion" ID="${assertionId}" IssueInstant="${at(0)}" Version="2.0">${issuer}`;
  const rest = `<saml:Subject><saml:NameID>${email}</saml:NameID><saml:SubjectConfirmation Method="urn:oasis:names:tc:SAML:2.0:cm:bearer">` +
    `<saml:SubjectConfirmationData InResponseTo="${requestId}" NotOnOrAfter="${at(5)}" Recipient="${serviceProvider.acsUrl}"></saml:SubjectConfirmationData></saml:SubjectConfirmation></saml:Subject>` +
    `<saml:Conditions NotBefore="${at(-1)}" NotOnOrAfter="${at(5)}"><saml:AudienceRestriction><saml:Audience>${serviceProvider.entityId}</saml:Audience></saml:AudienceRestriction></saml:Conditions>` +
    `<saml:AttributeStatement><saml:Attribute Name="email"><saml:AttributeValue>${email}</saml:AttributeValue></saml:Attribute>` +
    `<saml:Attribute Name="displayName"><saml:AttributeValue>Ana Prueba</saml:AttributeValue></saml:Attribute></saml:AttributeStatement></saml:Assertion>`;
  const method = (name, algorithm, content = "") => `<ds:${name} Algorithm="${algorithm}">${content}</ds:${name}>`;
  const signedInfo = `<ds:SignedInfo xmlns:ds="${DSIG}">${method("CanonicalizationMethod", EXCLUSIVE)}${method("SignatureMethod", "http://www.w3.org/2001/04/xmldsig-more#rsa-sha256")}` +
    `<ds:Reference URI="#${assertionId}"><ds:Transforms>${method("Transform", `${DSIG}enveloped-signature`)}${method("Transform", EXCLUSIVE)}</ds:Transforms>` +
    `${method("DigestMethod", "http://www.w3.org/2001/04/xmlenc#sha256")}<ds:DigestValue>${createHash("sha256").update(opening + rest).digest("base64")}</ds:DigestValue></ds:Reference></ds:SignedInfo>`;
  const signature = `<ds:Signature xmlns:ds="${DSIG}">${signedInfo}<ds:SignatureValue>${createSign("sha256").update(signedInfo).sign(provider.key, "base64")}</ds:SignatureValue></ds:Signature>`;
  const response = `<samlp:Response xmlns:samlp="urn:oasis:names:tc:SAML:2.0:protocol" ID="${id()}" Version="2.0" IssueInstant="${at(0)}" Destination="${serviceProvider.acsUrl}" InResponseTo="${requestId}">` +
    `<samlp:Status><samlp:StatusCode Value="urn:oasis:names:tc:SAML:2.0:status:Success"/></samlp:Status>${opening}${signature}${rest}</samlp:Response>`;
  // Without the cookies of the browser, which a page of another site does not send either.
  const answered = await fetch(`${baseURL}/api/federation/saml/acs`, {
    method: "POST", redirect: "manual", body: new URLSearchParams({ SAMLResponse: Buffer.from(response).toString("base64"), RelayState: query.get("RelayState") })
  });
  if (answered.status !== 303) throw new Error(`The answer of the provider was not taken: ${answered.status} ${await answered.text()}`);
  return answered.headers.get("location");
}

/** The application of a new organization, with a proven domain and its provider on, which is tested first as its panel does. */
export async function createEmployer(playwright, token, { required: isRequired = true, ...application } = {}) {
  const app = await createExternalApplication(playwright, token, application);
  const domain = `acme-${randomBytes(6).toString("hex")}.test`;
  const provider = { entityId: `https://idp.${domain}/saml`, url: `https://idp.${domain}/sso`, ...signingKey() };
  const employer = { ...app, domain, provider };
  await administer(playwright, employer, async ({ step, changeSignOn, signOn }) => {
    await proveDomain(step, signOn.slice(0, signOn.lastIndexOf("/")), domain);
    const saved = await changeSignOn("PUT", "connection", { protocol: "Saml2", issuer: provider.entityId, samlSingleSignOnUrl: provider.url, samlSigningCertificatePem: provider.certificate });
    employer.serviceProvider = { entityId: saved.samlEntityId, acsUrl: saved.samlAcsUrl };
    const { redirectUrl } = await step("POST", `${signOn}/test`);
    const handle = new URL(await answer(employer, redirectUrl, `prueba@${domain}`), baseURL).searchParams.get("prueba");
    const test = await step("POST", `${signOn}/test/complete`, { handle });
    if (!test.succeeded) throw new Error(`The provider did not pass its test: ${JSON.stringify(test)}`);
    await changeSignOn("POST", "activate", { isRequired, admittingApplicationIds: [app.id] });
  });
  return employer;
}

/** Whether its people enter only with the provider, from now on. */
export const requireProvider = (playwright, employer, isRequired = true) =>
  administer(playwright, employer, ({ changeSignOn }) => changeSignOn("PUT", "options", { isRequired, admittingApplicationIds: [employer.id] }));

async function administer(playwright, { panel: { organizationId, password, csrfToken, storageState } }, run) {
  const panel = await playwright.request.newContext({ baseURL, storageState });
  try {
    const signOn = `/api/organizations/${organizationId}/sign-on`;
    const step = (method, url, data, headers) => required(panel, method, url, { data, headers: { "X-AuthCenter-CSRF": csrfToken, ...headers } });
    const changeSignOn = async (method, what, data) => {
      const { proofToken } = await step("POST", "/api/auth/reauth/password", { password, purpose: "organization.sign-on.change" });
      return step(method, `${signOn}/${what}`, data, { "X-AuthCenter-Reauthentication": proofToken });
    };
    await run({ step, changeSignOn, signOn });
  } finally { await panel.dispose(); }
}

/** Somebody with an account and an address of the organization. */
export const createEmployee = (request, token, { domain }) => createPerson(request, token, "Ana Prueba", `ana-${randomBytes(6).toString("hex")}@${domain}`);

/**
 * The provider of the organization in this browser: it answers with the address in `says`, which the test may
 * change, and counts its `visits`.
 */
export async function visitProvider(page, employer, says) {
  const visited = { says, visits: 0 };
  await page.route(url => url.href.startsWith(employer.provider.url), async route => {
    visited.visits++;
    await route.fulfill({ status: 302, headers: { location: new URL(await answer(employer, route.request().url(), visited.says), baseURL).href } });
  });
  return visited;
}
