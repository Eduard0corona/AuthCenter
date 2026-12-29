import type { OrganizationApplication } from "../../api/types";
import { addressProblem, addressTexts, browserCode, connectionProblems, connectionRequest, DOTNET_PROGRAM, dotnetSettings, productionReason, refusedAddresses, urlHelp, urlProblem } from "./connection";

const application: OrganizationApplication = {
  id: "5f0f5a3c-6a0e-4a53-9a55-0d8f4f4f4f4f", name: "Tienda web", type: "Web", isActive: true, inTesting: true, people: 3, clientId: "app-1", authority: "https://authcenter.example",
  scopes: ["openid", "email"], access: { entry: "Open", allowPassword: true, allowEmailLink: false, requireMfa: false, emailDomains: [], defaultRoleId: null },
  appearance: { name: "Tienda web", primaryColor: "#2563EB", backgroundColor: "#F8FAFC", logoUrl: null, supportUrl: null, privacyUrl: null, termsUrl: null },
  redirectUris: ["https://tienda.acme.com/entrar", "https://acme.com/entrar"], postLogoutRedirectUris: [], allowedOrigins: [],
  backchannelLogoutUri: null, maxPeopleInTesting: 25, createdAt: "2026-12-20T10:00:00Z", productionAt: null, productionProblems: [], version: 4, connectionVersion: 9
};

describe("an address", () => {
  it("is accepted as the server does", () => {
    for (const good of ["https://tienda.acme.com", "https://tienda.acme.com:8443/a?b=c", "http://localhost:5000", "http://127.0.0.1/x", "http://[::1]:3000/", "https://tiendañ.com/x", "HTTPS://Tienda.Acme.com/"])
      expect(addressProblem(good), good).toBeNull();
  });

  it("is refused with the reason", () => {
    const reasons: [string, string][] = [
      ["tienda.acme.com", "https://"], ["localhost:5000", "https://"], ["http://tienda.acme.com", "Sólo localhost"], ["ftp://tienda.acme.com", "https://"], ["javascript:alert(1)", "https://"],
      ["http://localhost.acme.com", "Sólo localhost"], ["https://a.com https://b.com", "espacio"], ["https://a.com/#", "#"], ["https://ana:clave@a.com", "contraseña"], ["https://", "bien escrita"], ["https://a.com:99999", "bien escrita"]
    ];
    for (const [address, reason] of reasons) expect(addressProblem(address), address).toContain(reason);
  });
});

describe("the address of a new application", () => {
  it("is explained in a sentence", () => {
    expect(urlProblem("")).toBe("Escribe la dirección de tu aplicación.");
    expect(urlProblem("tienda.acme.com")).toBe("Debe empezar por https://. Sólo localhost puede usar http://.");
    expect(urlProblem(`https://a.com/${"x".repeat(200)}`)).toContain("200 caracteres");
    expect(urlProblem("https://tienda.acme.com/")).toBeNull();
  });
});

describe("the example of an address", () => {
  it("is one that works with the library of each type", () => {
    // The cookies of the .NET library need HTTPS, also on localhost.
    expect(urlHelp("Web")).toContain("https://localhost:7001");
    expect(urlHelp("Web")).not.toContain("http://");
    expect(urlHelp("Browser")).toContain("http://localhost:5173");
    expect(urlHelp(null)).toContain("https://tienda.acme.com");
    expect(urlHelp(null)).not.toContain("localhost");
  });
});

describe("the addresses of a connection", () => {
  const texts = addressTexts(application);

  it("go one per line, without blanks nor repeated ones", () => {
    expect(texts.redirectUris).toBe("https://tienda.acme.com/entrar\nhttps://acme.com/entrar");
    expect(connectionRequest({ ...texts, redirectUris: "\n https://a.com/x \r\nhttps://a.com/x\n\nhttps://b.com/x" })).toEqual({
      redirectUris: ["https://a.com/x", "https://b.com/x"], postLogoutRedirectUris: [], allowedOrigins: [], backchannelLogoutUri: null
    });
  });

  it("send the sites as the server stores them", () => {
    expect(connectionRequest({ ...texts, allowedOrigins: "https://Tienda.acme.com/\nhttps://a.com:443\nhttps://a.com" }).allowedOrigins).toEqual(["https://tienda.acme.com", "https://a.com"]);
  });

  it("are compared as they would be sent, also while they are being written", () => {
    expect(connectionRequest({ ...texts, allowedOrigins: "https://a.com/ruta\nhttps://\ntienda" }).allowedOrigins).toEqual(["https://a.com/ruta", "https://", "tienda"]);
  });

  it("are told apart when one is wrong", () => {
    expect(connectionProblems(texts)).toEqual({});
    expect(connectionProblems({ ...texts, redirectUris: " \n" }).redirectUris).toContain("al menos una");
    const problems = connectionProblems({ ...texts, redirectUris: "https://a.com/x\nhttp://b.com\ntienda", allowedOrigins: "https://a.com/\nhttps://b.com/ruta" });
    expect(problems.redirectUris?.split("\n")).toHaveLength(2);
    expect(problems.redirectUris).not.toContain("a.com");
    expect(problems.allowedOrigins).toBe("«https://b.com/ruta»: sobra lo que va detrás de https://b.com.");
    expect(Object.keys(problems)).toEqual(["redirectUris", "allowedOrigins"]);
    expect(connectionProblems({ ...texts, postLogoutRedirectUris: Array.from({ length: 21 }, (_, index) => `https://a.com/${index}`).join("\n") }).postLogoutRedirectUris).toContain("hay 21");
  });

  it("include a notice that AuthCenter can reach", () => {
    const problem = (backchannelLogoutUri: string) => connectionProblems({ ...texts, backchannelLogoutUri }).backchannelLogoutUri;
    expect(problem("https://tienda.acme.com/salir")).toBeUndefined();
    expect(problem("https://10.example.com/salir")).toBeUndefined();
    for (const unreachable of ["http://localhost/salir", "https://localhost/salir", "https://app.localhost/salir", "https://10.0.0.4/salir", "https://192.168.1.2/salir", "https://172.20.0.1/salir", "https://127.0.0.1/salir", "https://[::1]/salir"])
      expect(problem(unreachable), unreachable).toContain("no puede llegar");
    expect(problem("http://tienda.acme.com/salir")).toContain("https://");
  });

  it("are found in the server's refusal, whose texts are in English and do not name the field", () => {
    const sent = { ...texts, redirectUris: "https://a.com/it's\nhttps://b.com", postLogoutRedirectUris: "https://c.com", allowedOrigins: "https://d.com" };
    expect(refusedAddresses(["'https://a.com/it's' must be an address with HTTPS."], sent)).toEqual({ redirectUris: "«https://a.com/it's»: AuthCenter no la acepta. Revisa que esté bien escrita." });
    const lists = refusedAddresses([
      "At most 20 redirect URIs, without repeating any nor being too long together.", "At most 20 post-logout redirect URIs, without repeating any nor being too long together.",
      "At most 20 origins, without repeating any nor being too long together.", "The back-channel logout URI must use HTTPS on a public host, without user info or fragment, and have at most 500 characters."
    ], sent);
    expect(Object.keys(lists).sort()).toEqual(["allowedOrigins", "backchannelLogoutUri", "postLogoutRedirectUris", "redirectUris"]);
    expect(JSON.stringify(lists)).not.toMatch(/must|At most/);
    expect(refusedAddresses(["Something new."], sent)).toEqual({});
  });
});

describe("the addresses in production", () => {
  const texts = addressTexts(application);
  const refusal = (address: string) => `'${address}' must use HTTPS in a verified domain of the organization.`;

  it("use HTTPS and are on the internet", () => {
    expect(connectionProblems(texts, true)).toEqual({});
    const problems = connectionProblems({ ...texts, redirectUris: "http://localhost:5000/a\nhttps://localhost:7001/a\nhttp://tienda.acme.com\ntienda", allowedOrigins: "https://a.com/ruta" }, true);
    expect(problems.redirectUris?.split("\n")).toEqual([
      "«http://localhost:5000/a»: es de tu equipo, y en producción sólo valen las de internet.", "«https://localhost:7001/a»: es de tu equipo, y en producción sólo valen las de internet.",
      "«http://tienda.acme.com»: debe empezar por https://.", "«tienda»: debe empezar por https://."
    ]);
    expect(problems.allowedOrigins).toContain("sobra lo que va detrás");
  });

  it("are found in the refusal as they were written, though the server names them as browsers send them", () => {
    const written = { ...texts, redirectUris: "https://ñandú.mx/entrar", allowedOrigins: "https://Otra.com/" };
    const found = refusedAddresses([refusal(`${new URL("https://ñandú.mx").origin}/entrar`), refusal("https://otra.com")], written, texts);
    expect(found).toEqual({ redirectUris: "«https://ñandú.mx/entrar»: su dominio no está comprobado.", allowedOrigins: "«https://Otra.com/»: su dominio no está comprobado." });
  });

  it("are not blamed where they already were", () => {
    const address = "https://tienda.acme.com/entrar";
    expect(refusedAddresses([refusal(address)], { ...texts, postLogoutRedirectUris: address }, texts)).toEqual({ postLogoutRedirectUris: `«${address}»: su dominio no está comprobado.` });
  });

  it("say what they are missing to go there", () => {
    expect(productionReason({ address: "http://tienda.acme.com", reason: "NotHttps" })).toBe("usa https");
    expect(productionReason({ address: "https://tienda.acme.com", reason: "DomainNotVerified" })).toBe("su dominio no está comprobado");
    // Neither HTTPS nor proving a domain would help.
    for (const address of ["http://localhost:5173/callback", "https://localhost:7001/", "http://127.0.0.1:5000", "http://[::1]:3000/"])
      expect(productionReason({ address, reason: "NotHttps" }), address).toBe("es de tu equipo; quítala, en producción no vale");
  });
});

describe("the code of the instructions", () => {
  it("carries the values of the application and never a secret", () => {
    expect(JSON.parse(dotnetSettings(application, "https://authcenter.example"))).toEqual({ AuthCenter: { Authority: "https://authcenter.example", ClientId: "app-1", Scopes: ["openid", "email"] } });
    expect(dotnetSettings(application, "https://authcenter.example")).not.toMatch(/secret/i);
  });

  it("is a whole program", () => {
    for (const line of ["var builder = WebApplication.CreateBuilder(args);", "app.UseHttpsRedirection();", "app.Run();"]) expect(DOTNET_PROGRAM).toContain(line);
  });

  it("does not use the code of the address twice when the page is reloaded", () => {
    const code = browserCode(application, "https://authcenter.example");
    expect(code).toContain("const { tokens, claims, returnTo } = await client.handleCallback();");
    expect(code.indexOf('history.replaceState(null, "", returnTo ?? "/");')).toBeGreaterThan(code.indexOf("handleCallback"));
  });

  it("returns to the registered address, on whatever site it is open", () => {
    const code = browserCode({ ...application, redirectUris: ["https://acme.com/tienda/callback"], postLogoutRedirectUris: ["https://acme.com/tienda/"] }, "https://authcenter.example");
    expect(code).toContain("redirectUri: `${location.origin}/tienda/callback`");
    expect(code).toContain("postLogoutRedirectUri: `${location.origin}/tienda/`");
    expect(code).toContain('authority: "https://authcenter.example"');
    expect(browserCode(application, "https://authcenter.example")).not.toContain("postLogoutRedirectUri");
  });

  it("does not let an address become code", () => {
    const code = (address: string) => browserCode({ ...application, redirectUris: [address] }, "https://authcenter.example");
    expect(code("https://acme.com/`${alert(1)}`")).not.toContain("${alert(");
    expect(code('https://acme.com/x?y=`${alert(1)}"')).toContain('redirectUri: "https://acme.com/x?y=`${alert(1)}\\""');
  });
});
